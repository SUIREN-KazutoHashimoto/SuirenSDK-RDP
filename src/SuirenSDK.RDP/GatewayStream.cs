using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SuirenSDK.RDP;

/// <summary>MS-TSGU over WSS. Choose exactly one gateway identity source.
/// A PAA provider returns a fresh, owned blob after its own interactive authentication.
/// The SDK clears that array after use. Do not return a cached or shared array.</summary>
public sealed record RdpGatewayOptions(string Host)
{
    public int Port { get; init; } = 443;
    public bool UseWindowsAuthentication { get; init; }
    public Func<CancellationToken, ValueTask<byte[]>>? AcquirePaaCookieAsync { get; init; }
    public Uri? Proxy { get; init; }
    public X509Certificate2? ClientCertificate { get; init; }
    public string? ServerCertificateSha256 { get; init; }
    public override string ToString() => nameof(RdpGatewayOptions);

    internal void Validate()
    {
        if (Uri.CheckHostName(Host) != UriHostNameType.Dns || Host.Length > 253 ||
            Port is < 1 or > 65535 || UseWindowsAuthentication == (AcquirePaaCookieAsync is not null))
            throw new ArgumentException("Invalid gateway host, port or authentication method.");
        CertificateValidation.ValidatePin(ServerCertificateSha256);
        if (ClientCertificate!=null && (!ClientCertificate.HasPrivateKey || Proxy is { IsAbsoluteUri:true, Scheme:"https" }))
            throw new ArgumentException("A gateway client certificate requires a private key and separate proxy identity.");
        if (ServerCertificateSha256 != null && Proxy is { IsAbsoluteUri:true, Scheme:"https" })
            throw new ArgumentException("An HTTPS proxy has an independent TLS identity.");
        if (Proxy is not null && (!Proxy.IsAbsoluteUri || Proxy.Scheme is not ("http" or "https" or "socks5") ||
            !string.IsNullOrEmpty(Proxy.UserInfo) || Proxy.AbsolutePath != "/" || Proxy.Query != "" ||
            Proxy.Fragment != "" || Proxy.Port <= 0 || string.IsNullOrEmpty(Proxy.Host)))
            throw new ArgumentException("Expected a proxy origin without user information.");
    }
}

// MS-TSGU 2.2.10, 3.3. The outer WebSocket and inner RDP TLS connections
// authenticate different peers. Never send an RDP password to the gateway.
internal sealed class GatewayStream(WebSocket socket, IDisposable? owner = null) : Stream
{
    private readonly SemaphoreSlim send = new(1, 1);
    private ReadOnlyMemory<byte> pending;
    private int disposed;
    private readonly CancellationTokenSource lifetime = new();

