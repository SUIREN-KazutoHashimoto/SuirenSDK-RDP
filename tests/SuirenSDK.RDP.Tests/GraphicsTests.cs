using SuirenSDK.RDP;

internal static class GraphicsTests
{
    internal static readonly byte[] Red = [9, 10, 127, 1, 0, 2, 0, 4, 0, 2, 0, 255, 0, 0];

    internal static async Task RunAsync(bool benchmark)
    {
        var info = new RdpSessionInfo(800, 600, 24) { DrawingOrdersEnabled = true, MaxFastPathUpdateBytes = FastPathFragments.Limit };
        byte[] next = [0x15, 3, 15, 2, 0, 3, 0, 3, 0, 4, 0, 1, 1];
        byte[] body = [2, 0, .. Red, .. next];
        var stream = new ScriptedStream([0, 9, 32, 4, 0, .. body[..4], 0, 9, 48, 4, 0, .. body[4..8],
            0, (byte)(body.Length - 3), 16, (byte)(body.Length - 8), 0, .. body[8..]]);
        var mcs = new McsConnection(stream, 1010, 1007);
        await using var session = new RdpSession(new(mcs, 1, 1002, info), new(mcs));
        var first = (RdpBitmap)await session.ReadEventAsync();
        var last = (RdpBitmap)await session.ReadEventAsync();
        McsTests.Check(first is { X: 1, Y: 2, Width: 4, Height: 2 } &&
            first.Bgra32.Span[..4].SequenceEqual(new byte[] { 0, 0, 255, 255 }) &&
            last is { X: 2, Y: 3, Width: 2, Height: 2 } && last.Bgra32.Span[2] == 255,
            "Fast-path order fragments, saved color, delta coordinates and clipping");
        McsTests.Check(session.GraphicsStatistics is { Rectangles: 2, Pixels: 12, EncodedBodyBytes: > 0 },
            "Graphics counters include both decoded rectangles once");
        var fragments = new FastPathFragments();
        Reject(() => fragments.Accept(1, 1, new byte[1]));
        fragments.Accept(1, 2, new byte[1]);
        Reject(() => fragments.Accept(1, 2, new byte[1]));
        Reject(() => fragments.Accept(0, 1, new byte[1]));
        Reject(() => fragments.Accept(1, 1, new byte[FastPathFragments.Limit]));
        McsTests.Check(true, "Reject out-of-order, overlapping, mixed and oversized fragments");

        byte[] cache = [3, 14, 0, 0, 0, 0, 0, 0, 4, 1, 24, 12, 0, 1, 0, 1, 2, 3, .. new byte[9]];
        byte[] copy = [9, 13, 255, 1, 0, 0, 5, 0, 6, 0, 4, 0, 1, 0, 0xcc, 0, 0, 0, 0, 1, 0];
        var orders = new DrawingOrders(info);
        byte[] cachedCopy = [.. cache, .. copy];
        var source = orders.Decode(new PacketReader(cachedCopy), 2).Single();
        var xor = orders.Decode(new PacketReader(new byte[] { 65, 32, 0x66 }), 1).Single();
        McsTests.Check(source.Bgra32.Span[..4].SequenceEqual(new byte[] { 1, 2, 3, 255 }) &&
            xor.Bgra32.Span[..4].SequenceEqual(new byte[] { 0, 0, 0, 255 }), "MemBlt source copy and XOR with cached bitmap");
        Reject(() => new DrawingOrders(info).Decode(new PacketReader(copy), 1));
        cache[13] = 255;
        Reject(() => orders.Decode(new PacketReader(cache), 1));
        McsTests.Check(true, "Reject stale cache entries and indexes outside the advertised cache");
        byte[] compressed = [3, 6, 0, 0, 4, 2, 0, 0, 4, 1, 24, 4, 0, 1, 0, 0x64, 7, 8, 9];
        byte[] batch = [.. compressed, .. copy];
        var cached = orders.Decode(new PacketReader(batch), 2).Single();
        McsTests.Check(cached.Bgra32.Span[..4].SequenceEqual(new byte[] { 7, 8, 9, 255 }), "Compressed cache replacement");

        byte[] update = Convert.FromHexString("0100010000000000010000000200010018000104040062010203");
        byte[] fragmented = [0, 7, 33, 2, 0, .. update[..2], 0, (byte)(update.Length + 3), 17,
            (byte)(update.Length - 2), 0, .. update[2..]];
        var channel = new McsConnection(new ScriptedStream(fragmented), 1010, 1007);
        await using var split = new RdpSession(new(channel, 1, 1002, info), new(channel));
        McsTests.Check((await split.ReadEventAsync()) is RdpBitmap { Width: 2, Height: 1 } &&
            split.GraphicsStatistics is { Rectangles: 1, Pixels: 2 }, "Fast-path bitmap split across two PDUs");
        byte[] full = FullHd();
        var desktop = new RdpSessionInfo(1920, 1080, 16);
        _ = BitmapUpdate.Decode(new PacketReader(full), desktop);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var image = BitmapUpdate.Decode(new PacketReader(full), desktop).Single();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        McsTests.Check(bytes < 1920 * 1080 * 4 + 65536 && image.Bgra32.Span[^2] == 255 && image.Bgra32.Span[2] == 255,
            "Full HD RLE uses a single scanline in addition to the output");
        if (benchmark)
        {
            using var target = new RdpDesktopBuffer(desktop);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 60; i++)
                target.Apply(BitmapUpdate.Decode(new PacketReader(full), desktop)[0]);
            Console.WriteLine($"Synthetic solid 1080p RLE decode + copy, {60 / timer.Elapsed.TotalSeconds:F1} frames/s, {bytes} allocated bytes/decode.");
        }
    }

    private static byte[] FullHd()
    {
        var runs = RdpWire.Build(w =>
        {
            for (int i = 0; i < 1920 * 1080; i += 64800) { w.Write((byte)0xf3); w.U16(64800); w.U16(0xf800); }
        });
        return RdpWire.Build(w =>
        {
            w.U16(1); w.U16(0); w.U16(0); w.U16(1919); w.U16(1079); w.U16(1920); w.U16(1080);
            w.U16(16); w.U16(0x401); w.U16(runs.Length); w.Write(runs);
        });
    }

    private static void Reject(Action test)
    {
        try { test(); throw new Exception("Invalid graphics accepted."); }
        catch (InvalidDataException) { }
    }
}
