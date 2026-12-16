using System.Net;
using SuirenSDK.RDP;

internal static class SessionTests
{
    private const int User = 1010, Server = 1002, Io = 1007;
    private const uint ShareId = 0x000103ea;
    private static readonly byte[] License = Convert.FromHexString("80000000FF031000070000000200000004000000");

    internal static async Task RunAsync()
    {
        var options = new RdpClientOptions { Width = 1024, Height = 768 };
        // Server negotiates a different fixed desktop size; no client setting is echoed as fact.
        byte[] general = Convert.FromHexString("010018000100030000020000000000000000000000000000");
        byte[] bitmap = Convert.FromHexString("02001C00100001000100010020035802000000000100000001000000");
        byte[] input = [13, 0, 88, 0, 1, 0, .. new byte[82]];
        byte[] capabilities = [3, 0, 0, 0, .. general, .. bitmap, .. input];
        byte[] demand = Control(1, RdpWire.Build(w =>
        {
            w.Write(ShareId); w.U16(0); w.U16(capabilities.Length); w.Write(capabilities); w.Write(0u);
        }));
        byte[] sync = Data(31, [1, 0, 0, 0]);
        byte[] cooperate = Data(20, [4, 0, 0, 0, 0, 0, 0, 0]);
        byte[] grant = Data(20, [2, 0, 0xf2, 3, 0xea, 3, 0, 0]);
        byte[] font = Data(40, [0, 0, 0, 0, 3, 0, 4, 0]);
        byte[] plainLogon = Data(38, [2, 0, 0, 0, .. new byte[576]]);
        byte[] rectangle = Convert.FromHexString("03000400040005000200020010000000080000F8E0071F00FFFF");
        byte[] graphics = Data(2, [1, 0, 1, 0, .. rectangle]);
        byte[] sequence = [.. Indication(License), .. Indication(demand), .. Indication([.. sync, .. cooperate, .. grant, .. font, .. plainLogon, .. graphics])];
        var stream = new ScriptedStream(sequence);
        var mcs = new McsConnection(stream, User, Io);
        using var diagnostics = new StringWriter();
        var stages = new StageOutput(TextWriter.Null, diagnostics);
        var (share, reader) = await SessionActivation.OpenAsync(mcs, options, IPAddress.Loopback, default, stages);
        await using var session = new RdpSession(share, reader);
        McsTests.Check(session.Info is { Width: 800, Height: 600, BitsPerPixel: 16 } && stream.Sent.Count == 6,
            "Read negotiated desktop and wait for four server activation confirmations");
        VerifyConfirm(stream.Sent[1]);
        try { await session.RequestRefreshAsync(); throw new Exception("Sent unsupported Refresh Rect."); }
        catch (RdpException e) when (e.Error == RdpError.Unsupported)
        { McsTests.Check(stream.Sent.Count == 6, "No Refresh Rect without server support"); }

        byte[] refreshDemand = (byte[])demand.Clone();
        int flag = refreshDemand.AsSpan().IndexOf(general) + 22;
        refreshDemand[flag] = 1;
        var screen = new ScriptedStream([.. Indication(License), .. Indication(refreshDemand),
            .. Indication([.. sync, .. cooperate, .. grant, .. font, .. graphics, .. graphics])]);
        var desktop = new McsConnection(screen, User, Io);
        var (active, reads) = await SessionActivation.OpenAsync(desktop, options, IPAddress.Loopback, default);
        using var events = new StringWriter();
        await using (var viewer = new RdpSession(active, reads, new StageOutput(TextWriter.Null, events)))
        {
            try { await viewer.SynchronizeKeyboardAsync((RdpToggleKeys)16); throw new Exception("Invalid toggle flags."); }
            catch (ArgumentOutOfRangeException) { }
            await viewer.SynchronizeKeyboardAsync(RdpToggleKeys.NumLock | RdpToggleKeys.CapsLock);
            await viewer.RequestRefreshAsync();
            McsTests.Check(screen.Sent.Count == 8 && screen.Sent[6][28] == 28 &&
                screen.Sent[6].AsSpan(32).SequenceEqual(Convert.FromHexString("01000000000000000000000006000000")),
                "Slow-path synchronization contains toggle flags and no keypress");
            McsTests.Check(viewer.Info.SupportsRefreshRect && screen.Sent[7][28] == 33 &&
                screen.Sent[7].AsSpan(32).SequenceEqual(Convert.FromHexString("01000000000000001F035702")),
                "Refresh Rect uses the inclusive bounds of the negotiated 800 by 600 desktop");
            await viewer.ReadEventAsync();
            await viewer.ReadEventAsync();
            McsTests.Check(events.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split(' ')[^1]).SequenceEqual(["FirstSessionData", "FirstBitmapPdu"]),
                "First data and bitmap diagnostics fire once for multiple updates");
        }
        McsTests.Check(await session.ReadEventAsync() is RdpLogonNotification,
            "Only a received logon notification confirms Windows logon");
        var update = (RdpBitmap)await session.ReadEventAsync();
        McsTests.Check(update is { X: 3, Y: 4, Width: 2, Height: 2 } && update.Bgra32.Span.SequenceEqual(
            Convert.FromHexString("FF0000FFFFFFFFFF0000FFFF00FF00FF")), "Coalesced PDUs, bottom-up RGB565 to owned BGRA32");
        await session.SendKeyAsync(0x1c, true, extended: true);
        await session.SendKeyAsync(0x1c, false, extended: true);
        await session.SendPointerAsync(22, 33, RdpPointerAction.Move);
        await session.SendPointerAsync(22, 33, RdpPointerAction.LeftDown);
        await session.SendPointerAsync(22, 33, RdpPointerAction.LeftUp);
        string[] expected = ["040000011C000000", "040000C11C000000", "0180000816002100", "0180009016002100", "0180001016002100"];
        McsTests.Check(expected.Select((hex, i) => stream.Sent[6 + i].AsSpan()[^8..].SequenceEqual(Convert.FromHexString(hex))).All(x => x),
            "Ordered extended key transitions, pointer motion and button transitions");
        try { await session.SendPointerAsync(800, 0, RdpPointerAction.Move); throw new Exception("Invalid coordinate."); }
        catch (ArgumentOutOfRangeException) { }
        await session.DisconnectAsync(); await session.DisconnectAsync();
        McsTests.Check(stream.Sent.Count == 12 && stream.Sent[^1].SequenceEqual(McsTests.Frame([0x21, 0x80])),
            "Out-of-range input is local and disconnect is idempotent");

