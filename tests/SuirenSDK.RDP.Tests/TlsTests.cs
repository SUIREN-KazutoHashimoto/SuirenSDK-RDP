using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SuirenSDK.RDP;

internal static class TlsTests
{
    private static readonly byte[] HybridConfirm = Convert.FromHexString("030000130ED000001234000200080002000000");
    private enum Scenario { TlsOnly, CheckCertificate, RejectCertificate, Silent }

    public static async Task RunAsync()
    {
        await RunCase(Scenario.TlsOnly);
        Console.WriteLine("PASS TLS-only rejected before TLS or credentials");

        // Prepare the disposable fixture outside the client's handshake deadline.
        using var certificate = CreateServerCertificate();
        await RunCase(Scenario.CheckCertificate, certificate);
        await RunCase(Scenario.RejectCertificate, certificate);
        Console.WriteLine("PASS Untrusted loopback certificate rejected");

        bool prompted = false;
        await RunCase(Scenario.RejectCertificate, certificate, (_, _) =>
        {
            prompted = true;
            return RdpCertificateDecision.ContinueOnce;
        });
        if (prompted) throw new Exception("Untrusted certificate offered for approval.");
        Console.WriteLine("PASS Untrusted loopback certificate rejected even with prompt enabled");
        CertificateWarningTests.Run();
        await CheckTlsProbe(certificate);
        Console.WriteLine("PASS TLS probe reports chain and name failures, never begins CredSSP");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await RdpClient.ProbeTlsAsync("127.0.0.1", cancellationToken: cancelled.Token);
            throw new Exception("TLS probe ignored cancellation.");
        }
        catch (OperationCanceledException) { Console.WriteLine("PASS TLS probe honours cancellation before TCP"); }
        try
        {
            await RdpClient.ProbeTlsAsync("127.0.0.1", 0);
            throw new Exception("TLS probe accepted an invalid port.");
        }
        catch (RdpException e) when (e.Error == RdpError.Configuration)
        { Console.WriteLine("PASS TLS probe validates settings before TCP"); }

