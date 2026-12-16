using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using SuirenSDK.RDP;

internal static class GatewayTests
{
    private static readonly RdpGatewayOptions Windows = new("gateway.example.org") { UseWindowsAuthentication = true };
    private static readonly RdpClientOptions Standard = new() { Gateway = Windows, ClientName = "client" };
    private static byte[] Pdu(int kind, byte[] payload) => RdpWire.Build(w =>
    {
        w.U16(kind); w.U16(0); w.Write(payload.Length + 8); w.Write(payload);
    });
    private static byte[] Reply(int kind, string hex) => Pdu(kind, Convert.FromHexString(hex));
    private static byte[] Hello => Reply(2, "00000000010000000300");
    private static byte[] Tunnel => Reply(5, "010000000000030000000100000000000000");
    private static byte[] Auth => Reply(7, "0000000000000000");
    private static byte[] Channel => Reply(9, "000000000100000001000000");

    internal static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        Standard.Validate();
        foreach (var invalid in new[] {
            Standard with { Gateway = new("gateway.example.org") },
            Standard with { Gateway = Windows with { Host = "https://gateway.example.org" } },
            Standard with { Gateway = Windows with { Proxy = new("http://user@proxy.example.org") } },
            Standard with { Gateway = Windows with { Proxy = new("https://proxy.example.org/a") } },
            Standard with { Gateway = Windows with { AcquirePaaCookieAsync = _ => ValueTask.FromResult(Array.Empty<byte>()) } },
            Standard with { EnableReliableUdp = true }, Standard with { TcpRetryCount = 1 },
            Standard with { OnSelfSignedCertificate = (_,_) => RdpCertificateDecision.ContinueOnce }
        })
        {
            try { invalid.Validate(); throw new Exception("Unexpected gateway options."); }
            catch (ArgumentException) { }
        }
        McsTests.Check(new RdpClientOptions().Gateway is null && !Windows.ToString().Contains("gateway.example.org"),
            "Gateway requires separate authentication, strict TLS and an origin-only proxy");

        int calls = 0;
        byte[] cookie = "synthetic"u8.ToArray();
        var gateway = new RdpGatewayOptions("gateway.example.org")
        {
            AcquirePaaCookieAsync = _ => { calls++; return ValueTask.FromResult(cookie); },
            Proxy = new("http://proxy.example.org:3128/")
        };
        var options = Standard with { Gateway = gateway };
        McsTests.Check(options.ForSession().Gateway is null && options.Gateway == gateway,
            "Gateway PAA provider is not retained in the live session options");
        var peer = new Script([.. Hello, .. Tunnel, .. Auth, .. Channel,
            .. Pdu(13, []), .. Pdu(10, [3,0,1,2,3]), .. Pdu(10, [1,0,4]), .. Pdu(16,new byte[4])]);
        using var log = new StringWriter();
        using (var stream = new GatewayStream(peer))
        {
            await stream.EstablishAsync(options, "host.example.org", 3389, new StageOutput(TextWriter.Null, log), token);
            McsTests.Check(peer.Sent.Count == 4 && peer.Sent[0].SequenceEqual(Reply(1,"010000000200")) &&
                peer.Sent[1].AsSpan(8).SequenceEqual((byte[])[0,0,0,0,1,0,0,0,9,0,.. "synthetic"u8]) &&
                calls == 1 && cookie.All(b => b == 0), "Gateway requests PAA only after negotiation and clears the supplied cookie");
            McsTests.Check(peer.Sent[2].AsSpan(8).SequenceEqual((byte[])[0,0,14,0,.. Encoding.Unicode.GetBytes("client\0")]) &&
                peer.Sent[3].AsSpan(8).SequenceEqual((byte[])[1,0,0x3d,0xd,3,0,34,0,.. Encoding.Unicode.GetBytes("host.example.org\0")]),
                "Gateway authorization and resource request encode client name, target and port");
            McsTests.Check(log.ToString().Contains("GatewayChannelReady") && !log.ToString().Contains("synthetic") &&
                !log.ToString().Contains("example.org") && !log.ToString().Contains("client"),
                "Gateway stages never contain endpoints, client name or authentication bytes");
            byte[] actual = new byte[4];
            await stream.ReadExactlyAsync(actual, token);
            McsTests.Check(actual.SequenceEqual(new byte[] {1,2,3,4}) && peer.Sent[^1].SequenceEqual(Pdu(13,[])),
                "Gateway handles fragmented headers, keepalive and split data");
            await stream.WriteAsync(new byte[16391], token);
            McsTests.Check(peer.Sent[^2].Length == 16394 && peer.Sent[^1].Length == 17 &&
                BinaryPrimitives.ReadUInt16LittleEndian(peer.Sent[^1].AsSpan(8)) == 7, "Gateway limits each outgoing data packet");
            try { await stream.ReadExactlyAsync(new byte[1],token); throw new Exception("Gateway close ignored."); }
            catch (EndOfStreamException)
            { McsTests.Check(peer.Sent[^1].SequenceEqual(Pdu(17,new byte[4])), "Gateway acknowledges a server-initiated close"); }
        }
        McsTests.Check(peer.Disposed, "Gateway stream owns the WebSocket lifetime");

