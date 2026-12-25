using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using SuirenSDK.RDP;
using static ClipboardAssertions;
using static ClipboardTransferTests;
using static SuirenSDK.RDP.RdpClipboardFormat;

internal static class ClipboardPayloadTests
{
    private const int Maximum = 100 * 1024 * 1024;
    // null here selects the separate CF_UNICODETEXT API. RequestData(null) is for file lists.
    private static string Name(RdpClipboardFormat? format) => format?.ToString() ?? "Text";
    private static RdpClientOptions Options(RdpClipboardFormat? format, int send, int receive) => new()
    {
        EnableClipboardText = format == null, EnableClipboardRichText = format != null,
        ClipboardPolicy = format switch
        {
            null => new() { MaximumSendTextBytes = send, MaximumReceiveTextBytes = receive },
            Html => new() { MaximumSendHtmlBytes = send, MaximumReceiveHtmlBytes = receive },
            RichText => new() { MaximumSendRichTextBytes = send, MaximumReceiveRichTextBytes = receive },
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        }
    };

    private static void Policy(RdpClipboardFormat? format)
    {
        int minimum = format == null ? 2 : 1;
        Options(format, minimum, Maximum).Validate();
        Options(format, Maximum, minimum).Validate();
        int[] invalid = format == null ? [-1, 0, 1, 3, Maximum - 1, Maximum + 1, Maximum + 2, int.MaxValue]
                                      : [-1, 0, Maximum + 1, int.MaxValue];
        foreach (int value in invalid)
        foreach (bool send in new[] { false, true })
        {
            var options = send ? Options(format, value, minimum) : Options(format, minimum, value);
            string name = $"Maximum{(send ? "Send" : "Receive")}{Name(format)}Bytes";
            try { options.Validate(); throw new Exception("Invalid clipboard policy accepted."); }
            catch (ArgumentOutOfRangeException ex) { Require(ex.ParamName == name, "Payload.Policy.Invalid." + name); }
        }
    }

    private static byte[] Request(TextClipboard clip, RdpClipboardFormat? format) =>
        format is { } kind ? clip.RequestData(kind) : clip.Request();

    // Reuse the actual framed response for dispatch. No extra wire image or padded 100 MiB fixture.
    private static void RoundTrip(RdpClipboardFormat? format, int size, string category, RdpClientOptions? defaults = null)
    {
        int minimum = format == null ? 2 : 1;
        var sender = Ready(defaults ?? Options(format, size, minimum));
        var receiver = Ready(defaults ?? Options(format, minimum, size));
        var events = new Queue<RdpEvent>();
        string label = $"Payload.{Name(format)}.{category}";
        string? text = null;
        byte[] data = [];
        byte[] offer;
        if (format is { } kind)
        {
            data = new byte[size + 1];
            for (int i = 0; i < size; i += 4096) data[i] = (byte)(i >> 12);
            data[size - 1] = 0xa7;
            try { sender.OfferData(kind, data); throw new Exception("Excess rich data accepted."); }
            catch (ArgumentOutOfRangeException ex) { Require(ex.ParamName == "data", label + ".SendOver"); }
            offer = sender.OfferData(kind, data.AsMemory(0, size));
        }
        else
        {
            // One extra UTF-16 code unit is the smallest representable send overrun.
            text = new string('文', size / 2 - 1);
            // Reuse the 100 MiB string against a ceiling two bytes smaller.
            var limit = size == Maximum ? Ready(Options(null, size - 2, minimum)) : sender;
            try
            {
                limit.Offer(size == Maximum ? text : text + "字");
                throw new Exception("Excess UTF-16 text accepted.");
            }
            catch (ArgumentException) { Require(true, label + ".SendOver"); }
            offer = sender.Offer(text);
        }
        sender.Process(receiver.Process(offer, events).Single(), events);
        events.Clear();
        var response = sender.Process(Request(receiver, format), events).Single();
        Require(response.Length == size + 8 && BinaryPrimitives.ReadInt32LittleEndian(response.AsSpan(4)) == size &&
            (format != null || (response[^2] | response[^1]) == 0), label + ".SendExact");
        receiver.Process(response, events);
        var result = events.Dequeue();
        Require(receiver.PendingResponseLimit == 0 && (format == null
            ? result is RdpClipboardText t && t.Text == text
            : result is RdpClipboardData d && d.Success && d.Format == format && d.Data.Span.SequenceEqual(data.AsSpan(0, size))),
            label + ".ReceiveExact");
    }

