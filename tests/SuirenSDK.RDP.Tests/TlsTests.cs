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
    private enum Scenario { TlsOnly, CheckCertificate, RejectCertificate, ApproveCertificate, CancelCertificate, Silent }

    public static async Task RunAsync()
    {
        await RunCase(Scenario.TlsOnly);
        Console.WriteLine("PASS TLS-only rejected before TLS or credentials");

        // Prepare the disposable fixture outside the client's handshake deadline.
        using var certificate = CreateServerCertificate();
        await PinTests(certificate);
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
        Console.WriteLine("PASS Self-signed certificate cannot use the revocation exception");
        SelfSignedTests.Run(certificate);
        await CheckSelfSignedChoices(certificate);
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

    private static async Task PinTests(X509Certificate2 certificate)
    {
        var fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
        var optionsText = new RdpClientOptions { ClientName = "PRIVATE", CollectionName = "PRIVATE", ServerCertificateSha256 = fingerprint };
        McsTests.Check(optionsText.ToString() == nameof(RdpClientOptions) &&
            new RdpRevocationWarning("PRIVATE",3389,"PRIVATE",default,fingerprint).ToString() == nameof(RdpRevocationWarning) &&
            new RdpSelfSignedWarning("PRIVATE",3389,"PRIVATE",true,default,fingerprint).ToString() == nameof(RdpSelfSignedWarning),
            "Default formatting never exposes client, endpoint, published name or fingerprint");
        var validation = new CertificateValidation("localhost",3389,null,default,expectedSha256:fingerprint);
        McsTests.Check(validation.Validate(validation,certificate,null,SslPolicyErrors.None) && !validation.Mismatch,
            "TLS pin exact DER SHA-256 with clean platform policy");
        var wrong = new CertificateValidation("localhost",3389,null,default,expectedSha256:new string('0',64));
        McsTests.Check(!wrong.Validate(wrong,certificate,null,SslPolicyErrors.None) && wrong.Mismatch,
            "TLS pin mismatch rejects a policy-clean peer");
        McsTests.Check(!validation.Validate(validation,certificate,null,SslPolicyErrors.RemoteCertificateNameMismatch) &&
            !validation.Validate(validation,certificate,null,SslPolicyErrors.RemoteCertificateChainErrors),
            "TLS pin does not override name or chain failures");
        foreach (var options in new RdpClientOptions[]
        {
            new() { ServerCertificateSha256 = new string('z',64) },
            new() { ServerCertificateSha256 = fingerprint, OnSelfSignedCertificate = (_,_) => RdpCertificateDecision.ContinueOnce },
            new() { KerberosOnly = true, OnRevocationUnavailable = (_,_) => RdpCertificateDecision.ContinueOnce }
        })
        {
            try { options.Validate(); throw new Exception("Invalid policy accepted."); }
            catch (ArgumentException) { McsTests.Check(true, "TLS pin or Kerberos policy rejects unsafe settings"); }
        }
        try { await RdpClient.ProbePinnedTlsAsync("localhost",""); throw new Exception("Empty pin accepted."); }
        catch (RdpException e) when (e.Error == RdpError.Configuration) { McsTests.Check(true,"TLS pin validated before TCP"); }
        McsTests.Check(CredSspClient.PackageName(true) == "Kerberos" && CredSspClient.PackageName(false) == "Negotiate",
            "Kerberos-only selects the Windows package before the initial SSPI token");
        await CheckTlsProbe(certificate, fingerprint);
        McsTests.Check(true,"TLS pin matched on loopback still rejects untrusted root and wrong name");
    }

    private static async Task CheckSelfSignedChoices(X509Certificate2 certificate)
    {
        foreach (string target in new[] { "localhost", "127.0.0.1" })
        {
            int calls = 0;
            char key = 'Y';
            RdpCertificateDecision Decide(RdpSelfSignedWarning warning, CancellationToken token)
            {
                if (warning.Host != target || warning.CertificateName != "localhost" || warning.Port != 3391 ||
                    warning.NameMismatch != (target != "localhost") || token.IsCancellationRequested ||
                    warning.Sha256Fingerprint != certificate.GetCertHashString(HashAlgorithmName.SHA256))
                    throw new Exception("Unexpected self-signed warning.");
                calls++;
                return CertificatePrompt.Choice(key);
            }
            await RunCase(Scenario.ApproveCertificate, certificate, selfSigned: Decide, target: target);
            key = '\r';
            await RunCase(Scenario.CancelCertificate, certificate, selfSigned: Decide, target: target);
            if (calls != 2) throw new Exception("Certificate decision reused or missing.");
            Console.WriteLine($"PASS One-time TLS approval, then cancel on a new handshake (mismatch={target != "localhost"})");
        }
        Console.WriteLine("PASS Automatic display, JIS and reliable UDP retain the initial TLS prompt with name mismatch");
        await RunCase(Scenario.RejectCertificate, certificate, selfSigned: (_, _) => throw new Exception("UI failure"));
        Console.WriteLine("PASS Failed self-signed prompt rejects before CredSSP");
    }

    private static async Task CheckTlsProbe(X509Certificate2 certificate, string? pin = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var output = new StringWriter();
        using var debug = new StringWriter();
        // The SAN is DNS localhost, not an IP address. Both errors must survive the SDK boundary.
        var probe = pin is null ? RdpClient.ProbeTlsAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
            new StageOutput(output,debug), deadline.Token) :
            RdpClient.ProbePinnedTlsAsync("127.0.0.1", pin, ((IPEndPoint)listener.LocalEndpoint).Port,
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
            error.Message.Contains("CertificatePrompt=Strict") && !error.Message.Contains("localhost") && !error.Message.Contains("127.0.0.1"))
        {
            McsTests.Check(error.FailureReport is { FailureCode: RdpFailureCode.CertificateValidation,
                LastStage: RdpStage.NlaSelected, History.Count: 0, CertificateChainErrors: not null },
                "TLS failure report has no session history");
            try { await server; }
            catch (PeerTlsException) { }
        }
        string[] lines = debug.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        if (output.ToString().Trim() != "TcpConnected" ||
            !lines.All(line => line.StartsWith("[debug +") && line.Contains("ms] ")) ||
            !lines.Select(line => line.Split(' ')[^1]).SequenceEqual(["TcpConnecting", "TcpConnected", "NlaSelected"]))
            throw new Exception("Incorrect TLS probe stages or unexpected output.");
    }

    // Start the packaged executable, keeping the synthetic peer inside this process.
    internal static async Task VerifyCliAsync(string file)
    {
        await VerifyCliAsync(file,false);
        await VerifyCliAsync(file,true);
        await VerifyCliAsync(file,false,true);
    }

    private static async Task VerifyCliAsync(string file, bool pin, bool report = false)
    {
        if (Path.GetFileName(file) is not ("SuirenSDK.RDP.Cli" or "SuirenSDK.RDP.Cli.exe" or "SuirenSDK.RDP.Cli.dll") || !File.Exists(file))
            throw new ArgumentException("Expected the published CLI executable.", nameof(file));
        using var certificate = CreateServerCertificate();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var start = new System.Diagnostics.ProcessStartInfo(file)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--host", "127.0.0.1", "--port", port, "--check-tls", "--strict-tls", "--debug" }
        };
        string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        if (report) start.ArgumentList.Add("--failure-report");
        if (pin)
        {
            start.ArgumentList.Add("--cert-sha256");
            start.ArgumentList.Add(fingerprint);
        }
        if (Path.GetExtension(file) == ".dll")
        {
            start.FileName = "dotnet";
            start.ArgumentList.Insert(0, file);
        }
        using var client = System.Diagnostics.Process.Start(start) ?? throw new Exception("CLI start failed.");
        try
        {
            client.StandardInput.Close();
            var stdout = client.StandardOutput.ReadToEndAsync(token);
            var stderr = client.StandardError.ReadToEndAsync(token);
            var exited = client.WaitForExitAsync(token);
            var accept = listener.AcceptTcpClientAsync(token).AsTask();
            if (await Task.WhenAny(accept, exited) == exited && !accept.IsCompletedSuccessfully)
                throw new InvalidOperationException("CLI exited before the loopback connection.");
            using var peer = await accept;
            try { await Serve(peer, Scenario.RejectCertificate, certificate, token); }
            catch (PeerTlsException) { /* Verify the client's independent rejection below. */ }
            await exited;
            string messages = await stdout;
            string log = await stderr;
            if (client.ExitCode != 1 || !messages.Contains("TcpConnected") || !log.Contains("NlaSelected") ||
                !log.Contains("TlsValidation") || !log.Contains("RemoteCertificateNameMismatch") || !log.Contains("UntrustedRoot"))
                throw new Exception("Missing certificate failure or wrong CLI exit status.");
            if (report)
            {
                string line = log.Split('\n').Single(x => x.StartsWith('{'));
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.GetProperty("failureCode").GetString() != "CertificateValidation" ||
                    root.GetProperty("history").GetArrayLength() != 0 || root.GetProperty("lastStage").GetString() != "NlaSelected")
                    throw new Exception("Unexpected failure report.");
                Console.WriteLine("PASS Packaged CLI exports structured failure only, without diagnostic history");
            }
            string combined = messages + log;
            foreach (var forbidden in new[] { fingerprint, "127.0.0.1", "localhost", "User:", "Password:", "Domain (optional):",
                                              "ContinueOnce", "CredSspStarted", "CredentialsDelegated", "SessionActive", "Finished" })
                if (combined.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Unexpected identifying data, credential prompt, or success indicator.");
            Console.WriteLine(pin ? "PASS packaged CLI pin never overrides a PKI error" :
                "PASS packaged CLI rejects loopback before CredSSP and reports only safe diagnostics");
        }
        finally
        {
            if (!client.HasExited)
            {
                try { client.Kill(); }
                catch (InvalidOperationException) when (client.HasExited) { }
                await client.WaitForExitAsync();
            }
        }
    }

    internal static X509Certificate2 CreateServerCertificate()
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
        Func<RdpRevocationWarning, CancellationToken, RdpCertificateDecision>? prompt = null,
        Func<RdpSelfSignedWarning, CancellationToken, RdpCertificateDecision>? selfSigned = null,
        string target = "localhost")
    {
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = testDeadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        using var peer = await listener.AcceptTcpClientAsync(token);

        Task server = Serve(peer, scenario, certificate, token);
        Task check = CheckClient(client, scenario, certificate, token, prompt, selfSigned, target);
        try { await Task.WhenAll(server, check); }
        catch
        {
            // A remote TLS alert or close is normal only when the client independently
            // observed the expected rejection. Preserve both stacks on every failure.
            if (scenario != Scenario.ApproveCertificate && check.IsCompletedSuccessfully &&
                server.Exception?.InnerException is PeerTlsException) return;
            var failures = new List<Exception>();
            if (!server.IsCompletedSuccessfully) failures.Add(Failure("server", server));
            if (!check.IsCompletedSuccessfully) failures.Add(Failure("client", check));
            throw new AggregateException($"Loopback {scenario} failed.", failures);

            Exception Failure(string side, Task task) => new InvalidOperationException(
                $"Loopback {side} ({scenario}).", task.Exception?.InnerException ?? new OperationCanceledException(token));
        }
    }

    private static async Task CheckClient(TcpClient client, Scenario scenario, X509Certificate2? certificate,
        CancellationToken token, Func<RdpRevocationWarning, CancellationToken, RdpCertificateDecision>? prompt,
        Func<RdpSelfSignedWarning, CancellationToken, RdpCertificateDecision>? selfSigned, string target)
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
                var options = new RdpClientOptions
                {
                    EnableReliableUdp = selfSigned != null && target == "127.0.0.1",
                    EnableDisplayControl = true, KeyboardLayout = 0x0411,
                    OnRevocationUnavailable = prompt, OnSelfSignedCertificate = selfSigned,
                    ConnectTimeout = scenario == Scenario.Silent ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(5)
                };
                if (options.EnableReliableUdp) options.Validate();
                await using var tls = await CredSspClient.EstablishForSessionAsync(stream,target,options,3391,token);
                if (scenario == Scenario.ApproveCertificate && tls.IsEncrypted && tls.IsSigned &&
                    tls.RemoteCertificate?.Equals(certificate) == true)
                {
                    await tls.ShutdownAsync();
                    return;
                }
            }
            catch (OperationCanceledException) when (scenario == Scenario.CancelCertificate && !token.IsCancellationRequested)
            { return; }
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
