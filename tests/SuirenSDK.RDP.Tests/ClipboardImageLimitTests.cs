using System.Buffers.Binary;
using SuirenSDK.RDP;
using static ClipboardAssertions;
using static SuirenSDK.RDP.RdpClipboardFormat;

internal static class ClipboardImageLimitTests
{
    private const int MiB = 1024 * 1024, Default = 4 * MiB, Maximum = 100 * MiB;
    internal static readonly byte[] Hello = [
        .. Frame([7, 0, 0, 0, 16, 0, 0, 0, 1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 2, 0, 0, 0]),
        .. Frame([1, 0, 0, 0, 0, 0, 0, 0]), .. Frame([3, 0, 1, 0, 0, 0, 0, 0])];
    private static readonly byte[] Advertise = [2, 0, 0, 0, 6, 0, 0, 0, 8, 0, 0, 0, 0, 0];
    private static readonly byte[] Request = [4, 0, 0, 0, 4, 0, 0, 0, 8, 0, 0, 0];

    internal static byte[] Frame(byte[] message) => ChannelTests.Indication(1008, message);

    private static RdpClientOptions Options(int send, int receive) => new()
    {
        EnableClipboardImages = true, EnableClipboardRichText = true,
        ClipboardPolicy = new() { MaximumSendImageBytes = send, MaximumReceiveImageBytes = receive }
    };

    internal static RdpSession Open(Stream stream, RdpClientOptions options)
    {
        var mcs = new McsConnection(stream, 1010, 1007) { Channels = new Dictionary<string, int> { ["cliprdr"] = 1008 } };
        return new(new(mcs, 1, 1002, new(800, 600, 16)), new(mcs), options: options);
    }

