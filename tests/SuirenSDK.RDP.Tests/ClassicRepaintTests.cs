using System.Net;
using SuirenSDK.RDP;

internal static partial class SessionTests
{
    // No wire capture, remote desktop or credentials. This fixture also runs against v4.0.1.
    internal static async Task<int> ClassicRepaintAsync()
    {
        int failures = 0;
        // Hold Display Control negotiation constant. The first run has no resize request.
        foreach (int firstWidth in new[] { 1920, 1172, 1912 })
        foreach (string update in new[] { "raw32", "raw24", "rle24", "noHeaderRaw32", "palette" })
        foreach (bool fast in new[] { false, true })
        {
            if (!await PaintAcrossSizes(update, fast, firstWidth)) failures++;
        }
        return failures;
    }

    internal static async Task ClassicRepaintChecksAsync()
    {
        foreach (bool fast in new[] { false, true })
        {
            var palette = new byte[8 + 3 * 256];
            palette[0] = 2;
            palette[5] = 1;
            await RequireRejection(palette[..^1], fast, RdpError.InvalidMessage);
            palette[5] = 0;
            await RequireRejection(palette, fast, RdpError.InvalidMessage);
            var strip = Strip(320, 240, "raw24");
            strip[16] = 2; // No new encodings are advertised.
            await RequireRejection(strip, fast, RdpError.Unsupported);
            strip[16] = 0;
            strip[14] = 8;
            await RequireRejection(strip, fast, RdpError.Unsupported);
            await RequireRejection(Strip(320, 240, "raw24"), fast, RdpError.Unsupported, 16);
            McsTests.Check(true, $"Classic palette length, count, flags and unsupported depths remain checked fast={fast}");
        }
    }

    private static async Task RequireRejection(byte[] body, bool fast, RdpError expected, int depth = 32)
    {
        var wire = new McsConnection(new ScriptedStream(RepaintPdu(body, fast)), User, Io);
        await using var session = new RdpSession(new(wire, ShareId, Server, new(320, 240, depth)), new(wire));
        try { await session.ReadEventAsync(); throw new Exception("Unexpected graphics event"); }
        catch (RdpException ex) when (ex.Error == expected && session.IsClosed) { }
    }

