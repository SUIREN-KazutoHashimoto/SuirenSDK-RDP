using System.Net;
using SuirenSDK.RDP;

internal static partial class SessionTests
{
    private static byte[] DvcCapabilities(int version, int sp) =>
        [(byte)(0x50 | sp << 2), 0, (byte)version, 0, .. (version == 1 ? Array.Empty<byte>() : new byte[8])];

    private static async Task StartDvc(int version, int sp, bool udp)
    {
        var options = new RdpClientOptions
        {
            Width = 1920, Height = 1080, BitsPerPixel = 32, KeyboardLayout = 0x411,
            EnableDisplayControl = true, EnableReliableUdp = udp, EnableClipboardFiles = true
        };
        // First post-activation message, before any bitmap. No side transport is established.
        var wire = new ScriptedStream([
            .. Indication(License), .. Active(1920, 1080),
            .. ChannelTests.Indication(1008, DvcCapabilities(version, sp)),
            .. ChannelTests.Indication(1008,[0x11, 0x34, 0x12, .. "Microsoft::Windows::RDS::DisplayControl\0"u8]),
            .. ChannelTests.Indication(1008, [(byte)(0x31 | sp << 2), 0x34, 0x12, .. RdpWire.Build(w =>
                { foreach (int n in new[] { 5, 20, 16, 8192, 8192 }) w.Write(n); })]),
            .. Tile(1920,1080,false), .. Indication(Control(6,new byte[6])), .. Active(1172,664), .. Tile(1172,664,true),
            .. ChannelTests.Indication(1008, [(byte)(0x41 | sp << 2), 0x34, 0x12])
        ]);
        var mcs = new McsConnection(wire, User, Io) { Channels = new Dictionary<string,int> { ["drdynvc"]=1008, ["cliprdr"]=1009 } };
        var diagnostics = new ConnectionDiagnostics(null, options);
        var (share, reader) = await SessionActivation.OpenAsync(mcs, options, IPAddress.Loopback, default, diagnostics);
        await using var session = new RdpSession(share, reader, diagnostics, options);
        int before = wire.Sent.Count;
        if (await session.ReadEventAsync() is not RdpDisplayControlReady { MaximumMonitors:16 } ||
            !wire.Sent[before].AsSpan()[^4..].SequenceEqual(new byte[]{0x50,0,1,0}) ||
            await session.ReadEventAsync() is not RdpBitmap) throw new Exception("DVC negotiation or first bitmap missing");
        await session.RequestDesktopResizeAsync(1172,664);
        McsTests.Check(await session.ReadEventAsync() is RdpSessionDeactivated &&
            await session.ReadEventAsync() is RdpSessionReactivated &&
            await session.ReadEventAsync() is RdpBitmap && session.Info.Width == 1172 && session.Info.Height == 664 &&
            await session.ReadEventAsync() is RdpDisplayControlClosed && session.IsActive && session.FailureReport is null,
            $"Classic DVC v{version} Sp={sp} UDP option={udp} before first bitmap and resize to 1172x664");
    }

    private static async Task RejectDvc(byte[] invalid, string check, bool negotiated = false)
    {
        byte[] prefix = negotiated ? ChannelTests.Indication(1008, DvcCapabilities(3,2)) : [];
        var wire = new ScriptedStream([..prefix, ..ChannelTests.Indication(1008,invalid)]);
        var mcs = new McsConnection(wire,User,Io) { Channels = new Dictionary<string,int> { ["drdynvc"]=1008 } };
        await using var session = new RdpSession(new(mcs,ShareId,Server,new(1920,1080,32)),new(mcs),
            options: new RdpClientOptions { EnableDisplayControl=true, BitsPerPixel=32 });
        try { await session.ReadEventAsync(); throw new Exception("Unexpected DVC acceptance"); }
        catch (RdpException ex) when (ex.Error == RdpError.InvalidMessage)
        {
            var report = ex.FailureReport;
            McsTests.Check(report is { Receive:"VirtualChannel", Channel:"Dynamic", FirstBitmapDecoded:false } &&
                report.Check == check && report.MessageType == (invalid[0] >> 4) &&
                !report.ToJson().Contains("synthetic-only") && !ex.Message.Contains("synthetic-only") &&
                ex.Message.Contains("Check=" + check) && wire.Sent.Count == (negotiated ? 1 : 0),
                $"DVC initialization rejects {check} without revealing peer data");
        }
    }

    internal static async Task DvcInitializationAsync()
    {
        for (int version = 1; version <= 3; version++)
        for (int sp = 0; sp < 4; sp++)
        {
            await StartDvc(version, sp, false);
            await StartDvc(version, sp, true);
        }
        // Capability exchange stays on TCP even if the reliable tunnel exists.
        using var tunnel = new ReliableTunnel(_ => throw new Exception("Unexpected transport attempt"));
        tunnel.Arrived([0x10,0,.."synthetic-only\0"u8],true);
        for (int sp = 0; sp < 4; sp++)
        {
            var pdu = DvcCapabilities(3, sp);
            tunnel.Arrived(pdu,false);
            if (await tunnel.TrySendAsync([0x50,0,1,0], default)) throw new Exception("Wrong route");
            try { tunnel.Arrived(pdu,true); throw new Exception("Capability on a side channel"); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true, "DVC capabilities cannot alias dynamic channel zero on the side transport");
        for (int cb = 1; cb < 4; cb++)
            await RejectDvc([(byte)(0x5c | cb),0,1,0], "DvcCapsHeader");
        await RejectDvc([0x58,0,1], "DvcCapsLength");
        await RejectDvc([0x54,0,1,0,42], "DvcCapsLength");
        await RejectDvc([0x5c,0,3,0,..new byte[7]], "DvcCapsLength");
        await RejectDvc([0x54,0,0,0], "DvcCapsVersion");
        await RejectDvc([0x50,0,4,0,..new byte[8]], "DvcCapsVersion");
        await RejectDvc(DvcCapabilities(1,3), "DvcCapsDuplicate", true);
        await RejectDvc([0x10,1,.."synthetic-only\0"u8], "DvcCapsMissing");
    }
}
