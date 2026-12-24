using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace SuirenSDK.RDP;

// MS-RDPEMT. Only reliable DVC traffic, no static channels, soft-sync or
// transport redirection. Never use data in the request to select an endpoint.
internal sealed class ReliableTunnel(Func<CancellationToken, Task<Stream>> connect, IProgress<RdpStage>? progress = null) : IDisposable
{
    private Stream? stream;
    private bool attempted, received;
    private readonly Dictionary<uint, bool> routes = [];
    private readonly CancellationTokenSource stop = new();
    private Task<(bool FastPath, byte[] Payload)>? tcp;
    private Task<byte[]>? udp;
    internal ReliableUdpStream? Transport { get; private set; }
    internal bool Ready => stream is not null;

    // Capture only the authenticated endpoint, never a credential or the main session.
    internal static ReliableTunnel ForPeer(IPEndPoint peer, string host, byte[] primary, IProgress<RdpStage>? progress) =>
        Create(peer,host,primary,progress);

    private static ReliableTunnel Create(IPEndPoint peer,string host,byte[] primary,IProgress<RdpStage>? progress)
    {
        ReliableTunnel? tunnel = null;
        tunnel = new(token => OpenTlsAsync(peer,host,primary,token,raw => tunnel!.Transport = raw),progress);
        return tunnel;
    }

