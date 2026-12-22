using SuirenSDK.RDP;

internal static class DisplayTests
{
    internal static async Task RunAsync()
    {
        foreach (var (depth, expected) in new[] { (16, "100002000100"), (24, "180003000100"), (32, "18000B000300") })
        {
            var initial = McsConnection.ConnectInitial(new RdpClientOptions { BitsPerPixel = depth });
            int core = initial.AsSpan().IndexOf(Convert.FromHexString("01C0D800"));
            McsTests.Check(core >= 0 && initial.AsSpan(core + 140, 6).SequenceEqual(Convert.FromHexString(expected)),
                $"GCC request for {depth} bpp");
        }
        try { new RdpClientOptions { BitsPerPixel = 8 }.Validate(); throw new Exception("Invalid depth."); }
        catch (ArgumentOutOfRangeException) { McsTests.Check(true, "Reject unsupported depth"); }

        McsTests.Check(Pixels(24, 0, 1, 2, "0302010006050400").SequenceEqual(Convert.FromHexString("060504FF030201FF")),
            "BGR24 scanlines are padded and bottom-up");
        McsTests.Check(Pixels(32, 0, 1, 1, "03020100").SequenceEqual(Convert.FromHexString("030201FF")),
            "Uncompressed desktop BGRX is opaque");
        McsTests.Check(Pixels(24, 0x401, 2, 1, "62010203").SequenceEqual(Convert.FromHexString("010203FF010203FF")),
            "Interleaved 24-bit color run");
        McsTests.Check(Pixels(32, 0x401, 2, 1, "2001020304050600").SequenceEqual(Convert.FromHexString("050301FF060402FF")),
            "Planar raw RGB with omitted alpha and padding");
        McsTests.Check(Pixels(32, 0x401, 1, 1, "00800A0B0C").SequenceEqual(Convert.FromHexString("0C0B0A80")),
            "Planar raw alpha channel");
        McsTests.Check(Pixels(32, 0x401, 2, 2, "30200A14200203201E2820000020323C200104")
            .SequenceEqual(Convert.FromHexString("311E0BFF3E2812FF321E0AFF3C2814FF")),
            "Planar RLE signed delta reconstruction and orientation");
        McsTests.Check(Pixels(32, 0x401, 16, 1, "30010101").Where((_, i) => i % 4 != 3).All(b => b == 0),
            "Long planar zero run");
        foreach (string data in new[] { "3000", "302011", "3004", "200001", "30010101FF" })
        {
            try { Pixels(32, 0x401, 2, 1, data); throw new Exception("Malformed planar bitmap accepted."); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true, "Planar decoder rejects truncated and oversized runs");

        byte[] color = Convert.FromHexString("0000000000000100010002000400010203000000");
        var p = new PointerUpdates();
        var shape = p.ReadSlow(new PacketReader(new byte[] { 6, 0, 0, 0 }.Concat(color).ToArray()));
        McsTests.Check(shape is RdpPointerShape { Width: 1, HotY: 0 } && ReferenceEquals(shape,
            p.Read(10, new PacketReader(new byte[2]))), "Slow-path color pointer and cache");
        try { new PointerUpdates().Read(10, new PacketReader(new byte[2])); throw new Exception("Unknown pointer."); }
        catch (InvalidDataException) { McsTests.Check(true, "Pointer cache isolated per session"); }
        var stream = new ScriptedStream([0, 39, 9, 20, 0, .. color, 10, 2, 0, 0, 0, 5, 0, 0, 6, 0, 0, 3, 0, 0]);
        var mcs = new McsConnection(stream, 1010, 1007);
        var info = new RdpSessionInfo(800, 600, 32) { ReceivePointerUpdates = true };
        await using var session = new RdpSession(new(mcs, 1, 1002, info), new(mcs));
        var first = (RdpPointerShape)await session.ReadEventAsync();
        McsTests.Check(first.Bgr24.Span[2] == 3 && ReferenceEquals(first, await session.ReadEventAsync()) &&
            await session.ReadEventAsync() is RdpSystemPointer { Hidden: true } &&
            await session.ReadEventAsync() is RdpSystemPointer { Hidden: false }, "Fast-path cursor events in wire order");

        var feed = new ScriptedStream([0, 8, 5, 0, 0, 6, 0, 0]);
        var transport = new McsConnection(feed, 1010, 1007);
        await using var streamSession = new RdpSession(new(transport, 1, 1002, info), new(transport));
        int count = 0;
        await foreach (var item in streamSession.ReadEventsAsync())
        {
            if (item is not RdpSystemPointer pointer || pointer.Hidden != (count == 0))
                throw new Exception("Event order");
            if (++count == 2) break;
        }
        McsTests.Check(!streamSession.IsClosed && count == 2, "Breaking event iteration leaves the session open");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try
        {
            await foreach (var _ in streamSession.ReadEventsAsync().WithCancellation(cancel.Token)) { }
            throw new Exception("Ignored event cancellation.");
        }
        catch (OperationCanceledException) { McsTests.Check(!streamSession.IsClosed, "Pre-cancelled iterator performs no read"); }

        using var buffer = new RdpDesktopBuffer(info);
        var view = buffer.Bgra32;
        var patch = new RdpBitmap(799, 598, 1, 2, new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 });
        McsTests.Check(!buffer.Apply(new RdpLogonNotification()) && !buffer.HasImage && buffer.Apply(patch) &&
            buffer.HasImage && view.Span[^4] == 4 && view.Span[^(buffer.Stride + 4)] == 1 && view.Span[^5] == 0,
            "Desktop buffer composes rectangles at the bottom-right edge");
        foreach (var bad in new[] { patch with { Width = int.MaxValue }, patch with { Y = -1 },
            patch with { X = 800 }, patch with { Bgra32 = ReadOnlyMemory<byte>.Empty } })
        {
            try { buffer.Apply(bad); throw new Exception("Malformed patch."); }
            catch (ArgumentException) { }
        }
        McsTests.Check(view.Span[^4] == 4 && buffer.Apply(new RdpSessionDeactivated()) && !buffer.HasImage &&
            !view.Span.ContainsAnyExcept((byte)0), "Invalid rectangles are atomic and deactivation clears earlier views");
        try { buffer.Apply(patch); throw new Exception("Paint on inactive desktop."); }
        catch (InvalidOperationException) { }
        buffer.Apply(new RdpSessionReactivated(new(1024, 768, 32)));
        var resized = buffer.Bgra32;
        buffer.Apply(patch);
        buffer.Dispose();
        McsTests.Check(resized.Length == 1024 * 768 * 4 && !resized.Span.ContainsAnyExcept((byte)0),
            "New desktop dimensions and zeroed view after disposal");
    }

    private static byte[] Pixels(int depth, int flags, int width, int height, string data)
    {
        var rectangle = RdpWire.Build(w =>
        {
            w.U16(1); w.Write(0u); w.U16(width - 1); w.U16(height - 1);
            w.U16(width); w.U16(height); w.U16(depth); w.U16(flags);
            w.U16(data.Length / 2); w.Write(Convert.FromHexString(data));
        });
        return BitmapUpdate.Decode(new PacketReader(rectangle), new(800, 600, depth))[0].Bgra32.ToArray();
    }
}
