using SuirenSDK.RDP;

internal static class ChannelTests
{
    internal static byte[] Indication(int channel, byte[] message, int flags = 3, int length = 0) =>
        McsTests.Frame(RdpWire.Build(w =>
        {
            w.Write((byte)0x68); w.Big16(1); w.Big16(channel); w.Write((byte)0x70); w.PerLength(message.Length + 8);
            w.Write(length == 0 ? message.Length : length); w.Write(flags); w.Write(message);
        }));

    internal static async Task RunAsync()
    {
        var options = new RdpClientOptions { EnableDisplayControl = true };
        var settings = McsConnection.ConnectInitial(options);
        McsTests.Check(settings.AsSpan().IndexOf("drdynvc\0"u8) > 0 &&
            McsConnection.ConnectInitial(new()).AsSpan().IndexOf("drdynvc\0"u8) == -1, "Display control is opt-in");
        var response = McsTests.Response;
        foreach (int i in new[] { 2, 38, 46, 60 }) response[i] += 4;
        response[^6] = 12;
        response[^2] = 1;
        byte[] Join(int id) => McsTests.Frame([0x3e, 0, 0, 9, 3, (byte)id, 3, (byte)id]);
        byte[] caps = Convert.FromHexString("3134120500000014000000010000000008000000040000");
        var stream = new ScriptedStream([
            .. McsTests.Frame([.. response, 0xf0, 3, 0, 0]), .. McsTests.Frame([0x2e, 0, 0, 9]),
            .. Join(0xf2), .. Join(0xef), .. Join(0xf0),
            .. Indication(1008, [0x50, 0, 3, 0, .. new byte[8]]),
            .. Indication(1008, [0x10, 1, .. "Unknown\0"u8]),
            .. Indication(1008, [0x11, 0x34, 0x12, .. "Microsoft::Windows::RDS::DisplayControl\0"u8]),
            .. Indication(1008, caps[..6], 1, caps.Length), .. Indication(1008, caps[6..], 2, caps.Length),
            .. Indication(1008, [0x41, 0x34, 0x12])
        ]);
        var mcs = await McsConnection.OpenAsync(stream, options, default);
        McsTests.Check(mcs.Channels["drdynvc"] == 1008 &&
            stream.Sent[5].SequenceEqual(McsTests.Frame([0x38, 0, 9, 3, 0xf0])), "GCC channel ID drives correlated MCS join");
        await using var target = new RdpSession(new(mcs, 2, 1002, new(800, 600, 16)), new(mcs), options: options);
        async Task Unavailable()
        {
            try { await target.RequestDesktopResizeAsync(1024, 768); throw new Exception("Missing capability."); }
            catch (RdpException e) when (e.Error == RdpError.Unsupported) { }
        }
        await Unavailable();
        McsTests.Check(await target.ReadEventAsync() is RdpDisplayControlReady { MaximumPixels: 2097152 } &&
            stream.Sent[6].AsSpan()[^4..].SequenceEqual(Convert.FromHexString("50000100")) &&
            stream.Sent[7].AsSpan()[^4..].SequenceEqual(Convert.FromHexString("010000C0")) &&
            stream.Sent[8].AsSpan()[^7..].SequenceEqual(Convert.FromHexString("11341200000000")),
            "Negotiate DVC v1, reject unknown endpoint, assemble display caps");
        foreach (var (x, y, scale) in new[] { (201, 600, 100), (2048, 2048, 100), (800, 600, 90) })
        {
            try { await target.RequestDesktopResizeAsync(x, y, scale); throw new Exception("Invalid layout."); }
            catch (ArgumentOutOfRangeException) { }
        }
        await target.RequestDesktopResizeAsync(1280, 720, 125);
        var layout = new PacketReader(stream.Sent[9].AsMemory()[^59..]);
        layout.Expect([0x31, 0x34, 0x12]);
        foreach (int expected in new[] { 2, 56, 40, 1, 1, 0, 0, 1280, 720, 271, 152, 0, 125, 100 })
            if (layout.U32() != expected) throw new Exception("Unexpected display control layout.");
        layout.End();
        McsTests.Check(target.Info.Width == 800, "Resize request includes physical size and scale, waits for server activation");
        McsTests.Check(await target.ReadEventAsync() is RdpDisplayControlClosed, "Display control closes independently");
        await Unavailable();
        McsTests.Check(target.IsActive && stream.Sent.Count == 11, "No sends after display control close");
        foreach (var hex in new[] { "0100000002000000FF", "0200000003000000FF", "010001000100000000", "0100000023000000FF" })
        {
            try { new ChannelAssembly().Append(Convert.FromHexString(hex)); throw new Exception("Malformed channel data."); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true, "Channel reassembly checks flags, boundaries and size");
    }
}