        await RunCase(Scenario.Silent);
        Console.WriteLine("PASS Silent loopback peer times out");
    }

    private static async Task CheckTlsProbe(X509Certificate2 certificate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var output = new StringWriter();
        using var debug = new StringWriter();
        // The SAN is DNS localhost, not an IP address. Both errors must survive the SDK boundary.
        var probe = RdpClient.ProbeTlsAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
            new StageOutput(output, debug), deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        var server = Serve(peer, Scenario.RejectCertificate, certificate, deadline.Token);
        try
        {
            await probe;
            throw new Exception("TLS probe accepted an untrusted certificate.");
        }
        catch (RdpException error) when (error.Error == RdpError.TlsValidation &&
            error.Message.Contains("RemoteCertificateNameMismatch") && error.Message.Contains("UntrustedRoot") &&
            !error.Message.Contains("localhost") && !error.Message.Contains("127.0.0.1"))
        {
            try { await server; }
            catch (PeerTlsException) { }
        }
        string[] lines = debug.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        if (output.ToString().Trim() != "TcpConnected" ||
            !lines.All(line => line.StartsWith("[debug +") && line.Contains("ms] ")) ||
            !lines.Select(line => line.Split(' ')[^1]).SequenceEqual(["TcpConnecting", "TcpConnected", "NlaSelected"]))
            throw new Exception("Incorrect TLS probe stages or unexpected output.");
    }

    private static X509Certificate2 CreateServerCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false)); // TLS server authentication

        var now = DateTimeOffset.UtcNow;
        using var generated = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
        // Schannel needs a key container it can reopen. UserKeySet without PersistKeySet
        // lets .NET remove the temporary key when this certificate is disposed.
        byte[] pfx = generated.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, null, OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private static async Task RunCase(Scenario scenario, X509Certificate2? certificate = null,
        Func<RdpRevocationWarning, CancellationToken, RdpCertificateDecision>? prompt = null)
    {
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = testDeadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        using var peer = await listener.AcceptTcpClientAsync(token);

        Task server = Serve(peer, scenario, certificate, token);
        Task check = CheckClient(client, scenario, certificate, token, prompt);
        try { await Task.WhenAll(server, check); }
        catch
        {
            // A remote TLS alert or close is normal only when the client independently
            // observed the expected rejection. Preserve both stacks on every failure.
            if (check.IsCompletedSuccessfully && server.Exception?.InnerException is PeerTlsException) return;
            var failures = new List<Exception>();
            if (!server.IsCompletedSuccessfully) failures.Add(Failure("server", server));
            if (!check.IsCompletedSuccessfully) failures.Add(Failure("client", check));
            throw new AggregateException($"Loopback {scenario} failed.", failures);

            Exception Failure(string side, Task task) => new InvalidOperationException(
                $"Loopback {side} ({scenario}).", task.Exception?.InnerException ?? new OperationCanceledException(token));
        }
    }

    private static async Task CheckClient(TcpClient client, Scenario scenario, X509Certificate2? certificate,
        CancellationToken token, Func<RdpRevocationWarning, CancellationToken, RdpCertificateDecision>? prompt)
    {
        using (client)
        {
            var stream = client.GetStream();
            if (scenario == Scenario.CheckCertificate)
            {
                // An independent, always-rejecting probe verifies the server actually presents
                // the intended localhost leaf and the system chain reports an untrusted root.
                await stream.WriteAsync(SecurityNegotiation.CreateRequest(), token);
                await SecurityNegotiation.ReadConfirmAsync(stream, token);
                bool untrustedFixture = false;
                using var probe = new SslStream(stream, leaveInnerStreamOpen: true, (_, presented, chain, errors) =>
                {
                    untrustedFixture = presented is not null && presented.Equals(certificate) &&
                        errors == SslPolicyErrors.RemoteCertificateChainErrors && chain is not null &&
                        chain.ChainStatus.Any(s => s.Status.HasFlag(X509ChainStatusFlags.UntrustedRoot));
                    return false;
                });
                try
                {
                    await probe.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "localhost", AllowTlsResume = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.Online
                    }, token);
                }
                catch (AuthenticationException) when (untrustedFixture) { return; }
                throw new InvalidOperationException("Expected rejection of the presented, untrusted localhost certificate.");
            }

            try
            {
                await using var unexpected = await TlsTransport.EstablishAsync(stream, "localhost",
                    scenario == Scenario.Silent ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(5), token, prompt);
            }
            catch (RdpNegotiationException) when (scenario == Scenario.TlsOnly) { return; }
            catch (RdpTlsException e) when (scenario == Scenario.RejectCertificate &&
                e.Message.Contains("UntrustedRoot") && !e.Message.Contains("RemoteCertificateNameMismatch")) { return; }
            catch (TimeoutException) when (scenario == Scenario.Silent) { return; }
            throw new InvalidOperationException("An unauthorized or incomplete handshake succeeded.");
        }
    }

    private sealed class PeerTlsException(Exception cause) : Exception("Loopback TLS peer alert or close.", cause);

    // A Schannel credential or protocol setup error can also be an AuthenticationException.
    // Only a failure after the server sent TLS data and read the client's response can
    // represent a peer rejection. Track I/O direction only, never TLS payloads.
    private sealed class TlsPeerStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private bool sentReply;
        internal bool ReadAfterReply { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await base.WriteAsync(buffer, token);
            if (!buffer.IsEmpty) sentReply = true;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            bool afterReply = sentReply && !buffer.IsEmpty;
            try { return await base.ReadAsync(buffer, token); }
            finally { if (afterReply && !token.IsCancellationRequested) ReadAfterReply = true; }
        }
    }

    private static async Task Serve(TcpClient peer, Scenario scenario, X509Certificate2? certificate, CancellationToken token)
    {
        // Close the socket as soon as the server exits, including local Schannel errors.
        using (peer)
        {
            var stream = peer.GetStream();
            byte[] request = new byte[19];
            await stream.ReadExactlyAsync(request, token);
            if (!request.SequenceEqual(SecurityNegotiation.CreateRequest()))
                throw new InvalidOperationException("Unexpected request on loopback.");
            if (scenario != Scenario.Silent)
            {
                byte[] confirm = HybridConfirm.ToArray();
                if (scenario == Scenario.TlsOnly) confirm[15] = 1;
                await stream.WriteAsync(confirm, token);
            }
            if (certificate is null)
            {
                if (await stream.ReadAsync(new byte[1], token) != 0)
                    throw new InvalidOperationException("Unexpected bytes after rejected security negotiation.");
                return;
            }

            using var tlsWire = new TlsPeerStream(peer.Client);
            using var ssl = new SslStream(tlsWire, leaveInnerStreamOpen: true);
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate, AllowTlsResume = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, token);
                if (await ssl.ReadAsync(new byte[1], token) != 0)
                    throw new InvalidOperationException("Unexpected application data after untrusted certificate.");
            }
            catch (Exception e) when (tlsWire.ReadAfterReply && e is (AuthenticationException or IOException))
            { throw new PeerTlsException(e); }
        }
    }
}