    private static void SplitHeaders(RdpClipboardFormat? format)
    {
        var target = Ready(Options(format, Maximum, Maximum));
        var peer = Ready(Options(format, 2, 2));
        var events = new Queue<RdpEvent>();
        target.Process(format is { } kind ? peer.OfferData(kind, new byte[1]) : peer.Offer(""), events);
        string label = "Payload." + Name(format) + ".Header.";
        void Reject(string category, uint size, int total, int type = 5, int flags = 1)
        {
            byte[] header = RdpWire.Build(w => { w.U16(type); w.U16(flags); w.Write(size); });
            var assembly = new ChannelAssembly(target.NormalMessageLimit, target);
            assembly.Append(RdpWire.Build(w => { w.Write(total); w.Write(0x11); w.Write(header, 0, 7); }));
            try
            {
                assembly.Append(RdpWire.Build(w => { w.Write(total); w.Write(0x10); w.Write(header[7]); }));
                throw new Exception("Invalid split response header accepted.");
            }
            catch (InvalidDataException ex)
            {
                string check = target.PendingResponseLimit == 0 ? "ClipboardState" : "ClipboardLength";
                Require(TextClipboard.Metadata(ex) is { } detail && detail.Type == type && detail.Check == check,
                    label + category);
            }
        }
        Reject("Unsolicited", 2, 10);
        Request(target, format);
        Require(target.PendingResponseLimit == Maximum, label + "RequestedLimit");
        // All fit within the four-byte trailer allowance. No body or LAST fragment follows.
        Reject("OneByteOver", Maximum + 1, Maximum + 9);
        Reject("UnsignedLength", uint.MaxValue, 16);
        Reject("FailureCannotBorrowLimit", Maximum, Maximum + 8, flags: 2);
        Reject("FormatsCannotBorrowLimit", Maximum, Maximum + 8, type: 2, flags: 0);
        if (format == null)
        {
            Reject("OneUnitOver", Maximum + 2, Maximum + 10);
            Reject("OddWithinLimit", Maximum - 1, Maximum + 7);
        }
    }

    private static async Task Session(RdpClipboardFormat? format)
    {
        const string local = "文😀", remote = "😀🌸";
        byte[] sent = format == null ? Encoding.Unicode.GetBytes(local + "\0") : [1, 2, 3, 4, 5];
        byte[] received = format == null ? Encoding.Unicode.GetBytes(remote + "\0") : [9, 8, 7];
        var peer = Ready(Options(format, received.Length, sent.Length));
        var offer = format is { } kind ? peer.OfferData(kind, received) : peer.Offer(remote);
        var requester = Ready(Options(format, sent.Length, received.Length));
        requester.Process(offer, new());
        var query = Request(requester, format);
        byte[] Reply(byte[] body) => RdpWire.Build(w => { w.Write(0x00010005); w.Write(body.Length); w.Write(body); });
        byte[] reply = [.. Reply(received), 0xfe, 0xed, 0xfa, 0xce];
        var wire = new ScriptedStream([.. ClipboardImageLimitTests.Hello,
            .. ClipboardImageLimitTests.Frame([3, 0, 1, 0, 0, 0, 0, 0]),
            .. ClipboardImageLimitTests.Frame(query), .. ClipboardImageLimitTests.Frame(offer),
            .. ChannelTests.Indication(1008, reply[..5], 0x11, reply.Length),
            .. ChannelTests.Indication(1008, reply[5..9], 0x10, reply.Length),
            .. ChannelTests.Indication(1008, reply[9..], 0x12, reply.Length),
            .. ClipboardImageLimitTests.Frame(Reply([.. received, 0]))]);
        await using var session = ClipboardImageLimitTests.Open(wire, Options(format, sent.Length, received.Length));
        if (await session.ReadEventAsync() is not RdpClipboardReady) throw new Exception("Missing handshake.");
        string label = "Payload." + Name(format) + ".Session.";
        try
        {
            if (format == null) await session.OfferClipboardTextAsync(local + "x");
            else await session.OfferClipboardDataAsync(format.Value, new byte[sent.Length + 1]);
            throw new Exception("Excess offer accepted.");
        }
        catch (ArgumentException) { Require(session.IsActive && wire.Sent.Count == 2, label + "RejectLocal"); }
        if (format == null) await session.OfferClipboardTextAsync(local);
        else await session.OfferClipboardDataAsync(format.Value, sent);
        if (await session.ReadEventAsync() is not RdpClipboardOfferResult { Accepted: true } ||
            await session.ReadEventAsync() is not RdpClipboardFormatsChanged)
            throw new Exception("Missing clipboard exchange.");
        Require(wire.Sent[3].AsSpan().EndsWith(Reply(sent)), label + "SendExact");
        ValueTask Fetch() => format == null ? session.RequestClipboardTextAsync() : session.RequestClipboardDataAsync(format.Value);
        await Fetch();
        var result = await session.ReadEventAsync();
        Require(format == null ? result is RdpClipboardText { Text: remote } :
            result is RdpClipboardData data && data.Success && data.Format == format && data.Data.Span.SequenceEqual(received),
            label + "ReceiveExactSplitTrailer");
        await Fetch();
        try { await session.ReadEventAsync(); throw new Exception("Excess response accepted."); }
        catch (RdpException ex)
        {
            Require(ex.Error == RdpError.InvalidMessage && !session.IsActive &&
                session.FailureReport is { Channel: "Clipboard", MessageType: 5 }, label + "RejectRemote");
        }
    }

