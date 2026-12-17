using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using SuirenSDK.RDP;

internal static class ReliableUdpTests
{
    private static readonly byte[] Request = [2,0,0,0, 7,0,0,0, 1,0,0,0, .. "TestCookie123456"u8];
    private static readonly byte[] Response = [1,4,0,4, 0,0,0,0];

    internal static async Task RunAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        await Negotiation(token);
        await Tunnel(token);
        await Datagram(token);
        await RejectCertificate(token);
    }

    private static async Task Negotiation(CancellationToken token)
    {
        var options = new RdpClientOptions { EnableReliableUdp = true };
        byte[] extensions = Convert.FromHexString("06C00800000000000AC0080001000000");
        McsTests.Check(McsConnection.ConnectInitial(options).AsSpan().EndsWith(extensions) &&
            !McsConnection.ConnectInitial(new()).AsSpan().EndsWith(extensions),
            "UDP requests the message channel and reliable transport only on opt-in");
        byte[] response = [.. McsTests.Response[..^8], .. Convert.FromHexString("030C0C00EF030100F0030000040C0600F103080C080001020000")];
        foreach (int offset in new[] {2,38,46,60}) response[offset] += 18;
        byte[] Join(byte last) => McsTests.Frame([0x3e,0,0,9,3,last,3,last]);
        byte[] Packet(byte last, byte[] payload) =>
            McsTests.Frame([0x68,0,1,3,last,0x70,(byte)payload.Length,..payload]);
        var primary = new ScriptedStream([.. McsTests.Frame(response), .. McsTests.Frame([0x2e,0,0,9]),
            .. Join(0xf2), .. Join(0xef), .. Join(0xf1), .. Join(0xf0),
            .. Packet(0xf1, Request), .. Packet(0xef, [5,6,7])]);
        var mcs = await McsConnection.OpenAsync(primary, options, token);
        McsTests.Check(mcs.MessageChannel == 1009 && mcs.Transports == 0x201 &&
            mcs.Channels["drdynvc"] == 1008 && primary.Sent.Count == 7, "UDP joins GCC message and DVC channels");
        int attempts = 0;
        using var tunnel = new ReliableTunnel(_ => { attempts++; throw new AuthenticationException(); });
        mcs = mcs with { Tunnel = tunnel };
        var next = await mcs.ReceiveAsync(token);
        McsTests.Check(attempts == 1 && !tunnel.Ready && next.Span.SequenceEqual(new byte[] {5,6,7}) &&
            primary.Sent[^1].AsSpan().EndsWith(Convert.FromHexString("040000000700000004400080")),
            "UDP TLS failure returns E_ABORT and preserves the main TCP stream");
        await tunnel.InitiateAsync(Request, true, true, token);
        McsTests.Check(attempts == 1, "UDP setup cannot repeat after E_ABORT");
        response[^10] = 0xef;
        try { await McsConnection.OpenAsync(new ScriptedStream(McsTests.Frame(response)), options, token); throw new Exception(); }
        catch (InvalidDataException) { McsTests.Check(true, "UDP message channel cannot alias the global channel"); }
    }

    private static async Task Tunnel(CancellationToken token)
    {
        byte[] create = [0x10, 17, .. "Microsoft::Windows::RDS::Graphics\0"u8];
        var side = new ScriptedStream([.. Response, 2, (byte)create.Length, 0, 4, .. create]);
        using var debug = new StringWriter();
        using var tunnel = new ReliableTunnel(_ => Task.FromResult<Stream>(side), new StageOutput(TextWriter.Null, debug));
        var result = await tunnel.InitiateAsync(Request, true, false, token);
        McsTests.Check(result is null && tunnel.Ready && side.Sent.Single().AsSpan().SequenceEqual(
            (byte[])[0,24,0,4,7,0,0,0,0,0,0,0, .. Request[12..]]),
            "UDP tunnel correlates the request on the secured side stream only");
        var main = new ScriptedStream(ChannelTests.Indication(1008,[0x50,0,1,0]));
        var mcs = new McsConnection(main,1010,1007) { Tunnel = tunnel,
            Channels = new Dictionary<string,int> { ["drdynvc"] = 1008 } };
        var reader = new ShareReader(mcs);
        var caps = await reader.NextOutputAsync(token);
        var channel = await reader.NextOutputAsync(token);
        McsTests.Check(caps.Channel == 1008 && channel.Channel == -1 && channel.Payload.Span.SequenceEqual(create),
            "UDP and TCP read arbitration preserves both completed messages");
        tunnel.Arrived(create, true);
        byte[] reply = [0x10,17,0,0,0,0];
        McsTests.Check(await tunnel.TrySendAsync(reply, token) &&
            side.Sent[^1].AsSpan().SequenceEqual((byte[])[2,6,0,4, .. reply]),
            "UDP DVC replies use the transport chosen for CREATE");
        try { tunnel.Arrived([0x30,17,0],false); throw new Exception(); }
        catch (InvalidDataException) { McsTests.Check(true, "UDP channel cannot silently change transport"); }
        tunnel.Arrived([0x40,17],true);
        await tunnel.TrySendAsync([0x40,17],token);
        tunnel.Arrived(create,false);
        McsTests.Check(!await tunnel.TrySendAsync(reply,token) && !debug.ToString().Contains("TestCookie") &&
            debug.ToString().Contains("FirstReliableUdpData"), "UDP debug stages omit cookies and released IDs can be reused on TCP");
        var rejected = new ScriptedStream([1,4,0,4,1,0,0,0]);
        using var refusal = new ReliableTunnel(_ => Task.FromResult<Stream>(rejected));
        McsTests.Check((await refusal.InitiateAsync(Request, true, true, token))!.AsSpan().EndsWith(new byte[] {4,64,0,128})
            && !refusal.Ready && !rejected.CanRead, "UDP tunnel rejection disposes the side transport");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var cancelledTunnel = new ReliableTunnel(_ => throw new OperationCanceledException(cancelled.Token));
        try { await cancelledTunnel.InitiateAsync(Request, true, true, cancelled.Token); throw new Exception(); }
        catch (OperationCanceledException) { McsTests.Check(true, "UDP cancellation is not a TCP fallback"); }
        try { await ReliableTunnel.ReadDataAsync(new ScriptedStream([2,1,0,3,5]),token); throw new Exception(); }
        catch (InvalidDataException) { McsTests.Check(true, "UDP malformed tunnel header rejected"); }
    }

    private static uint Number(byte[] packet, int offset) => BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(offset));
    private static void Set(byte[] packet, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(offset),value);

    private static async Task RejectCertificate(CancellationToken token)
    {
        using var certificate = TlsTests.CreateServerCertificate();
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)peer.LocalEndPoint!;
        using var rejected = new CancellationTokenSource();
        var server = Serve();
        var client = ReliableTunnel.OpenTlsAsync(endpoint, "localhost", certificate.RawData, token);
        if (await Task.WhenAny(server, client) == server && server.IsFaulted) await server;
        try { using var unexpected = await client; throw new Exception("Untrusted UDP TLS certificate accepted."); }
        catch (AuthenticationException)
        {
            // UDP has no stream EOF. Only interrupt the peer once the client
            // has actually rejected the certificate (never on timeout).
            rejected.Cancel();
            await server;
            McsTests.Check(true, "UDP TLS loopback rejects an untrusted leaf even when it matches the primary certificate");
        }

        async Task Serve()
        {
            byte[] syn = new byte[1232];
            var received = await peer.ReceiveFromAsync(syn, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), token);
            await peer.ConnectAsync(received.RemoteEndPoint, token);
            uint theirs = Number(syn, 8);
            Set(syn,0,theirs); Set(syn,4,0x00400005); Set(syn,8,100);
            await peer.SendAsync(syn, SocketFlags.None, token);
            using var raw = ReliableUdpStream.FromHandshake(peer,100,theirs,64);
            using var serverTls = new System.Net.Security.SslStream(raw);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, rejected.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                await serverTls.AuthenticateAsServerAsync(new()
                {
                    ServerCertificate = certificate, AllowTlsResume = false, EnabledSslProtocols = SslProtocols.Tls12
                }, timeout.Token);
                if (await serverTls.ReadAsync(new byte[1],timeout.Token) != 0)
                    throw new Exception("Unexpected plaintext over untrusted UDP.");
            }
            catch (OperationCanceledException) when (rejected.IsCancellationRequested && !token.IsCancellationRequested) { }
            catch (Exception e) when (e is AuthenticationException or IOException or SocketException) { }
        }
    }

    private static async Task Datagram(CancellationToken token)
    {
        using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var start = ReliableUdpStream.ConnectAsync((IPEndPoint)peer.Client.LocalEndPoint!, token);
        var received = await peer.ReceiveAsync(token);
        var syn = received.Buffer;
        var address = received.RemoteEndPoint;
        uint sequence = Number(syn,8);
        McsTests.Check(syn.Length == 1232 && Number(syn,0) == uint.MaxValue && Number(syn,4) == 0x00400001 &&
            Number(syn,12) == 0x04d004d0 && syn.AsSpan(16).IndexOfAnyExcept((byte)0) < 0,
            "UDP loopback SYN v1 has random sequence, MTUs and zero padding");
        Set(syn,0,sequence); Set(syn,4,0x00400005); Set(syn,8,0xfffffffe);
        await peer.SendAsync(syn, address, token);
        using var stream = await start;
        var ack = (await peer.ReceiveAsync(token)).Buffer;
        McsTests.Check(Number(ack,0) == 0xfffffffe && Number(ack,4) == 0x00400004,
            "UDP loopback ACK matches the peer's initial sequence");
        byte[] Data(uint id, byte value)
        {
            byte[] packet = [0,0,0,0,0,64,0,12,0,1,1,0,..new byte[8],value];
            Set(packet,0,sequence);
            Set(packet,12,id); Set(packet,16,id);
            return packet;
        }
        async Task<byte[]> Send(uint id, byte value)
        {
            await peer.SendAsync(Data(id,value), address, token);
            return (await peer.ReceiveAsync(token)).Buffer;
        }
        byte[] gap = await Send(0,66);
        McsTests.Check(Number(gap,0) == 0 && gap[10] == 1 && gap[11] == 0xc1, "UDP ACK vector reports the missing source after wrap");
        await Send(0,67);
        await Send(0xffffffff,65);
        var both = new byte[2];
        await stream.ReadExactlyAsync(both,token);
        McsTests.Check(both.SequenceEqual("AB"u8.ToArray()), "UDP loopback reorders and deduplicates across uint wrap");
        var write = stream.WriteAsync(new byte[1050], token).AsTask();
        var first = (await peer.ReceiveAsync(token)).Buffer;
        var retry = (await peer.ReceiveAsync(token)).Buffer;
        McsTests.Check(Number(first,16) == sequence + 1 && Number(retry,16) == sequence + 1 &&
            Number(retry,12) == Number(first,12) + 1 && !write.IsCompleted,
            "UDP retransmission retains source number and advances coded number");
        byte[] receipt = [0,0,0,0,0,64,0,4,0,1,1,0];
        Set(receipt,0,++sequence);
        await peer.SendAsync(receipt,address,token);
        byte[] end = (await peer.ReceiveAsync(token)).Buffer;
        Set(receipt,0,++sequence);
        await peer.SendAsync(receipt,address,token);
        await write;
        McsTests.Check(stream.Counters is { Data: >= 3, Retries: >= 1 }, "UDP measurement includes a deliberate retransmission");
        McsTests.Check(first.Length == 1044 && end.Length == 46 && Number(end,16) == sequence,
            "UDP reliable write segments at the limit and waits for all acknowledgements");
    }
}