        async Task Reject(byte[] packets, RdpClientOptions configuration, int sent, string message)
        {
            var fake = new Script(packets);
            using var stream = new GatewayStream(fake);
            try { await stream.EstablishAsync(configuration, "host.example.org",3389,null,token); throw new Exception(message); }
            catch (Exception e) when (e is AuthenticationException or InvalidDataException or RdpUnsupportedException)
            { McsTests.Check(fake.Sent.Count == sent, message); }
        }
        await Reject(Reply(2,"00000000010000000000"),options,1,"Gateway cannot downgrade required PAA");
        McsTests.Check(calls == 1,"Gateway rejection before negotiation does not call the PAA provider");
        await Reject([..Hello,..Reply(5,"01000500008000000000")],Standard,2,"Gateway CAP denial stops before resource authorization");
        await Reject([..Hello,..Reply(5,"01000000000010000000")],Standard,2,"Gateway never accepts a consent notice automatically");
        await Reject([..Hello,..Tunnel,..Reply(7,"000000000100000008000000")],
            Standard with { EnableClipboardText = true },3,"Gateway clipboard policy enforced before channel creation");
        await Reject([..Hello,..Tunnel,..Auth,..Reply(9,"0500008000000000")],Standard,4,"Gateway RAP denial stops before RDP");
        await Reject([2,0,0,0,255,255,255,255],Standard,1,"Gateway oversized packet rejected before allocation");
        await Reject([.. Hello, .. Tunnel, .. Reply(7,"000000000200000005000000")],Standard,3,
            "Gateway cannot ignore a required idle policy");
        foreach (var (flag, device) in new (string, RdpDeviceOptions)[]
        {
            ("01", new() { Drive = new RdpReadOnlyDrive(new Dictionary<string,byte[]>()) }),
            ("02", new() { ReceivePrintJobs = true }),
            ("04", new() { EnableSerialPort = true }),
            ("10", new() { EnableVirtualCamera = true })
        })
            await Reject([..Hello,..Tunnel,..Reply(7,"0000000001000000" + flag + "000000")],
                Standard with { Devices = device },3,"Gateway blocks device class " + flag);
        await RejectUntrustedAsync(token);
    }

    private static async Task RejectUntrustedAsync(CancellationToken token)
    {
        using var cert = TlsTests.CreateServerCertificate();
        using var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        bool called = false;
        var gateway = new RdpGatewayOptions("localhost")
        {
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            AcquirePaaCookieAsync = _ => { called = true; return ValueTask.FromResult(new byte[1]); }
        };
        var server = ServeAsync();
        var client = GatewayStream.OpenAsync(Standard with { Gateway = gateway }, "target.example.org",3389,null,token);
        if (await Task.WhenAny(client,server) == server && server.IsFaulted) await server;
        try { using var unexpected = await client; throw new Exception("Untrusted gateway accepted."); }
        catch (IOException)
        {
            await server;
            McsTests.Check(!called,"Gateway WSS loopback rejects untrusted TLS before any PAA provider or HTTP request");
        }
        async Task ServeAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var ssl = new SslStream(peer.GetStream());
            try
            {
                await ssl.AuthenticateAsServerAsync(new() { ServerCertificate = cert, AllowTlsResume = false },token);
                if (await ssl.ReadAsync(new byte[1], token) != 0) throw new Exception("Untrusted WSS received HTTP.");
            }
            catch (Exception e) when (e is AuthenticationException or IOException) { }
        }
    }

    private sealed class Script(byte[] bytes) : WebSocket
    {
        internal readonly List<byte[]> Sent = [];
        internal bool Disposed;
        private int offset;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override void Dispose() => Disposed = true;
        public override void Abort() => Dispose();
        public override Task CloseAsync(WebSocketCloseStatus status,string? description,CancellationToken token) => throw new NotSupportedException();
        public override Task CloseOutputAsync(WebSocketCloseStatus status,string? description,CancellationToken token) => throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> data,WebSocketMessageType kind,bool end,CancellationToken token)
        {
            if (!end || kind != WebSocketMessageType.Binary) throw new Exception();
            Sent.Add(data.ToArray());
            return Task.CompletedTask;
        }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> block,CancellationToken token)
        {
            int n = Math.Min(Math.Min(3, block.Count), bytes.Length - offset);
            if (n == 0) throw new Exception("Unexpected gateway read.");
            bytes.AsSpan(offset,n).CopyTo(block);
            offset += n;
            return Task.FromResult(new WebSocketReceiveResult(n,WebSocketMessageType.Binary,false));
        }
    }
}