    internal static async Task<Stream> OpenTlsAsync(IPEndPoint peer, string host, byte[] primary, CancellationToken token, Action<ReliableUdpStream>? ready = null)
    {
        var raw = await ReliableUdpStream.ConnectAsync(peer, token).ConfigureAwait(false);
        var tls = new SslStream(raw, false);
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online,
                AllowRenegotiation = false,
                AllowTlsResume = false,
                EncryptionPolicy = EncryptionPolicy.RequireEncryption
            }, token).ConfigureAwait(false);
            if (!tls.IsSigned || !tls.IsEncrypted || tls.RemoteCertificate is not { } cert ||
                !cert.GetRawCertData().AsSpan().SequenceEqual(primary))
                throw new AuthenticationException("Reliable UDP certificate mismatch.");
            ready?.Invoke(raw);
            return tls;
        }
        catch { tls.Dispose(); throw; }
    }

    internal async ValueTask<byte[]?> InitiateAsync(ReadOnlyMemory<byte> request, bool allowed, bool replyOnSuccess,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var reader = new PacketReader(request);
        reader.Expect([2,0,0,0]);
        uint id = reader.U32();
        int kind = reader.U16();
        if (reader.U16() != 0 || reader.Remaining != 16 || kind is not (1 or 2)) throw Invalid();
        if (kind == 1 && allowed && !attempted)
        {
            attempted = true;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            byte[] create = new byte[28];
            create[1] = 24; create[3] = 4;
            BinaryPrimitives.WriteUInt32LittleEndian(create.AsSpan(4), id);
            reader.Take(16).Span.CopyTo(create.AsSpan(12));
            Stream? candidate = null;
            try
            {
                progress?.Report(RdpStage.ReliableUdpConnecting);
                candidate = await connect(limit.Token).ConfigureAwait(false);
                await candidate.WriteAsync(create, limit.Token).ConfigureAwait(false);
                var response = new byte[8];
                await candidate.ReadExactlyAsync(response, limit.Token).ConfigureAwait(false);
                if (!response.AsSpan().SequenceEqual(new byte[] { 1,4,0,4,0,0,0,0 })) throw Invalid();
                token.ThrowIfCancellationRequested();
                stream = candidate;
                candidate = null;
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is (OperationCanceledException or IOException
                or AuthenticationException or SocketException or TimeoutException or InvalidDataException))
            {
                // The primary session remains authenticated. Do not reauthenticate.
            }
            finally { Array.Clear(create); candidate?.Dispose(); }
            progress?.Report(Ready ? RdpStage.ReliableUdpReady : RdpStage.ReliableUdpUnavailable);
            if (Ready) return replyOnSuccess ? Response(0) : null;
        }
        return Response(0x80004004);

        byte[] Response(uint code) => RdpWire.Build(w => { w.Write(4u); w.Write(id); w.Write(code); });
    }

    // Keep the losing read until its next turn. A caller's cancellation must
    // never cancel a background read after a successful ReadEventAsync.
    private bool preferUdp;
    internal async ValueTask<(bool FastPath, byte[] Payload, bool Tunnel)> NextAsync(Stream primary, CancellationToken token)
    {
        tcp ??= RdpWire.ReadFrameAsync(primary, stop.Token, true).AsTask();
        udp ??= ReadDataAsync(stream!, stop.Token);
        await Task.WhenAny(tcp, udp).WaitAsync(token).ConfigureAwait(false);
        if (udp.IsCompleted && (!tcp.IsCompleted || preferUdp))
        {
            var data = await udp.ConfigureAwait(false);
            udp = null;
            preferUdp = false;
            if (!received) { received = true; progress?.Report(RdpStage.FirstReliableUdpData); }
            return (false, data, true);
        }
        var frame = await tcp.ConfigureAwait(false);
        tcp = null;
        preferUdp = true;
        return (frame.FastPath, frame.Payload, false);
    }

    internal static async Task<byte[]> ReadDataAsync(Stream input, CancellationToken token)
    {
        byte[] header = new byte[4];
        await input.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(1));
        if (header[0] != 2 || header[3] != 4 || length == 0) throw Invalid();
        byte[] data = new byte[length];
        await input.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return data;
    }

    // MS-RDPEDYC 1.3.2. A channel stays on the transport where CREATE arrived.
    // A rejected CREATE must also be answered on its own transport.
    private static (int Command, uint Id) Header(byte[] data)
    {
        var p = new PacketReader(data);
        int b = p.Byte();
        if (b >> 4 == 5)
        {
            if (!DvcCapabilities.IsHeader(b)) throw DvcCapabilities.Invalid(b, "DvcCapsHeader");
            return (5, 0);
        }
        uint id = (b & 3) switch { 0 => (uint)p.Byte(), 1 => (uint)p.U16(), 2 => p.U32(), _ => throw Invalid() };
        if (b >> 4 == 4) p.End();
        return (b >> 4, id);
    }

    internal void Arrived(byte[] data, bool tunnel)
    {
        var (cmd, id) = Header(data);
        if (cmd == 5)
        {
            if (tunnel) throw Invalid();
            return;
        }
        if (cmd == 1)
        {
            if (routes.Count >= 64 || !routes.TryAdd(id, tunnel)) throw Invalid();
        }
        else if (!routes.TryGetValue(id, out bool side))
        {
            // A rejected CREATE already removed this route. An unsolicited
            // CLOSE is ignored by the final DVC handler, never routed as DATA.
            if (cmd != 4) throw Invalid();
        }
        else if (side != tunnel) throw Invalid();
    }

    internal async ValueTask<bool> TrySendAsync(byte[] data, CancellationToken token)
    {
        var (cmd, id) = Header(data);
        if (cmd == 5) return false;
        if (!routes.TryGetValue(id, out bool side)) throw Invalid();
        if (cmd == 4 || (cmd == 1 && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(data.Length - 4)) != 0))
            routes.Remove(id);
        if (!side) return false;
        if (data.Length is 0 or > 65535) throw Invalid();
        var packet = new byte[4 + data.Length];
        packet[0] = 2; packet[3] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(1), (ushort)data.Length);
        data.CopyTo(packet, 4);
        await stream!.WriteAsync(packet, token).ConfigureAwait(false);
        return true;
    }

    private static InvalidDataException Invalid() => new("Invalid reliable multitransport message.");
    public void Dispose()
    {
        stop.Cancel();
        Interlocked.Exchange(ref stream, null)?.Dispose();
        Observe(tcp);
        Observe(udp);
        static void Observe(Task? pending)
        {
            if (pending is not null)
                _ = pending.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