    private static async Task<bool> PaintAcrossSizes(string update, bool fast, int firstWidth)
    {
        bool resize = firstWidth != 1920;
        (int, int)[] sizes = firstWidth switch
        {
            1172 => [(1172, 664), (1912, 936), (1920, 1080)],
            1912 => [(1912, 936), (1172, 664), (1920, 1080)],
            _ => [(1920, 1080)]
        };
        var options = new RdpClientOptions
        {
            Width = 1920, Height = 1080, BitsPerPixel = 32, KeyboardLayout = 0x411,
            EnableDisplayControl = true, EnableReliableUdp = true, EnableClipboardText = true
        };
        var streamBytes = new List<byte>();
        streamBytes.AddRange(Indication(License));
        streamBytes.AddRange(Active(1920, 1080));
        streamBytes.AddRange(Tile(1920, 1080, false));
        streamBytes.AddRange(Indication(Data(38, [2, 0, 0, 0, .. new byte[576]])));
        // CLIPRDR ready and empty initial offer, as in the observed order. No clipboard contents.
        streamBytes.AddRange(ChannelTests.Indication(1009, [1, 0, 0, 0, 0, 0, 0, 0]));
        streamBytes.AddRange(ChannelTests.Indication(1009, [3, 0, 1, 0, 0, 0, 0, 0]));
        streamBytes.AddRange(ChannelTests.Indication(1008, [0x50, 0, 3, 0, .. new byte[8]]));
        streamBytes.AddRange(ChannelTests.Indication(1008, [0x10, 1, .. "Microsoft::Windows::RDS::DisplayControl\0"u8]));
        streamBytes.AddRange(ChannelTests.Indication(1008, [0x30, 1, .. RdpWire.Build(w =>
        {
            foreach (int field in new[] { 5, 20, 16, 8192, 8192 }) w.Write(field);
        })]));
        foreach (var (w, h) in sizes)
        {
            if (resize)
            {
                streamBytes.AddRange(Indication(Control(6, new byte[6])));
                streamBytes.AddRange(Active(w, h));
            }
            streamBytes.AddRange(Tile(w, h, true));
            streamBytes.AddRange(ChannelTests.Indication(1009, [2, 0, 0, 0, 0, 0, 0, 0]));
            if (update == "palette")
                streamBytes.AddRange(RepaintPdu([2, 0, 0, 0, 0, 1, 0, 0, .. new byte[768]], fast));
            streamBytes.AddRange(RepaintPdu(Strip(w, h, update), fast));
            streamBytes.AddRange(Tile(4, 1, false));
        }

        var stream = new ScriptedStream(streamBytes.ToArray());
        var wire = new McsConnection(stream, User, Io)
            { Channels = new Dictionary<string, int> { ["drdynvc"] = 1008, ["cliprdr"] = 1009 } };
        var (share, reader) = await SessionActivation.OpenAsync(wire, options, IPAddress.Loopback, default);
        await using var session = new RdpSession(share, reader, options: options);
        using var desktop = new RdpDesktopBuffer(session.Info);
        if (!desktop.Apply(await session.ReadEventAsync()) ||
            await session.ReadEventAsync() is not RdpLogonNotification ||
            await session.ReadEventAsync() is not RdpClipboardReady ||
            await session.ReadEventAsync() is not RdpDisplayControlReady { MaximumMonitors: 16, MaximumPixels: 1073741824 }) throw new Exception("Initial state");
        foreach (var (w, h) in sizes)
        {
            if (resize)
            {
                await session.RequestDesktopResizeAsync(w, h);
                if (await session.ReadEventAsync() is not RdpSessionDeactivated off || !desktop.Apply(off) ||
                    desktop.HasImage || session.IsActive ||
                    await session.ReadEventAsync() is not RdpSessionReactivated on || !desktop.Apply(on) ||
                    desktop.Width != w || desktop.Height != h || desktop.HasImage || !session.IsActive ||
                    session.Info.BitsPerPixel != 32 || session.Info.Monitors.Count != 1)
                    throw new Exception("Resize transition");
            }
            if (!desktop.Apply(await session.ReadEventAsync()) || !desktop.HasImage ||
                !desktop.Bgra32.Span[^4..].SequenceEqual(new byte[] { 33, 22, 11, 255 }))
                throw new Exception("First repaint");
            if (await session.ReadEventAsync() is not RdpClipboardFormatsChanged { HasUnicodeText: false })
                throw new Exception("Clipboard negotiation did not survive repaint.");
            RdpEvent repaint;
            try { repaint = await session.ReadEventAsync(); }
            catch (RdpException error) when (error.Error == RdpError.Unsupported && session.IsClosed &&
                session.Completion.IsCompletedSuccessfully && session.Completion.Result.Reason == RdpDisconnectReason.ProtocolError)
            {
                // Only fixed strings, from this synthetic fixture. Never print an exception message.
                string cause = error.Message switch
                {
                    var x when x.EndsWith("Unsupported bitmap depth.") => "BitmapDepth",
                    var x when x.EndsWith("Unsupported bitmap flags.") => "BitmapFlags",
                    var x when x.EndsWith("Unsupported graphics update.") => "GraphicsUpdate",
                    _ => throw new Exception("Unexpected unsupported update")
                };
                Console.WriteLine($"FAIL Classic after first bitmap width={w} {update} fast={fast} Unsupported/ProtocolError {cause}");
                return false;
            }
            if (!desktop.Apply(repaint) ||
                !desktop.Bgra32.Span[^4..].SequenceEqual(new byte[] { 9, 8, 7, 255 }) ||
                !desktop.Bgra32.Span.Slice((h-2)*desktop.Stride + (w-3)*4, 4).SequenceEqual(new byte[] { 1, 2, 3, 255 }) ||
                !desktop.Apply(await session.ReadEventAsync()) || !session.IsActive || session.Completion.IsCompleted)
                throw new Exception("Follow-up repaint");
            int sent = stream.Sent.Count;
            await session.SendPointerAsync(w - 1, h - 1, RdpPointerAction.Move);
            await session.SendKeyAsync(0x1e, true);
            await session.SendKeyAsync(0x1e, false);
            if (stream.Sent.Count != sent + 3) throw new Exception("Input after resize");
        }
        McsTests.Check(session.IsActive && !session.Completion.IsCompleted,
            $"Classic repaint startWidth={firstWidth} {update} fast={fast}, pixels and input");
        return true;
    }

    private static byte[] RepaintPdu(byte[] body, bool fast)
    {
        if (!fast) return Indication(Data(2, body));
        int n = body.Length + 6;
        return [0, (byte)(0x80 | n >> 8), (byte)n, body[0], (byte)body.Length, (byte)(body.Length >> 8), .. body];
    }

    private static byte[] Strip(int width, int height, string format)
    {
        // Three visible columns at the right edge. The fourth column gets clipped.
        // Distinct bottom-up rows check that clipping does not change the source stride.
        byte[] data = format switch
        {
            "rle24" => [0x64, 9, 8, 7, 0x64, 1, 2, 3],
            "raw24" => [9,8,7, 9,8,7, 9,8,7, 0,0,0, 1,2,3, 1,2,3, 1,2,3, 0,0,0],
            _ => [9,8,7,0, 9,8,7,0, 9,8,7,0, 0,0,0,0, 1,2,3,0, 1,2,3,0, 1,2,3,0, 0,0,0,0]
        };
        int depth = format is "raw24" or "rle24" ? 24 : 32;
        int flags = format switch { "noHeaderRaw32" => 0x400, "rle24" => 0x401, _ => 0 };
        return RdpWire.Build(w =>
        {
            foreach (int n in new[] { 1, 1, width-3, height-2, width-1, height-1, 4, 2, depth, flags, data.Length })
                w.U16(n);
            w.Write(data);
        });
    }
}