    // Reuse the sender's actual fragments. No second contiguous copy of the large wire fixture.
    private sealed class Replay : MemoryStream
    {
        internal readonly Queue<byte[]> Frames = new();
        private ReadOnlyMemory<byte> current;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (current.IsEmpty && Frames.TryDequeue(out var next)) current = next;
            int n = Math.Min(current.Length, buffer.Length);
            current[..n].CopyTo(buffer);
            current = current[n..];
            return ValueTask.FromResult(n);
        }
    }

    private static async Task RoundTrip(int mib, int width, int height, int colors = 0)
    {
        // BITMAPINFOHEADER + optional RGBQUAD optimization table + 32-bpp BI_RGB scanlines.
        int size = checked(40 + colors * 4 + width * height * 4);
        Require(size == mib * MiB, "Image.Session.DibSize");
        var data = new byte[size + 1]; // the final byte is only for the rejection case
        BinaryPrimitives.WriteInt32LittleEndian(data, 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), height);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), 32);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(20), width * height * 4);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(32), colors);
        for (int i = 40; i < size; i += 4)
        {
            data[i] = (byte)(i >> 2);
            data[i + 1] = (byte)(i >> 10);
            data[i + 2] = (byte)(i >> 18);
        }

        using var replay = new Replay();
        replay.Frames.Enqueue(Hello);
        var wire = new ScriptedStream([.. Hello, .. Frame([3, 0, 1, 0, 0, 0, 0, 0]),
            .. Frame(Request), .. Frame([2, 0, 0, 0, 0, 0, 0, 0])]);
        await using (var sender = Open(wire, Options(size, 12)))
        {
            if (await sender.ReadEventAsync() is not RdpClipboardReady) throw new Exception("Clipboard handshake failed.");
            try { await sender.OfferClipboardDataAsync(Dib, data); throw new Exception("Accepted excess DIB byte."); }
            catch (ArgumentOutOfRangeException) { Require(sender.IsActive && wire.Sent.Count == 2, "Image.Session.SendOver"); }
            await sender.OfferClipboardDataAsync(Dib, data.AsMemory(0, size));
            data[40] ^= 0xff;
            Require(await sender.ReadEventAsync() is RdpClipboardOfferResult { Accepted: true } &&
                wire.Sent.Count == 3 && wire.Sent[2].AsSpan().EndsWith(Advertise), "Image.Session.AdvertiseOnly");
            if (await sender.ReadEventAsync() is not RdpClipboardFormatsChanged) throw new Exception("Missing ownership change.");
            data[40] ^= 0xff;
            int fragments = (size + 8 + 1599) / 1600;
            Require(wire.Sent.Count == 3 + fragments + 1, "Image.Session.FragmentCount");
            // Relay advertisement and response. Convert MCS Send Data Request to Indication.
            foreach (var frame in wire.Sent.Skip(2).Take(1 + fragments))
            {
                if (frame[7] != 0x64) throw new Exception("Unexpected MCS request.");
                frame[7] = 0x68;
                replay.Frames.Enqueue(frame);
            }
            wire.Sent.Clear();
        }

        await using var receiver = Open(replay, Options(12, size));
        if (await receiver.ReadEventAsync() is not RdpClipboardReady ||
            await receiver.ReadEventAsync() is not RdpClipboardFormatsChanged { HasDib: true })
            throw new Exception("Missing remote DIB offer.");
        await receiver.RequestClipboardDataAsync(Dib);
        Require(replay.ToArray().AsSpan().EndsWith(Request), "Image.Session.ExplicitRequest");
        var result = (RdpClipboardData)await receiver.ReadEventAsync();
        Require(result is { Success: true, Format: Dib } && result.Data.Span.SequenceEqual(data.AsSpan(0, size)) &&
            receiver.IsActive && replay.Frames.Count == 0, $"Image.Session.Reassembled{mib}MiB");
        Console.WriteLine($"PASS Public clipboard sessions preserve a {mib} MiB CF_DIB snapshot across channel fragments");
    }

    private static byte[] Response(int size, int trailer = 0)
    {
        byte[] pdu = new byte[8 + size + trailer];
        pdu[0] = 5;
        pdu[2] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(pdu.AsSpan(4), size);
        if (size > 0) pdu[7 + size] = 0x37;
        if (trailer > 0) pdu[^1] = 0xee;
        return pdu;
    }

    private static void Boundaries(string category, RdpClipboardFormat format, int limit,
        RdpClientOptions sending, RdpClientOptions receiving)
    {
        var sender = ClipboardTransferTests.Ready(sending);
        var receiver = ClipboardTransferTests.Ready(receiving);
        var events = new Queue<RdpEvent>();
        var over = Response(limit + 1);
        bool rejected = false;
        try { sender.OfferData(format, over.AsMemory(8)); }
        catch (ArgumentOutOfRangeException) { rejected = true; }
        Require(rejected, category + ".SendOver");
        var ad = sender.OfferData(format, over.AsMemory(8, limit));
        receiver.Process(ad, events);
        Require(events.Dequeue() is RdpClipboardFormatsChanged, category + ".SendExact");
        receiver.RequestData(format);
        receiver.Process(Response(limit, trailer: 4), events);
        var exact = (RdpClipboardData)events.Dequeue();
        Require(exact.Success && exact.Format == format && exact.Data.Length == limit && exact.Data.Span[^1] == 0x37,
            category + ".ReceiveExactTrailer");
        receiver.RequestData(format);
        try { receiver.Process(over, events); throw new Exception("Accepted extra payload byte as trailer."); }
        catch (InvalidDataException) { Require(events.Count == 0, category + ".ReceiveOver"); }
    }

    private static async Task Malformed(string category, RdpClientOptions options, byte[] frame)
    {
        var wire = new ScriptedStream([.. Hello, .. Frame(Advertise), .. frame]);
        await using var session = Open(wire, options);
        if (await session.ReadEventAsync() is not RdpClipboardReady ||
            await session.ReadEventAsync() is not RdpClipboardFormatsChanged { HasDib: true })
            throw new Exception("DIB request not ready.");
        await session.RequestClipboardDataAsync(Dib);
        try { await session.ReadEventAsync(); throw new Exception("Malformed image delivered."); }
        catch (RdpException ex)
        {
            Require(ex.Error == RdpError.InvalidMessage && !session.IsActive &&
                session.FailureReport is { Channel: "Clipboard" }, "Image.Invalid." + category);
        }
    }

    private static byte[] Declared(uint size)
    {
        var header = Response(0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), size);
        return header;
    }

    private static async Task FragmentChecks()
    {
        var small = Options(Maximum, 12);
        var exact = Response(12, trailer: 4);
        var wire = new ScriptedStream([.. Hello, .. Frame(Advertise),
            .. ChannelTests.Indication(1008, exact[..3], 0x11, exact.Length),
            .. ChannelTests.Indication(1008, exact[3..^2], 0x10, exact.Length),
            .. ChannelTests.Indication(1008, exact[^2..], 0x12, exact.Length)]);
        await using var session = Open(wire, small);
        if (await session.ReadEventAsync() is not RdpClipboardReady ||
            await session.ReadEventAsync() is not RdpClipboardFormatsChanged { HasDib: true })
            throw new Exception("Missing split header fixture.");
        await session.RequestClipboardDataAsync(Dib);
        Require(await session.ReadEventAsync() is RdpClipboardData { Success: true, Format: Dib } result &&
            result.Data.Span.SequenceEqual(exact.AsSpan(8, 12)), "Image.Session.SplitHeaderTrailer");

        await Malformed("ShortDib", small, Frame(Response(11)));
        await Malformed("CustomLimit", small, Frame(Response(13)));
        await Malformed("Trailer", small, Frame(Response(12, trailer: 3)));
        await Malformed("Truncated", small, Frame(Declared(12)));
        await Malformed("UnsignedLength", small, Frame(Declared(uint.MaxValue)));
        var large = Options(12, Maximum);
        await Malformed("ChannelTotal", large, ChannelTests.Indication(1008, Declared(12), 0x11, -1));
        // One excess payload byte fits within the trailer allowance. Reject as soon as
        // the split header completes, before a payload or LAST fragment arrives.
        byte[] over = Declared(Maximum + 1);
        const int total = 8 + Maximum + 1;
        await Malformed("SplitHeader", large, [
            .. ChannelTests.Indication(1008, over[..6], 0x11, total),
            .. ChannelTests.Indication(1008, over[6..], 0x10, total)]);
        Console.WriteLine("PASS Clipboard image limits distinguish split headers, trailers, forged totals and truncated messages");
    }

    private static void Policy()
    {
        var defaults = new RdpClientOptions { EnableClipboardImages = true };
        Require(defaults.ClipboardPolicy.MaximumSendImageBytes == Default &&
            defaults.ClipboardPolicy.MaximumReceiveImageBytes == Default, "Image.Policy.Default4MiB");
        foreach (int bad in new[] { int.MinValue, -1, 0, 11, Maximum + 1, int.MaxValue })
        foreach (bool sending in new[] { false, true })
        {
            var options = sending ? Options(bad, Default) : Options(Default, bad);
            string name = sending ? nameof(RdpClipboardPolicy.MaximumSendImageBytes) :
                nameof(RdpClipboardPolicy.MaximumReceiveImageBytes);
            try { options.Validate(); throw new Exception("Invalid image policy accepted."); }
            catch (ArgumentOutOfRangeException ex) { Require(ex.ParamName == name, "Image.Policy.Invalid." + name); }
        }
        var high = Options(Maximum, Maximum);
        var low = Options(12, 12);
        high.Validate();
        low.Validate();
        Boundaries("Image.Default", Dib, Default, defaults, defaults);
        Boundaries("Image.Minimum", Dib, 12, low, low);
        Boundaries("Image.Custom", Dib, 65537, Options(65537, 12), Options(12, 65537));
        foreach (var format in new[] { Html, RichText })
        {
            Boundaries("Image.Isolation." + format, format, Default, high, high);
            var clip = new TextClipboard(low);
            Require(clip.ValidSize(format, Default, sending: true) && clip.ValidSize(format, Default, sending: false),
                "Image.Isolation.SmallDibLimit." + format);
        }

        // Exercise the production size predicate and first-fragment allocation at the
        // ceiling independently of the full end-to-end test.
        var large = ClipboardTransferTests.Ready(high);
        foreach (bool sending in new[] { false, true })
        {
            string direction = sending ? "Send" : "Receive";
            Require(large.ValidSize(Dib, Maximum, sending), "Image.Maximum." + direction + "Exact");
            Require(!large.ValidSize(Dib, Maximum + 1, sending), "Image.Maximum." + direction + "Over");
            Require(!large.ValidSize(Dib, 11, sending), "Image.Minimum." + direction + "Under");
        }
        var events = new Queue<RdpEvent>();
        large.Process(Advertise, events);
        var first = RdpWire.Build(w => { w.Write(Maximum + 12); w.Write(0x11); w.Write(Declared(Maximum)); });
        try { new ChannelAssembly(TextClipboard.MaxMessage, large).Append(first); throw new Exception("Unsolicited large image."); }
        catch (InvalidDataException) { Require(large.PendingResponseLimit == 0, "Image.Maximum.Unsolicited"); }
        var early = new ChannelAssembly(TextClipboard.MaxMessage, large);
        early.Append(new byte[] { 20, 0, 0, 0, 1, 0, 0, 0, 5 });
        large.RequestData(Dib);
        try
        {
            early.Append(new byte[] { 20, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 12, 0, 0, 0 });
            throw new Exception("Request accepted after FIRST.");
        }
        catch (InvalidDataException ex)
        {
            Require(TextClipboard.Metadata(ex) is (5, "ClipboardState"), "Image.Maximum.UnsolicitedSplitHeader");
        }
        var assembly = new ChannelAssembly(TextClipboard.MaxMessage, large);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var partial = assembly.Append(first);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(partial == null && allocated < MiB, "Image.Maximum.BoundedFirstFragment");
        Console.WriteLine("PASS Default, minimum, custom and 100 MiB image policies preserve independent HTML and RTF limits");
    }

    private static void OwnershipChange()
    {
        var clip = ClipboardTransferTests.Ready(Options(12, Maximum));
        var events = new Queue<RdpEvent>();
        clip.Process(Advertise, events);
        clip.RequestData(Dib);
        clip.Process(Advertise, events); // superseded before the old, large reply arrives
        events.Clear();
        clip.Process(Response(Default + 1), events);
        Require(events.Dequeue() is RdpClipboardData { Success: false, Data.IsEmpty: true }
            && clip.PendingResponseLimit == 0, "Image.Ownership.Invalidated");
        clip.RequestData(Dib);
        clip.Process(Response(12), events);
        Require(events.Dequeue() is RdpClipboardData { Success: true, Data.Length: 12 }
            && clip.PendingResponseLimit == 0, "Image.Ownership.Retry");
        clip.OfferData(Dib, new byte[12]);
        clip.Process([3, 0, 1, 0, 0, 0, 0, 0], events);
        clip.Offer(null);
        clip.Process([3, 0, 1, 0, 0, 0, 0, 0], events);
        Require(clip.Process(Request, events).Single()[2] == 2, "Image.Ownership.Withdrawn");
        Console.WriteLine("PASS Superseded large DIB bytes are withheld and the next explicit request succeeds");
    }

    internal static async Task RunAsync()
    {
        Policy();
        OwnershipChange();
        await FragmentChecks();
        await RoundTrip(24, 4363, 1442);
        await RoundTrip(64, 5598, 2997);
        await RoundTrip(100, 5124, 5116, colors: 6);
        Report();
    }
}