        var premature = new McsConnection(new ScriptedStream([.. Indication(License), .. Indication(demand), .. Indication(font)]), User, Io);
        try { await SessionActivation.OpenAsync(premature, options, IPAddress.Loopback, default); throw new Exception("Premature activation."); }
        catch (InvalidDataException) { McsTests.Check(true, "Font Map alone cannot activate a session"); }
        var licensing = new McsConnection(new ScriptedStream(Indication([0x80, 0, 0, 0, 1])), User, Io);
        try { await SessionActivation.OpenAsync(licensing, options, IPAddress.Loopback, default); throw new Exception("License bypass."); }
        catch (NotSupportedException) { McsTests.Check(true, "Unsupported licensing exchange stops activation"); }
        try { RdpSession.ReadLogon(new PacketReader(new byte[] { 2, 0, 0, 0 })); throw new Exception("Truncated logon."); }
        catch (InvalidDataException) { McsTests.Check(true, "Malformed logon notification cannot confirm logon"); }
        var probeStream = new ScriptedStream([.. Indication(graphics), .. Indication(plainLogon)]);
        var probeMcs = new McsConnection(probeStream, User, Io);
        await using var probeSession = new RdpSession(share with { Mcs = probeMcs }, new ShareReader(probeMcs));
        using var report = new StringWriter();
        int result = await SessionProbe.ObserveAsync(probeSession, TimeSpan.FromSeconds(5), report, TextWriter.Null, default, stages);
        McsTests.Check(result == 0 && report.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .SequenceEqual(new[] { "First bitmap received.", "Server logon notification received." }) && probeStream.Sent.Count == 0,
            "Default CLI probe observes both server events and sends no input");
        McsTests.Check(diagnostics.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split(' ')[^1]).SequenceEqual(["ClientInfoSent", "LicenseAccepted", "CapabilitiesReceived",
                "FirstBitmap", "LogonNotification"]), "Debug log distinguishes activation, bitmap and logon without event data");
        CompressionTests();
    }

    // Optional Windows-only test. No network, real desktop data, or credentials.
    internal static async Task ViewerSmokeAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        byte[] tile = Convert.FromHexString("00000000C700C700C800C800100001040500F3409C00F8");
        var stream = new DelayedScreen(Indication(Data(2, [1, 0, 1, 0, .. tile])));
        var mcs = new McsConnection(stream, User, Io);
        var info = new RdpSessionInfo(200, 200, 16) { SupportsRefreshRect = true };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var output = new PaintObserver(stop);
        var stages = new StageOutput(TextWriter.Null, output);
        await using var session = new RdpSession(new(mcs, ShareId, Server, info), new(mcs), stages);
        try
        {
            await Task.Factory.StartNew(() => new DesktopWindow(session, stages).Run(stop.Token),
                stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        var log = output.ToString();
        Console.Write(log);
        McsTests.Check(stream.Refreshes == 2 && log.Contains("FirstBitmapDelayed") &&
            log.Contains("RefreshRetried") && log.Contains("FirstBitmapPdu") && log.Contains("FirstPaint") &&
            !log.Contains("LogonNotification"), "Windows viewer repaints after one retry without implying logon");
    }

    private sealed class PaintObserver(CancellationTokenSource stop) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.EndsWith(" FirstPaint", StringComparison.Ordinal) == true) stop.Cancel();
        }
    }

    private sealed class DelayedScreen(byte[] frame) : MemoryStream(frame)
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Refreshes { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await released.Task.WaitAsync(token);
            if (Position == Length) await Task.Delay(Timeout.Infinite, token);
            return await base.ReadAsync(buffer, token);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (data.Length == 44 && data.Span[28] == 33 && ++Refreshes == 2) released.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static void VerifyConfirm(byte[] frame)
    {
        var r = new PacketReader(frame.AsMemory(7));
        r.Expect([0x64]); r.Big16(); r.Big16(); r.Byte();
        var p = new PacketReader(r.Take(r.PerLength()));
        r.End(); p.U16(); p.Expect([0x13, 0]); p.U16(); p.U32(); p.U16();
        int name = p.U16(), len = p.U16();
        p.Take(name);
        var caps = new PacketReader(p.Take(len));
        p.End();
        int count = caps.U16(); caps.U16();
        var types = new List<int>();
        for (int i = 0; i < count; i++) { types.Add(caps.U16()); caps.Take(caps.U16() - 4); }
        caps.End();
        McsTests.Check(types.SequenceEqual(new[] { 1, 2, 3, 4, 8, 13, 15, 16, 17, 20, 12 }), "Confirm Active capability lengths and count");
    }

    private static void CompressionTests()
    {
        ushort[] pixels = InterleavedRle.Decode(new PacketReader(Convert.FromHexString("0183FFFF000000F804")), 4, 2);
        McsTests.Check(pixels.SequenceEqual(new ushort[] { 0, 65535, 0, 0xf800, 0, 65535, 0, 0xf800 }), "RLE literal and previous scanline");
        pixels = InterleavedRle.Decode(new PacketReader(Convert.FromHexString("01030103")), 4, 2);
        McsTests.Check(pixels.SequenceEqual(new ushort[] { 0, 65535, 0, 0, 0, 0, 0, 0 }), "Consecutive background runs on first and subsequent rows");
        pixels = InterleavedRle.Decode(new PacketReader(Convert.FromHexString("D003E00705E200F81F00")), 8, 1);
        McsTests.Check(pixels.SequenceEqual(new ushort[] { 0x7e0, 0, 0x7e0, 0, 0xf800, 31, 0xf800, 31 }), "RLE set-foreground mask and dithered pairs");
        pixels = InterleavedRle.Decode(new PacketReader(Convert.FromHexString("F302001F00F9FD FE".Replace(" ", ""))), 12, 1);
        McsTests.Check(pixels[0] == 31 && pixels[2] == 65535 && pixels[4] == 0 && pixels[^2] == 65535, "Extended runs, special mask and colors");
        byte[] compressed = Convert.FromHexString("0100030004000600040004000100100001000B000000030004000800641F00");
        var bitmap = BitmapUpdate.Decode(new PacketReader(compressed), new(800, 600, 16))[0];
        McsTests.Check(bitmap.Width == 4 && bitmap.Bgra32.Span[..4].SequenceEqual(new byte[] {255,0,0,255}),
            "Compressed rectangle with compression header");
        foreach (string hex in new[] { "03", "05", "F50000", "6400", "F00000" })
        {
            try { InterleavedRle.Decode(new PacketReader(Convert.FromHexString(hex)), 4, 1); throw new Exception("Invalid bitmap."); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true, "RLE rejects incomplete, oversized and unsupported runs");
    }

    private static byte[] Indication(byte[] data) => McsTests.Frame(RdpWire.Build(w =>
    {
        w.Write((byte)0x68); w.Big16(1); w.Big16(Io); w.Write((byte)0x70); w.PerLength(data.Length); w.Write(data);
    }));
    private static byte[] Control(int kind, byte[] body) => RdpWire.Build(w =>
    {
        w.U16(body.Length + 6); w.U16(0x10 | kind); w.U16(Server); w.Write(body);
    });
    private static byte[] Data(byte kind, byte[] body) => Control(7, RdpWire.Build(w =>
    {
        w.Write(ShareId); w.U16(0); w.U16(body.Length + 18); w.Write(kind); w.Write((byte)0); w.U16(0); w.Write(body);
    }));
}
