using System.Text;
using SuirenSDK.RDP;
using static ChannelTests;

internal static class ClipboardTests
{
    internal static async Task RunAsync()
    {
        McsTests.Check(McsConnection.ConnectInitial(new()).AsSpan().IndexOf("cliprdr"u8) < 0 &&
            new RdpClientOptions { EnableClipboardText = true, EnableDisplayControl = true }
                .ChannelNames.SequenceEqual(["drdynvc", "cliprdr"]), "Text clipboard requires opt-in and has a separate channel");
        byte[] Msg(int type, int flags = 0, byte[]? data = null) => RdpWire.Build(w =>
        {
            w.U16(type); w.U16(flags); w.Write(data?.Length ?? 0);
            if (data is not null) w.Write(data);
        });
        byte[] Packet(int type, int flags = 0, byte[]? data = null) => Indication(1008, Msg(type, flags, data));
        byte[] unicode = [13, 0, 0, 0, 0, 0];
        var stream = new ScriptedStream([
            .. Packet(7, 0, [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 2, 0, 0, 0]),
            .. Packet(1), .. Packet(3, 1),
            .. Packet(2, 0, unicode), .. Packet(5, 1, Encoding.Unicode.GetBytes("日本語😀\0")),
            .. Packet(3, 1), .. Packet(4, 0, [15, 0, 0, 0]), .. Packet(4, 0, [13, 0, 0, 0]),
            .. Packet(2, 0, unicode), .. Packet(4, 0, [13, 0, 0, 0]),
            .. Packet(2, 0, []), .. Packet(5, 1, Encoding.Unicode.GetBytes("stale\0"))
        ]);
        var mcs = new McsConnection(stream, 1010, 1007)
            { Channels = new Dictionary<string, int> { ["cliprdr"] = 1008 } };
        await using var session = new RdpSession(new(mcs, 1, 1002, new(800, 600, 16)), new(mcs),
            options: new RdpClientOptions { EnableClipboardText = true });
        McsTests.Check(await session.ReadEventAsync() is RdpClipboardReady && stream.Sent.Count == 2 &&
            stream.Sent[1].AsSpan()[^8..].SequenceEqual(Msg(2)), "Clipboard handshake starts with no local data");
        McsTests.Check(await session.ReadEventAsync() is RdpClipboardFormatsChanged { HasUnicodeText: true } &&
            stream.Sent.Count == 3, "Format notice acknowledges without retrieving clipboard data");
        await session.RequestClipboardTextAsync();
        try { await session.RequestClipboardTextAsync(); throw new Exception("Overlapping requests."); }
        catch (InvalidOperationException) { }
        McsTests.Check(await session.ReadEventAsync() is RdpClipboardText { Text: "日本語😀" } received &&
            !received.ToString().Contains("日本語") && stream.Sent.Count == 4, "Explicit Unicode clipboard request and redacted record");
        foreach (string bad in new[] { "A\0", "\ud800", new string('x', 16385) })
        {
            try { await session.OfferClipboardTextAsync(bad); throw new Exception("Invalid clipboard text."); }
            catch (ArgumentException) { }
        }
        await session.OfferClipboardTextAsync(new string('文', 1000));
        McsTests.Check(stream.Sent[4].AsSpan()[^14..].SequenceEqual(Msg(2, 0, unicode)) &&
            await session.ReadEventAsync() is RdpClipboardOfferResult { Accepted: true },
            "Offer advertises only CF_UNICODETEXT until requested");
        McsTests.Check(await session.ReadEventAsync() is RdpClipboardFormatsChanged { HasUnicodeText: true } &&
            stream.Sent.Count == 9 && stream.Sent[5].AsSpan()[^8..].SequenceEqual(Msg(5, 2)) &&
            stream.Sent[6].AsSpan()[^1608..][4] == 0x11 && stream.Sent[7].AsSpan()[^418..][4] == 0x12 &&
            stream.Sent[7].AsSpan()[^4..].SequenceEqual(Encoding.Unicode.GetBytes("文\0")),
            "Reject file requests and fragment offered Unicode text at 1600 bytes");
        await session.RequestClipboardTextAsync();
        McsTests.Check(await session.ReadEventAsync() is RdpClipboardFormatsChanged { HasUnicodeText: false } &&
            stream.Sent[10].AsSpan()[^8..].SequenceEqual(Msg(5, 2)) &&
            await session.ReadEventAsync() is RdpClipboardText { Text: null },
            "Ownership change drops outdated requests and offered text");
        var codec = new TextClipboard();
        var events = new Queue<RdpEvent>();
        codec.Process(Msg(1), events);
        codec.Process(Msg(3, 1), events);
        codec.Process(Msg(2, 4, [13, 0, 0, 0, .. new byte[32]]), events);
        codec.Request();
        try { codec.Process(Msg(5, 1, [0, 0xd8, 0, 0]), events); throw new Exception("Malformed UTF-16."); }
        catch (InvalidDataException) { McsTests.Check(true, "Short format list and malformed UTF-16 rejection"); }
    }
}