    internal static async Task<GatewayStream> OpenAsync(RdpClientOptions options, string target, int port,
        IProgress<RdpStage>? progress, CancellationToken token)
    {
        var gateway = options.Gateway!;
        var endpoint = new UriBuilder("wss", gateway.Host, gateway.Port, "/remoteDesktopGateway/").Uri;
        var https = new UriBuilder(endpoint) { Scheme = "https", Port = gateway.Port }.Uri;
        CredentialCache? credentials = null;
        if (gateway.UseWindowsAuthentication)
        {
            credentials = new();
            credentials.Add(https, "Negotiate", CredentialCache.DefaultNetworkCredentials);
        }
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = gateway.Proxy is not null,
            Proxy = gateway.Proxy is null ? null : new GatewayProxy(gateway.Proxy),
            Credentials = credentials,
            SslOptions = new SslClientAuthenticationOptions
            {
                AllowRenegotiation = false, AllowTlsResume = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                CertificateRevocationCheckMode = X509RevocationMode.Online
            }
        };
        if (gateway.ClientCertificate is { } certificate) handler.SslOptions.ClientCertificates = new X509CertificateCollection { certificate };
        if (gateway.ServerCertificateSha256 is { } pin)
            handler.SslOptions.RemoteCertificateValidationCallback = (_,remote,_,errors) =>
                GatewayProxy.Matches(pin,remote,errors);
        var invoker = new HttpMessageInvoker(handler);
        var client = new ClientWebSocket();
        var stream = new GatewayStream(client, invoker);
        try
        {
            client.Options.SetRequestHeader("RDG-Connection-Id", Guid.NewGuid().ToString("B"));
            client.Options.SetRequestHeader("Cache-Control", "no-store");
            client.Options.SetRequestHeader("Accept", "*/*");
            if (!gateway.UseWindowsAuthentication) client.Options.SetRequestHeader("Authorization", "PAA");
            progress?.Report(RdpStage.GatewayConnecting);
            await client.ConnectAsync(endpoint, invoker, token).ConfigureAwait(false);
            await stream.EstablishAsync(options, target, port, progress, token).ConfigureAwait(false);
            return stream;
        }
        catch (Exception e) when (e is HttpRequestException or WebSocketException)
        {
            stream.Dispose();
            throw new IOException("RD Gateway transport failed.");
        }
        catch { stream.Dispose(); throw; }
    }

    private static InvalidDataException Bad() => new("Invalid RD Gateway packet.");
    private static void RequireSuccess(PacketReader reply)
    {
        if (reply.U32() != 0) throw new AuthenticationException("RD Gateway rejected the request.");
    }

    internal async Task EstablishAsync(RdpClientOptions options, string target, int port, IProgress<RdpStage>? progress,
        CancellationToken token)
    {
        string name = options.Validate();
        if (Uri.CheckHostName(target) == UriHostNameType.Unknown || target.Length > 253 || port is < 1 or > 65535)
            throw new ArgumentException("Invalid gateway target.");
        var provider = options.Gateway!.AcquirePaaCookieAsync;
        ushort extended = provider is null ? (ushort)0 : (ushort)2;
        await SendAsync(1, new byte[] {1,0,0,0,(byte)extended,0}, token).ConfigureAwait(false);
        var hello = await ExpectAsync(2, token).ConfigureAwait(false);
        RequireSuccess(hello);
        if (hello.Byte() != 1 || hello.Byte() != 0) throw Bad();
        hello.U16();
        if ((hello.U16() & extended) != extended) throw new AuthenticationException("Gateway authentication unavailable.");
        hello.End();

        if (provider is null) await SendAsync(4, new byte[8], token).ConfigureAwait(false);
        else
        {
            progress?.Report(RdpStage.GatewayAuthenticationRequested);
            byte[]? cookie;
            try { cookie = await provider(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { throw new AuthenticationException("Gateway authentication failed."); }
            if (cookie is null) throw new AuthenticationException("Missing gateway authentication.");
            try
            {
                token.ThrowIfCancellationRequested();
                if (cookie.Length is 0 or > 65535) throw new AuthenticationException("Invalid gateway authentication.");
                byte[] body = new byte[10 + cookie.Length];
                body[4] = 1;
                BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), (ushort)cookie.Length);
                cookie.CopyTo(body, 10);
                try { await SendAsync(4, body, token).ConfigureAwait(false); }
                finally { CryptographicOperations.ZeroMemory(body); }
            }
            finally { CryptographicOperations.ZeroMemory(cookie); }
        }

        var tunnel = await ExpectAsync(5, token).ConfigureAwait(false);
        tunnel.U16(); // serverVersion
        RequireSuccess(tunnel);
        int fields = tunnel.U16();
        tunnel.U16();
        if ((fields & ~3) != 0) throw new RdpUnsupportedException("Additional gateway policy or consent required.");
        if ((fields & 1) != 0) tunnel.U32();
        if ((fields & 2) != 0 && tunnel.U32() != 0) throw new RdpUnsupportedException("Unexpected gateway capabilities.");
        tunnel.End();
        progress?.Report(RdpStage.GatewayTunnelCreated);

        byte[] client = Encoding.Unicode.GetBytes(name + "\0");
        await SendAsync(6, RdpWire.Build(w => { w.U16(0); w.U16(client.Length); w.Write(client); }), token).ConfigureAwait(false);
        var auth = await ExpectAsync(7, token).ConfigureAwait(false);
        RequireSuccess(auth);
        fields = auth.U16();
        auth.U16();
        if ((fields & ~3) != 0) throw new RdpUnsupportedException("Additional gateway authorization required.");
        uint blocked = (fields & 1) != 0 ? auth.U32() : 0;
        if ((fields & 2) != 0 && auth.U32() != 0) throw new RdpUnsupportedException("Gateway requires an idle timeout.");
        auth.End();
        bool clip = options.EnableClipboardText || options.ComplexClipboard;
        if ((options.Devices is { Policy: not 0 } device && (blocked & (device.Policy | 0x40000000)) != 0) ||
            ((blocked & 0x40000000) != 0 && (clip || options.EnableAudioInput || options.EnableAudioOutput)) ||
            ((blocked & 8) != 0 && clip) || ((blocked & 1) != 0 && options.EnableClipboardFiles) ||
            ((blocked & 16) != 0 && options.EnableAudioInput) || (blocked & ~0xc000001fu) != 0)
            throw new AuthenticationException("Gateway redirection policy does not allow the requested channels.");

        var resource = Encoding.Unicode.GetBytes(target + "\0");
        await SendAsync(8, RdpWire.Build(w =>
        {
            w.Write((byte)1); w.Write((byte)0); w.U16(port); w.U16(3);
            w.U16(resource.Length); w.Write(resource);
        }), token).ConfigureAwait(false);
        var channel = await ExpectAsync(9, token).ConfigureAwait(false);
        RequireSuccess(channel);
        fields = channel.U16();
        channel.U16();
        if ((fields & ~7) != 0) throw Bad();
        if ((fields & 1) != 0) channel.U32();
        if ((fields & 4) != 0) channel.U16();
        if ((fields & 2) != 0) channel.Take(channel.U16()); // No RDG UDP socket.
        channel.End();
        progress?.Report(RdpStage.GatewayChannelReady);
        _ = KeepAliveAsync(lifetime.Token);
    }

    private async Task KeepAliveAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                await SendAsync(13, default, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException)
        { Dispose(); }
    }

    private async ValueTask SendAsync(int type, ReadOnlyMemory<byte> body, CancellationToken token)
    {
        await send.WaitAsync(token).ConfigureAwait(false);
        try
        {
            byte[] packet = new byte[8 + body.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(packet, (ushort)type);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), packet.Length);
            body.CopyTo(packet.AsMemory(8));
            try { await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, token).ConfigureAwait(false); }
            finally { if (type == 4) CryptographicOperations.ZeroMemory(packet); }
        }
        catch (WebSocketException) { throw new IOException("Gateway send failed."); }
        finally { send.Release(); }
    }

    private async ValueTask ReceiveExactlyAsync(Memory<byte> data, CancellationToken token)
    {
        while (!data.IsEmpty)
        {
            ValueWebSocketReceiveResult result;
            try { result = await socket.ReceiveAsync(data, token).ConfigureAwait(false); }
            catch (WebSocketException) { throw new IOException("Gateway receive failed."); }
            if (result.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException();
            if (result.MessageType != WebSocketMessageType.Binary || result.Count == 0) throw Bad();
            data = data[result.Count..];
        }
    }

    private async ValueTask<PacketReader> ExpectAsync(int type, CancellationToken token)
    {
        var header = new byte[8];
        for (int n = 0; n < 32; n++)
        {
            await ReceiveExactlyAsync(header, token).ConfigureAwait(false);
            var r = new PacketReader(header);
            int actual = r.U16();
            if (r.U16() != 0) throw Bad();
            uint length = r.U32();
            if (length is < 8 or > 131072) throw Bad();
            if (actual == 13 && length == 8)
            {
                await SendAsync(13, ReadOnlyMemory<byte>.Empty, token).ConfigureAwait(false);
                continue;
            }
            if (actual is 16 or 17)
            {
                if (length != 12) throw Bad();
                await ReceiveExactlyAsync(new byte[4], token).ConfigureAwait(false);
                if (actual == 16) await SendAsync(17, new byte[4], token).ConfigureAwait(false);
                throw new EndOfStreamException();
            }
            if (actual == 12) throw new RdpUnsupportedException("Gateway reauthentication required.");
            if (actual != type) throw Bad();
            var body = new byte[length - 8];
            await ReceiveExactlyAsync(body, token).ConfigureAwait(false);
            return new(body);
        }
        throw Bad();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (buffer.IsEmpty) return 0;
        if (pending.IsEmpty)
        {
            var input = await ExpectAsync(10, token).ConfigureAwait(false);
            int size = input.U16();
            if (size == 0 || size != input.Remaining) throw Bad();
            pending = input.Take(size);
        }
        int count = Math.Min(buffer.Length, pending.Length);
        pending[..count].CopyTo(buffer);
        pending = pending[count..];
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        while (!buffer.IsEmpty)
        {
            int count = Math.Min(buffer.Length, 16384);
            var body = new byte[2 + count];
            BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)count);
            buffer[..count].CopyTo(body.AsMemory(2));
            await SendAsync(10, body, token).ConfigureAwait(false);
            buffer = buffer[count..];
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
        {
            lifetime.Cancel();
            socket.Dispose();
            owner?.Dispose();
            pending = default;
        }
        base.Dispose(disposing);
    }
    public override bool CanRead => disposed == 0;
    public override bool CanWrite => disposed == 0;
    public override bool CanSeek => false;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