    // The remote FORMAT_LIST advertises all formats at once. Each local offer replaces the
    // preceding snapshot, and exactly one explicitly requested response is in flight.
    private static byte[] AllFormats()
    {
        var formats = RdpWire.Build(w =>
        {
            w.Write(13); w.U16(0);
            w.Write(8); w.U16(0);
            w.Write(0xc001); w.Write(Encoding.Unicode.GetBytes("HTML Format\0"));
            w.Write(0xc002); w.Write(Encoding.Unicode.GetBytes("Rich Text Format\0"));
        });
        return RdpWire.Build(w => { w.U16(2); w.U16(0); w.Write(formats.Length); w.Write(formats); });
    }

    private static void MeasureInvalidFirst(TextClipboard target, bool requested)
    {
        // The outer total fits the 100 MiB + header + trailer ceiling. The inner
        // length incorrectly counts those four trailer bytes as part of the payload.
        var first = RdpWire.Build(w =>
        {
            w.Write(Maximum + 12); w.Write(0x11);
            w.U16(5); w.U16(1); w.Write(Maximum + 4);
        });
        string label = requested ? "Payload.Memory.InvalidFirst" : "Payload.Memory.UnsolicitedFirst";
        long before = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            new ChannelAssembly(target.NormalMessageLimit, target).Append(first);
            throw new Exception("Oversized clipboard response accepted.");
        }
        catch (InvalidDataException ex)
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Require(requested ? TextClipboard.Metadata(ex) is (5, "ClipboardLength") :
                ChannelAssembly.Diagnostic(ex)?.Contains("Check=MessageSize") == true, label + ".Rejected");
            Require(allocated < 1024 * 1024, label + ".Bounded");
            Console.WriteLine($"MEASURE {label}AllocatedBytes {allocated}");
        }
    }

    // Keep the strong locals for one round out of the stack frame that forces collection,
    // including in Debug builds where the JIT extends local lifetimes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReplaceOffers(TextClipboard sender, TextClipboard receiver, ChannelAssembly assembly,
        List<WeakReference> sent, List<WeakReference> received)
    {
        const int size = 1024 * 1024;
        var events = new Queue<RdpEvent>();
        receiver.Process(AllFormats(), events);
        Require(events.Dequeue() is RdpClipboardFormatsChanged
            { HasUnicodeText: true, HasDib: true, HasHtml: true, HasRichText: true }, "Payload.Memory.AllFormats");
        var fragment = new byte[8 + ChannelAssembly.DefaultChunk];
        foreach (var format in new RdpClipboardFormat?[] { null, Dib, Html, RichText })
        {
            var offer = format is { } kind ? sender.OfferData(kind, new byte[size]) :
                sender.Offer(new string('文', size / 2 - 1));
            sender.Process([3, 0, 1, 0, 0, 0, 0, 0], events);
            if (events.Dequeue() is not RdpClipboardOfferResult { Accepted: true }) throw new Exception("Offer rejected.");
            var query = Request(receiver, format);
            if (!query.AsSpan(8).SequenceEqual(offer.AsSpan(8, 4))) throw new Exception("Format identifier mismatch.");
            if (format == null)
            {
                try { receiver.RequestData(Dib); throw new Exception("Second pending request accepted."); }
                catch (InvalidOperationException)
                {
                    Require(receiver.PendingResponse is { UnicodeText: true }, "Payload.Memory.OneOutstandingRequest");
                }
            }
            var response = sender.Process(query, events).Single();
            sent.Add(new(response));
            Require(response.Length == size + 8 && ReferenceEquals(response, sender.Process(query, events).Single()),
                "Payload.Memory.ReusedSnapshot." + Name(format));

            byte[]? complete = null;
            BinaryPrimitives.WriteInt32LittleEndian(fragment, response.Length);
            for (int offset = 0; offset < response.Length;)
            {
                int n = Math.Min(fragment.Length - 8, response.Length - offset);
                fragment[4] = (byte)(0x10 | (offset == 0 ? 1 : 0) | (offset + n == response.Length ? 2 : 0));
                response.AsSpan(offset, n).CopyTo(fragment.AsSpan(8));
                complete = assembly.Append(fragment.AsMemory(0, n + 8));
                offset += n;
            }
            if (complete is null) throw new Exception("Missing assembled response.");
            received.Add(new(complete));
            receiver.Process(complete, events);
            var result = events.Dequeue();
            if (format == null && result is RdpClipboardText { Text: { } text } && text.Length == size / 2 - 1)
                received.Add(new(text));
            else if (result is not RdpClipboardData data || !data.Success || data.Format != format ||
                     !data.Data.Span.SequenceEqual(response.AsSpan(8)))
                throw new Exception("Unexpected clipboard data.");
        }
    }

    private static void MemoryRegression()
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var options = new RdpClientOptions
        {
            EnableClipboardText = true, EnableClipboardImages = true, EnableClipboardRichText = true,
            ClipboardPolicy = new()
            {
                MaximumSendTextBytes = Maximum, MaximumReceiveTextBytes = Maximum,
                MaximumSendImageBytes = Maximum, MaximumReceiveImageBytes = Maximum,
                MaximumSendHtmlBytes = Maximum, MaximumReceiveHtmlBytes = Maximum,
                MaximumSendRichTextBytes = Maximum, MaximumReceiveRichTextBytes = Maximum
            }
        };
        var sender = Ready(options);
        var receiver = Ready(options);
        var assembly = new ChannelAssembly(receiver.NormalMessageLimit, receiver);
        long idle = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(idle < 1024 * 1024, "Payload.Memory.BoundedIdle");
        Console.WriteLine($"MEASURE Payload.Memory.IdleAllocatedBytes {idle}");
        var target = Ready(options);
        target.Process(AllFormats(), new());
        MeasureInvalidFirst(target, requested: false);
        target.RequestData(Html);
        MeasureInvalidFirst(target, requested: true);
        Console.WriteLine("PASS Maximum clipboard settings and invalid 100 MiB FIRST declarations allocate under 1 MiB each");

        var sent = new List<WeakReference>();
        var received = new List<WeakReference>();
        for (int round = 0; round < 3; round++) ReplaceOffers(sender, receiver, assembly, sent, received);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        int superseded = sent.Take(sent.Count - 1).Count(reference => reference.IsAlive);
        int delivered = received.Count(reference => reference.IsAlive);
        Require(superseded == 0 && sent.Count(reference => reference.IsAlive) == 1, "Payload.Memory.OnlyCurrentOffer");
        Require(delivered == 0, "Payload.Memory.NoReceivedBuffers");
        sender.Offer(null);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        int remaining = sent.Count(reference => reference.IsAlive);
        Require(remaining == 0, "Payload.Memory.Withdrawn");
        GC.KeepAlive(sender);
        GC.KeepAlive(receiver);
        GC.KeepAlive(assembly);
        Console.WriteLine($"MEASURE Payload.Memory.SupersededAlive {superseded}");
        Console.WriteLine($"MEASURE Payload.Memory.ReceivedAlive {delivered}");
        Console.WriteLine($"MEASURE Payload.Memory.AfterWithdrawalAlive {remaining}");
        Console.WriteLine($"PASS Four-format overwrites release {sent.Count} sent and {received.Count} received objects after withdrawal");
    }

    internal static async Task RunAsync()
    {
        MemoryRegression();
        var plain = new RdpClientOptions { EnableClipboardText = true };
        var defaults = plain.ClipboardPolicy;
        Require(defaults.MaximumSendTextBytes == 32770 && defaults.MaximumReceiveTextBytes == 32770, "Payload.Text.Default");
        Require(defaults.MaximumSendHtmlBytes == 4 * 1024 * 1024 && defaults.MaximumReceiveHtmlBytes == 4 * 1024 * 1024, "Payload.Html.Default");
        Require(defaults.MaximumSendRichTextBytes == 4 * 1024 * 1024 && defaults.MaximumReceiveRichTextBytes == 4 * 1024 * 1024,
            "Payload.RichText.Default");
        RoundTrip(null, 32770, "Default", plain);
        foreach (var format in new RdpClipboardFormat?[] { null, Html, RichText })
        {
            Policy(format);
            SplitHeaders(format);
            await Session(format);
            RoundTrip(format, format == null ? 2 : 1, "Minimum");
            RoundTrip(format, Maximum, "100MiB");
            Console.WriteLine($"PASS {Name(format)} clipboard limits cover independent directions, split headers and 100 MiB payloads");
        }
        Report();
    }
}
