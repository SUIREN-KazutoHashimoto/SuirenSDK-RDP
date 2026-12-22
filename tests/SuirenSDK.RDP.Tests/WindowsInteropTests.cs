using System.Net;
using System.Net.Sockets;
using SuirenSDK.RDP;

internal static partial class SessionTests
{
    private static byte[] Notice(uint code)
    {
        var data = Data(47, BitConverter.GetBytes(code));
        data[4] = data[5] = 0;
        return data;
    }

    private sealed class ReadFaultStream(byte[] bytes, Exception? error) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            Position == Length && error is not null ? ValueTask.FromException<int>(error) :
                base.ReadAsync(buffer[..Math.Min(5, buffer.Length)], token);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default) =>
            ValueTask.CompletedTask;
    }

    internal static async Task WindowsInteropAsync()
    {
        await WindowsNotificationsAsync();
        await ErrorInfoAsync();
        await ResizeAndReadAsync(false, 24, [], null, null);
        await ResizeAndReadAsync(true, 24, [], null, null);
        await ResizeAndReadAsync(true, 2, Indication(Notice(3)), null, "Server");
        await ResizeAndReadAsync(true, 2, [], null, "FramePrefixEof");
        foreach (var (code, suffix) in new[]
        {
            (SocketError.ConnectionReset, "Reset"), (SocketError.ConnectionAborted, "Aborted"),
            (SocketError.NetworkReset, "NetworkReset"), (SocketError.TimedOut, "Timeout"),
            (SocketError.NetworkUnreachable, "Unreachable"), (SocketError.HostDown, "Down")
        })
        {
            var error = new IOException("private-text", new SocketException((int)code));
            await ResizeAndReadAsync(true, 2, [], error, "FramePrefix" + suffix);
        }
        await ResizeAndReadAsync(false, 2, [3,0,0], new IOException("private-text"), "TpktHeaderIo");
        await ResizeAndReadAsync(false, 2, Indication(Notice(3))[..^1], null, "TpktPayloadEof");
        await ResizeAndReadAsync(true, 2, [0,0x80], null, "FastPathLengthEof");
        await ResizeAndReadAsync(true, 2, Tile(1912,936,false)[..^2],
            new SocketException((int)SocketError.ConnectionReset), "FastPathPayloadReset");
    }

    // Simulated TCP fallback. The option does not establish a real side transport.
    private static async Task ResizeAndReadAsync(bool udp, int changes, byte[] tail, Exception? fault, string? check)
    {
        var options = new RdpClientOptions
        {
            Width = 1920, Height = 1080, BitsPerPixel = 32, KeyboardLayout = 0x411,
            EnableDisplayControl = true, EnableReliableUdp = udp, EnableClipboardFiles = true
        };
        var observer = new ConnectionDiagnostics(null, options);
        if (udp) observer.Report(RdpStage.ReliableUdpUnavailable);
        var wire = new List<byte>();
        wire.AddRange(Indication(License));
        wire.AddRange(Active(1920, 1080));
        wire.AddRange(Tile(1920, 1080, false));
        wire.AddRange(Indication(Data(38, [2,0,0,0,..new byte[576]])));
        wire.AddRange(ChannelTests.Indication(1008, DvcCapabilities(3, 3)));
        wire.AddRange(ChannelTests.Indication(1008, [0x10,7,.."Microsoft::Windows::RDS::DisplayControl\0"u8]));
        wire.AddRange(ChannelTests.Indication(1008, [0x3c,7,..RdpWire.Build(w =>
        {
            foreach (int field in new[] {5,20,16,8192,8192}) w.Write(field);
        })]));
        static (int, int) Size(int i) => i % 2 == 0 ? (1172,664) : (1912,936);
        for (int i = 0; i < changes; i++)
        {
            var (w,h) = Size(i);
            wire.AddRange(Indication(Control(6, new byte[6])));
            wire.AddRange(Active(w,h));
            wire.AddRange(Tile(w,h,i % 2 != 0));
        }
        wire.AddRange(tail);
        var stream = new ReadFaultStream(wire.ToArray(), fault);
        var mcs = new McsConnection(stream, User, Io)
            { Channels = new Dictionary<string,int> { ["drdynvc"]=1008, ["cliprdr"]=1009 } };
        var (share, reader) = await SessionActivation.OpenAsync(mcs, options, IPAddress.Loopback, default, observer);
        await using var session = new RdpSession(share, reader, observer, options);
        if (await session.ReadEventAsync() is not RdpBitmap || await session.ReadEventAsync() is not RdpLogonNotification ||
            await session.ReadEventAsync() is not RdpDisplayControlReady)
            throw new Exception("Missing first screen or display channel.");
        for (int i = 0; i < changes; i++)
        {
            var (w,h) = Size(i);
            await session.RequestDesktopResizeAsync(w,h);
            if (await session.ReadEventAsync() is not RdpSessionDeactivated ||
                await session.ReadEventAsync() is not RdpSessionReactivated ||
                await session.ReadEventAsync() is not RdpBitmap b || (b.X,b.Y) != (w-4,h-1) ||
                (session.Info.Width,session.Info.Height) != (w,h) || session.Info.Monitors.Count != 1)
                throw new Exception("Lost a reactivation or bitmap.");
            await session.SendPointerAsync(w-1,h-1,RdpPointerAction.Move);
        }
        if (check is null)
        {
            McsTests.Check(session.IsActive && session.FailureReport is null,
                $"Classic repeated resize and pointer input x{changes} UDP option={udp}");
            return;
        }
        try { await session.ReadEventAsync(); throw new Exception("Missing simulated close."); }
        catch (RdpException e)
        {
            var report = e.FailureReport;
            bool server = check == "Server";
            var termination = await session.Completion;
            McsTests.Check(report is { ReactivationCount:2, FirstBitmapDecoded:true, Width:1912, Height:936,
                LastStage:RdpStage.FirstBitmapPdu, Operation:RdpFailureOperation.Receive, History.Count:0 } &&
                report == session.FailureReport && (!udp || report.ReliableUdpEstablished == false) &&
                !report.ToJson().Contains("private-text") && !e.Message.Contains("private-text") &&
                (server ? report.ServerErrorInfo == 3 && termination.Reason == RdpDisconnectReason.IdleTimeout &&
                    e.ServerErrorInfo == 3 && report.Check is null :
                    report.Check == check && e.Message.Contains("Check=" + check + ".") && report.Receive == "Frame" &&
                    report.ServerErrorInfo is null && termination.Reason == RdpDisconnectReason.TransportLost &&
                    e.Error == (fault is null ? RdpError.Disconnected : RdpError.Connection)),
                $"Classic two resizes, trace off, first cause {check}");
        }
    }

    private static async Task WindowsNotificationsAsync()
    {
        static byte[] Dvc(byte[] b) => ChannelTests.Indication(1008,b);
        byte[] init = Dvc(DvcCapabilities(3,2));
        byte[] rejected = Dvc([0x10,7,.."Unavailable\0"u8]);
        var layout = Data(55,RdpWire.Build(w =>
        {
            foreach (int n in new[] {2,0,0,959,539,1,960,540,1919,1079,0}) w.Write(n);
        }));
        layout[4] = layout[5] = 0;
        var options = new RdpClientOptions { EnableDisplayControl=true, BitsPerPixel=32 };
        var stream = new ScriptedStream([..init, ..rejected, ..Dvc([0x40,7]), ..Dvc([0x45,7,0]),
            ..Dvc([0x4e,7,0,0,0]), ..Dvc([0x10,7,.."Microsoft::Windows::RDS::DisplayControl\0"u8]),
            ..Dvc([0x40,8]), ..Dvc([0x4c,7]), ..Dvc([0x40,7]),
            ..Indication([..Data(45,[1,0,1,0,0,0,0,0,0,0]), ..Data(34,[10,0,0,0,184,1,0,0]), ..layout]),
            ..Tile(1920,1080,false)]);
        RdpSession Session(ScriptedStream input)
        {
            var mcs = new McsConnection(input,User,Io) { Channels = new Dictionary<string,int> { ["drdynvc"]=1008 } };
            return new RdpSession(new(mcs, ShareId, Server, new(1920,1080,32)), new(mcs), options:options);
        }
        await using var session = Session(stream);
        McsTests.Check(await session.ReadEventAsync() is RdpDisplayControlClosed && stream.Sent.Count == 4 &&
            stream.Sent[^1].AsSpan()[^2..].SequenceEqual(new byte[]{0x40,7}),
            "Ignore inactive DVC CLOSE, preserve live channel and allow ID reuse");
        McsTests.Check(await session.ReadEventAsync() is RdpMonitorLayoutChanged { Monitors.Count:2 } &&
            await session.ReadEventAsync() is RdpBitmap && session.IsActive && stream.Sent.Count == 4,
            "IME and sound notices and point-adjacent monitors preserve the next bitmap");
        McsTests.Check(MonitorLayout.Validate([new(0,0,960,540,true),new(960,540,960,540)],true) == (1920,1080),
            "Display Control accepts a single point of contact");
        foreach (var data in new[] { Dvc([0x40,9,0]), Dvc([0x43,9]), Dvc([0x42,9]), Dvc([0x30,9,1]),
            Indication(Data(45,new byte[9])), Indication(Data(34,new byte[9])) })
        {
            await using var invalid = Session(new ScriptedStream([..init,..data,..Tile(1920,1080,false)]));
            try { await invalid.ReadEventAsync(); throw new Exception("Invalid notification accepted."); }
            catch (RdpException e) when (e.Error is RdpError.InvalidMessage or RdpError.Unsupported) { }
        }
        McsTests.Check(true, "Keep rejecting malformed notices and data to unknown channels");
        using var tunnel = new ReliableTunnel(_ => throw new Exception("Unexpected transport"));
        tunnel.Arrived([0x10,7,.."Unavailable\0"u8], false);
        await tunnel.TrySendAsync([0x10,7,1,0,0,0xc0],default);
        tunnel.Arrived([0x4c,7],false);
        tunnel.Arrived([0x40,8],true);
        tunnel.Arrived([0x10,7,.."New\0"u8],true);
        foreach (byte[] invalid in new byte[][] { [0x40,7], [0x40,8,0], [0x30,8,1] })
        {
            try { tunnel.Arrived(invalid,false); throw new Exception("Invalid tunnel message accepted."); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true, "Inactive DVC CLOSE tolerates no route but live IDs stay bound to their transport");
    }

    private static async Task ErrorInfoAsync()
    {
        var options = new RdpClientOptions { EnableDisplayControl = true, BitsPerPixel = 32, EnableReliableUdp = true };
        var initial = McsConnection.ConnectInitial(options);
        int core = initial.AsSpan().IndexOf(Convert.FromHexString("01C0D800"));
        McsTests.Check(core >= 0 && BitConverter.ToUInt16(initial,core+144) == 0x43,
            "ERRINFO, monitor layout and 32 bpp coexist without opting into Status Info");
        foreach (byte[] wire in new byte[][] { Indication(Notice(9)),
            [..Indication(License),..Indication(Notice(9))],
            [..Indication(License),..Indication([..Notice(0),..Notice(9)])] })
        {
            using var stream = new ScriptedStream(wire);
            try
            {
                await SessionActivation.OpenAsync(new(stream, User, Io),options,IPAddress.Loopback,default);
                throw new Exception("Lost early server status.");
            }
            catch (RdpException e) when (e.ServerErrorInfo == 9 && e.Error == RdpError.Disconnected) { }
        }
        McsTests.Check(true, "Server code survives before license or first Demand Active");
        var close = new ScriptedStream([..Indication(Notice(0)), ..Indication(License), ..Active(1920,1080),
            ..Indication([..Control(6,new byte[6]),..Notice(0),..Notice(5)])]);
        var mcs = new McsConnection(close, User, Io);
        var (active,reader) = await SessionActivation.OpenAsync(mcs,options,IPAddress.Loopback,default);
        await using var session = new RdpSession(active,reader,options:options);
        if (await session.ReadEventAsync() is not RdpSessionDeactivated) throw new Exception("Expected deactivation");
        try { await session.ReadEventAsync(); throw new Exception("Missed server termination"); }
        catch (RdpException e)
        {
            McsTests.Check(e.FailureReport is { Operation:RdpFailureOperation.Reactivate, ServerErrorInfo:5,
                DisconnectReason:RdpDisconnectReason.SessionReplaced }, "Preserve server reason between activations");
        }
    }
}
