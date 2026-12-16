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

    public static async Task RunAsync()
    {
        await RunCase("TLS-only rejected before TLS or credentials", 1, runTlsServer: false);
        await RunCase("Untrusted loopback certificate rejected", 2, runTlsServer: true);
        await RunCase("Silent loopback peer times out", 2, runTlsServer: false, silent: true);
    }

    private static async Task RunCase(string name, byte protocol, bool runTlsServer, bool silent = false)
    {
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = testDeadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var pending = listener.AcceptTcpClientAsync(token);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        using var peer = await pending;
        var peerTask = Serve(peer.GetStream(), protocol, runTlsServer, silent, token);

        try
        {
            await using var unexpected = await TlsTransport.EstablishAsync(client.GetStream(), "localhost",
                silent ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(5), token);
            throw new Exception("An unauthorized or incomplete handshake succeeded.");
        }
        catch (RdpNegotiationException) when (protocol == 1) { }
        catch (AuthenticationException) when (runTlsServer) { }
        catch (TimeoutException) when (silent) { }

        await peerTask;
        Console.WriteLine("PASS " + name);
    }

    private static async Task Serve(NetworkStream peer, byte protocol, bool runTlsServer, bool silent,
        CancellationToken token)
    {
        byte[] request = new byte[19];
        await peer.ReadExactlyAsync(request, token);
        if (!request.SequenceEqual(SecurityNegotiation.CreateRequest()))
            throw new Exception("Unexpected request on loopback.");
        if (!silent)
        {
            byte[] confirm = HybridConfirm.ToArray();
            confirm[15] = protocol;
            await peer.WriteAsync(confirm, token);
        }
        if (!runTlsServer)
        {
            byte[] probe = new byte[1];
            if (await peer.ReadAsync(probe, token) != 0)
                throw new Exception("Unexpected bytes after rejected security negotiation.");
            return;
        }

        using var rsa = RSA.Create(2048);
        var requestCert = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        requestCert.CertificateExtensions.Add(san.Build());
        using var certificate = requestCert.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddMinutes(5));
        await using var ssl = new SslStream(peer, leaveInnerStreamOpen: true);
        try
        {
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, token);
            byte[] probe = new byte[1];
            if (await ssl.ReadAsync(probe, token) != 0)
                throw new Exception("Unexpected application data after untrusted certificate.");
        }
        catch (AuthenticationException) { /* Peer rejects the certificate. */ }
        catch (IOException) { /* Peer may close after rejecting the certificate. */ }
    }
}
