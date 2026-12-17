using System.Text;
using SuirenSDK.RDP;
using static ChannelTests;

internal static class ClipboardTransferTests
{
    private static byte[] Message(int type, int flags, byte[] data) => RdpWire.Build(w =>
    {
        w.U16(type); w.U16(flags); w.Write(data.Length); w.Write(data);
    });

    private static readonly byte[] Caps = Message(7, 0, [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 14, 0, 0, 0]);
    private static readonly byte[] Start = Message(1, 0, []);
    private static readonly byte[] Accepted = Message(3, 1, []);

    internal static TextClipboard Ready(RdpClientOptions options)
    {
        var clipboard = new TextClipboard(options);
        var events = new Queue<RdpEvent>();
        clipboard.Process(Caps, events);
        var response = clipboard.Process(Start, events);
        if (response[0][20] != (options.EnableClipboardFiles ? 14 : 2)) throw new Exception("Unrequested file access.");
        clipboard.Process(Accepted, events);
        return clipboard;
    }

    internal static async Task RunAsync()
    {
        var opt = new RdpClientOptions { EnableClipboardFiles = true, EnableClipboardImages = true, EnableClipboardRichText = true };
        var a = Ready(opt);
        var b = Ready(opt);
        var events = new Queue<RdpEvent>();
        var other = new Queue<RdpEvent>();
        var text = Ready(new RdpClientOptions { EnableClipboardText = true });
        try { text.OfferFile("demo.txt", new byte[1]); throw new Exception("Unexpected file support."); }
        catch (RdpException e) when (e.Error == RdpError.Unsupported) { }
        try { a.Offer("text"); throw new Exception("Unexpected plain text support."); }
        catch (RdpException e) when (e.Error == RdpError.Unsupported)
        { McsTests.Check(true, "File, rich text and plain text permissions are independent"); }
        foreach (var format in Enum.GetValues<RdpClipboardFormat>())
        {
            byte[] data = Encoding.UTF8.GetBytes("opaque wire bytes 123");
            var announce = a.OfferData(format, data);
            data[0] = 42;
            a.Process(b.Process(announce, events).Single(), other);
            var request = b.RequestData(format);
            var response = a.Process(request, other).Single();
            b.Process(response, events);
            var notice = (RdpClipboardFormatsChanged)events.Dequeue();
            var result = (RdpClipboardData)events.Dequeue();
            McsTests.Check(result.Success && result.Format == format && result.Data.Span[0] == 'o' &&
                (notice.HasRichText || notice.HasDib || notice.HasHtml) && !notice.HasUnicodeText &&
                !result.ToString().Contains("opaque"), $"Explicit {format} clipboard round trip and snapshot");
        }

        foreach (string name in new[] { "../path", "a\\b", "C:temp", "con.txt", "a\0b", "a.", "NUL" })
        {
            try { a.OfferFile(name, new byte[1]); throw new Exception("Unexpected file name."); }
            catch (ArgumentException) { }
        }
        byte[] contents = [1, 2, 3, 4, 5];
        var offer = a.OfferFile("確認.txt", contents);
        contents[0] = 99;
        a.Process(b.Process(offer, events).Single(), other);
        var descriptor = a.Process(b.RequestData(null), other).Single();
        b.Process(descriptor, events);
        if (events.Dequeue() is not RdpClipboardFormatsChanged { HasFiles: true }) throw new Exception("Missing file format.");
        var list = (RdpClipboardFileList)events.Dequeue();
        var entry = list.Files.Single();
        McsTests.Check(entry.Name == "確認.txt" && entry.Size == 5 && descriptor.Length == 604 &&
            !list.ToString().Contains("確認") && !entry.ToString()!.Contains("確認"), "File list contains metadata only and redacts names");
        try { b.RequestChunk(entry, 0, 1024 * 1024 + 1); throw new Exception("Oversize request."); }
        catch (ArgumentOutOfRangeException) { }
        try { b.RequestChunk(entry, 5, 1); throw new Exception("Out of bounds request."); }
        catch (ArgumentOutOfRangeException) { McsTests.Check(true, "Reject invalid file ranges before sending"); }
        byte[] query = Message(8, 0, [42, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, .. new byte[8], 8, 0, 0, 0]);
        McsTests.Check(a.Process(query, other).Single().AsSpan()[^12..].SequenceEqual(
            new byte[] { 42, 0, 0, 0, 5, 0, 0, 0, 0, 0, 0, 0 }), "File size query carries the requested stream ID");
        var first = b.RequestChunk(entry, 0, 3);
        var late = a.Process(first, other).Single();
        b.CancelChunk(null);
        var retry = b.RequestChunk(entry, 0, 3);
        b.Process(late, events);
        if (events.Count != 0) throw new Exception("Late clipboard chunk delivered.");
        b.Process(a.Process(retry, other).Single(), events);
        var chunk = (RdpClipboardFileChunk)events.Dequeue();
        McsTests.Check(chunk.BytesThrough == 3 && !chunk.IsLast && chunk.Data.Span.SequenceEqual(new byte[] { 1, 2, 3 }),
            "File range cancellation drops late replies and protects original bytes");
        b.Process(a.Process(b.RequestChunk(entry, 3, 123), other).Single(), events);
        McsTests.Check(events.Dequeue() is RdpClipboardFileChunk { IsLast: true, BytesThrough: 5, Data.Length: 2 },
            "File range is clamped at EOF and reports progress");
        var stale = b.RequestChunk(entry, 0, 1);
        a.Process(b.Process(a.Offer(null), events).Single(), other);
        if (events.Dequeue() is not RdpClipboardFileChunk { Success: false } || a.Process(stale, other).Single()[2] != 2)
            throw new Exception("Revoked file remained readable.");
        try { b.RequestChunk(entry, 0, 1); throw new Exception("Stale file retained."); }
        catch (InvalidOperationException)
        { McsTests.Check(true, "Ownership changes cancel ranges and revoke all previous handles"); }

        var wire = new ScriptedStream([.. Indication(1008, Caps), .. Indication(1008, Start), .. Indication(1008, Accepted),
            .. Indication(1008, Accepted), .. Indication(1008, Message(4, 0, [8, 0, 0, 0])),
            .. Indication(1008, Message(2, 0, []))]);
        var mcs = new McsConnection(wire, 1010, 1007) { Channels = new Dictionary<string, int> { ["cliprdr"] = 1008 } };
        await using var session = new RdpSession(new(mcs, 1, 1002, new(800, 600, 16)), new(mcs), options: opt);
        if (await session.ReadEventAsync() is not RdpClipboardReady) throw new Exception("No clipboard ready.");
        await session.OfferClipboardDataAsync(RdpClipboardFormat.Dib, new byte[70000]);
        if (await session.ReadEventAsync() is not RdpClipboardOfferResult { Accepted: true }) throw new Exception("No offer.");
        McsTests.Check(await session.ReadEventAsync() is RdpClipboardFormatsChanged && wire.Sent.Count == 48,
            "SDK sends a 70 KB DIB payload only on request in bounded channel fragments");
    }
}
