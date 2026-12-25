using System.Text;
using SuirenSDK.RDP;
using static ClipboardAssertions;
using Upload = SuirenSDK.RDP.RdpClipboardTreeUpload;

internal static class ClipboardFileLimitTests
{
    private const int MiB = 1024 * 1024;
    private const long ReceiveCeiling = 128L * uint.MaxValue;
    private static readonly byte[] Accepted = Pdu(3, 1);
    private static readonly byte[] Formats = Pdu(2, 0,
        [3, 192, 0, 0, .. Encoding.Unicode.GetBytes("FileGroupDescriptorW\0")]);

    private static RdpClientOptions Options(RdpClipboardPolicy policy) =>
        new() { EnableClipboardFiles = true, ClipboardPolicy = policy };

    private static void ValidateLimits()
    {
        var defaults = new RdpClipboardPolicy();
        Require(defaults.MaximumSendFileBytes == 64L * MiB && defaults.MaximumSendTotalFileBytes == 16L * MiB,
            "Limits.Default.Send");
        Require(defaults.MaximumReceiveFileBytes == uint.MaxValue && defaults.MaximumReceiveTotalFileBytes == ReceiveCeiling,
            "Limits.Default.Receive");
        Require(defaults.MaximumFileBytes == uint.MaxValue && defaults.MaximumTreeBytes == uint.MaxValue,
            "Limits.Default.Legacy");

        static void Bounds(string label, long maximum, Func<long, RdpClipboardPolicy> set)
        {
            Options(set(1)).Validate();
            Options(set(maximum)).Validate();
            foreach (long n in new[] { -1L, 0L, maximum + 1, long.MaxValue })
            {
                bool rejected = false;
                try { Options(set(n)).Validate(); }
                catch (ArgumentException) { rejected = true; }
                Require(rejected, "Limits.Invalid." + label);
            }
        }
        Bounds("SendFile", uint.MaxValue, n => new() { MaximumSendFileBytes = n });
        Bounds("SendTotal", uint.MaxValue, n => new() { MaximumSendTotalFileBytes = n });
        Bounds("ReceiveFile", uint.MaxValue, n => new() { MaximumReceiveFileBytes = n });
        Bounds("ReceiveTotal", ReceiveCeiling, n => new() { MaximumReceiveTotalFileBytes = n });
    }

    private static byte[] Pdu(int type, int flags, params byte[] data) => RdpWire.Build(w =>
    {
        w.U16(type); w.U16(flags); w.Write(data.Length); w.Write(data);
    });

    private static byte[] Capabilities(byte flags) => Pdu(7, 0,
        [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, flags, 0, 0, 0]);

    private static RdpSession Open(RdpClipboardPolicy policy, out ScriptedStream stream, params byte[][] replies)
    {
        Options(policy).Validate();
        // The peer advertises CB_HUGE_FILE_SUPPORT_ENABLED (0x20) as well.
        byte[][] startup = [Capabilities(0x2e), Pdu(1, 0), Accepted];
        using var wire = new MemoryStream();
        foreach (var pdu in startup.Concat(replies))
        for (int offset = 0; offset < pdu.Length; offset += 1600)
        {
            int end = Math.Min(offset + 1600, pdu.Length);
            int flags = 0x10 | (offset == 0 ? 1 : 0) | (end == pdu.Length ? 2 : 0);
            wire.Write(ChannelTests.Indication(1008, pdu[offset..end], flags, pdu.Length));
        }
        stream = new ScriptedStream(wire.ToArray());
        var mcs = new McsConnection(stream, 1010, 1007) { Channels = new Dictionary<string, int> { ["cliprdr"] = 1008 } };
        return new(new(mcs, 1, 1002, new(800, 600, 16)), new(mcs), options: Options(policy));
    }

    private static async Task<T> Next<T>(RdpSession session) where T : RdpEvent =>
        await session.ReadEventAsync() as T ?? throw new Exception($"Expected {typeof(T).Name}.");

    private static async Task Throws<T>(string label, Func<ValueTask> action) where T : Exception
    {
        bool caught = false;
        try { await action(); }
        catch (T) { caught = true; }
        Require(caught, label);
    }

    private static ValueTask Offer(RdpSession session, bool tree, ReadOnlyMemory<byte>[] files)
    {
        if (tree)
            return session.OfferClipboardTreeAsync([Upload.Directory("root"),
                .. files.Select((data, i) => Upload.File($@"root\f{i}.bin", data))]);
        if (files.Length == 1) return session.OfferClipboardFileAsync("f0.bin", files[0]);
        return session.OfferClipboardFilesAsync(files.Select((data, i) => new RdpClipboardUpload($"f{i}.bin", data)).ToArray());
    }

    private static async Task Send(bool tree, string label, RdpClipboardPolicy policy, bool allowed,
        params ReadOnlyMemory<byte>[] files)
    {
        await using var session = Open(policy, out var wire, Accepted);
        await Next<RdpClipboardReady>(session);
        int before = wire.Sent.Count;
        if (!allowed)
        {
            await Throws<ArgumentException>(label, () => Offer(session, tree, files));
            if (wire.Sent.Count != before || !session.IsActive) throw new Exception("Rejected offer changed the session.");
            return;
        }
        await Offer(session, tree, files);
        Require(wire.Sent.Count == before + 1 && (await Next<RdpClipboardOfferResult>(session)).Accepted, label);
    }

    // Independent descriptor fixture. No need to allocate the advertised number of bytes.
    private static byte[] Listing(bool tree, params long[] sizes) => Pdu(5, 1, RdpWire.Build(w =>
    {
        void Item(string name, bool directory, long size)
        {
            w.Write(0x44); w.Write(new byte[32]); w.Write(directory ? 0x10 : 0x80); w.Write(new byte[24]);
            w.Write((uint)(size >> 32)); w.Write(unchecked((uint)size));
            w.Write(Encoding.Unicode.GetBytes(name.PadRight(260, '\0')));
        }
        w.Write(sizes.Length + (tree ? 1 : 0));
        if (tree) Item("root", true, 0);
        for (int i = 0; i < sizes.Length; i++) Item(tree ? $@"root\f{i}.bin" : $"f{i}.bin", false, sizes[i]);
    }));

    private static async Task Receive(bool tree, string label, RdpClipboardPolicy policy, string? failure,
        params long[] sizes)
    {
        await using var session = Open(policy, out var wire, Formats, Listing(tree, sizes));
        await Next<RdpClipboardReady>(session);
        await Next<RdpClipboardFormatsChanged>(session);
        int before = wire.Sent.Count;
        if (tree)
        {
            await session.RequestClipboardTreeAsync();
            var list = await Next<RdpClipboardTreeList>(session);
            Require(list.FailureCode == failure && (failure == null
                ? list.Success && list.Entries[0].IsDirectory && list.Entries.Skip(1).Select(e => e.File!.Size).SequenceEqual(sizes)
                : !list.Success && list.Entries.Count == 0), label);
        }
        else
        {
            await session.RequestClipboardFilesAsync();
            var list = await Next<RdpClipboardFileList>(session);
            Require(list.FailureCode == failure && (failure == null
                ? list.Success && list.Files.Select(f => f.Size).SequenceEqual(sizes)
                : !list.Success && list.Files.Count == 0), label);
        }
        if (wire.Sent.Count != before + 1 || !session.IsActive) throw new Exception("Unexpected metadata request traffic.");
    }

    private static async Task Boundaries(bool tree)
    {
        string mode = tree ? "Limits.Tree." : "Limits.Flat.";
        var send = new RdpClipboardPolicy { MaximumSendFileBytes = 3, MaximumSendTotalFileBytes = 5,
            MaximumReceiveFileBytes = 1, MaximumReceiveTotalFileBytes = 1 };
        var receive = new RdpClipboardPolicy { MaximumReceiveFileBytes = 3, MaximumReceiveTotalFileBytes = 5,
            MaximumSendFileBytes = 1, MaximumSendTotalFileBytes = 1 };
        var legacyFile = new RdpClipboardPolicy { MaximumFileBytes = 2 };
        var legacyTree = new RdpClipboardPolicy { MaximumTreeBytes = 4 };
        const string denied = "FilePolicy";
        await Send(tree, mode + "Send.Exact", send, true, new byte[3], new byte[2]);
        await Send(tree, mode + "Send.OneOver", send, false, new byte[4]);
        await Send(tree, mode + "Send.TotalOver", send, false, new byte[3], new byte[3]);
        await Send(tree, mode + "Send.LegacyFile", legacyFile, false, new byte[3]);
        await Send(tree, mode + "Send.LegacyTree", legacyTree, !tree, new byte[3], new byte[2]);
        await Send(tree, mode + "Send.Empty", new() { MaximumFileBytes = 0, MaximumTreeBytes = 0 }, true, new byte[0]);

        await Receive(tree, mode + "Receive.Exact", receive, null, 3, 2);
        await Receive(tree, mode + "Receive.OneOver", receive, denied, 4);
        await Receive(tree, mode + "Receive.TotalOver", receive, denied, 3, 3);
        await Receive(tree, mode + "Receive.LegacyFile", legacyFile, denied, 3);
        await Receive(tree, mode + "Receive.LegacyTree", legacyTree, tree ? denied : null, 3, 2);
        await Receive(tree, mode + "Receive.Empty", new() { MaximumFileBytes = 0, MaximumTreeBytes = 0 }, null, 0);
        await Receive(tree, mode + "Receive.HighSizeWord", new(), "FileDescriptor", 1L << 32);
        await Receive(tree, mode + "Receive.EntireUInt", new(), null, uint.MaxValue);
        await Receive(tree, mode + "Receive.TotalBeyondUInt", new(), tree ? denied : null, uint.MaxValue, 1);
    }

    private static byte[] Query(int streamId, int index, long offset, int count) => Pdu(8, 0, RdpWire.Build(w =>
    {
        w.Write(streamId); w.Write(index); w.Write(2); w.Write(offset); w.Write(count);
    }));

    private static async Task LargeSend(bool tree, ReadOnlyMemory<byte> payload)
    {
        string mode = tree ? "Limits.Tree.Large." : "Limits.Flat.Large.";
        var policy = new RdpClipboardPolicy { MaximumSendTotalFileBytes = payload.Length };
        await Send(tree, mode + "DefaultOver", new(), false, payload[..(16 * MiB + 1)]);
        await Send(tree, mode + "RaisedOver", policy, false, payload, new byte[1]);

        int index = tree ? 1 : 0;
        List<byte[]> queries = [Accepted, Query(1, index, 1L << 32, 1), Query(2, index, 0, MiB + 1)];
        // Start one byte in, then request 1 MiB at a time to exercise the short final reply.
        queries.Add(Query(3, index, 0, 1));
        for (int offset = 1; offset < payload.Length; offset += MiB)
            queries.Add(Query(4 + offset / MiB, index, offset, MiB));
        queries.Add(Formats);
        await using var session = Open(policy, out var wire, queries.ToArray());
        await Next<RdpClipboardReady>(session);
        Require(wire.Sent[0].AsSpan().EndsWith(Capabilities(0x0e)), mode + "NoHugeFiles");
        await Offer(session, tree, [payload]);
        Require((await Next<RdpClipboardOfferResult>(session)).Accepted, mode + "Accepted24MiB");
        int packet = wire.Sent.Count;
        await Next<RdpClipboardFormatsChanged>(session);

        bool Matches(byte[] pdu)
        {
            for (int offset = 0; offset < pdu.Length; offset += 1600)
            {
                int length = Math.Min(1600, pdu.Length - offset);
                if (packet >= wire.Sent.Count || !wire.Sent[packet++].AsSpan().EndsWith(pdu.AsSpan(offset, length)))
                    return false;
            }
            return true;
        }
        Require(Matches(Pdu(9, 2, [1, 0, 0, 0])), mode + "RejectHighOffset");
        Require(Matches(Pdu(9, 2, [2, 0, 0, 0])), mode + "RejectOversizedRange");
        int stream = 3;
        for (int offset = 0; offset < payload.Length;)
        {
            int count = offset == 0 ? 1 : Math.Min(MiB, payload.Length - offset);
            byte[] reply = RdpWire.Build(w =>
            {
                w.U16(9); w.U16(1); w.Write(count + 4); w.Write(stream); w.Write(payload.Span.Slice(offset, count));
            });
            if (!Matches(reply)) throw new Exception($"Unexpected file range at offset {offset}.");
            offset += count;
            stream++;
        }
        Require(Matches(Accepted) && wire.Sent.Count == packet, mode + "AllRangesAndShortTail");
    }

    private static async Task LargeReceive(bool tree, ReadOnlyMemory<byte> payload)
    {
        var policy = new RdpClipboardPolicy
        {
            MaximumReceiveFileBytes = payload.Length,
            MaximumReceiveTotalFileBytes = payload.Length,
            MaximumSendTotalFileBytes = 1
        };
        List<byte[]> incoming = [Formats, Listing(tree, payload.Length)];
        for (int i = 0; i < payload.Length; i += MiB)
        {
            byte[] block = new byte[4 + MiB];
            BitConverter.GetBytes(1 + i / MiB).CopyTo(block, 0);
            payload.Span.Slice(i, MiB).CopyTo(block.AsSpan(4));
            incoming.Add(Pdu(9, 1, block));
        }
        await using var session = Open(policy, out var wire, incoming.ToArray());
        await Next<RdpClipboardReady>(session);
        await Next<RdpClipboardFormatsChanged>(session);
        RdpClipboardFile file;
        if (tree)
        {
            await session.RequestClipboardTreeAsync();
            file = (await Next<RdpClipboardTreeList>(session)).Entries[1].File!;
        }
        else
        {
            await session.RequestClipboardFilesAsync();
            file = (await Next<RdpClipboardFileList>(session)).Files.Single();
        }
        using var output = new MemoryStream(payload.Length);
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload.Span));
        using var download = new RdpClipboardDownload(file, output, digest);
        string mode = tree ? "Limits.Tree.Download." : "Limits.Flat.Download.";
        for (int i = 0; i < payload.Length; i += MiB)
        {
            await download.RequestNextAsync(session, MiB);
            Require(wire.Sent[^1].AsSpan().EndsWith(Query(1 + i / MiB, tree ? 1 : 0, i, MiB)), mode + "Position");
            await download.AppendAsync(await Next<RdpClipboardFileChunk>(session));
        }
        Require(download.Complete && download.Sha256 == digest && download.BytesWritten == payload.Length &&
            output.GetBuffer().AsSpan().SequenceEqual(payload.Span), mode + "Exact24MiB");
    }

    private static async Task SelectedStreams()
    {
        var policy = new RdpClipboardPolicy { MaximumSendTotalFileBytes = 5, MaximumSendFileBytes = 3 };
        await using var session = Open(policy, out var wire, Accepted);
        await Next<RdpClipboardReady>(session);
        using var first = new MemoryStream([1, 2, 3]);
        using var second = new MemoryStream([4, 5, 6]);
        await Throws<ArgumentOutOfRangeException>("Limits.Streams.TotalOver", () => new ValueTask(
            ClipboardSelection.OfferApprovedAsync(session, [("a", first), ("b", second)], policy: policy)));
        Require(second.Position == 0 && first.CanRead && second.CanRead && wire.Sent.Count == 2,
            "Limits.Streams.OverBudgetNotReadOrOffered");
        first.Position = 0;
        second.SetLength(2);
        await ClipboardSelection.OfferApprovedAsync(session, [("a", first), ("b", second)], policy: policy);
        Require((await Next<RdpClipboardOfferResult>(session)).Accepted, "Limits.Streams.RetryAtLimit");
    }

    private sealed class FullDisk : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            if (Length == 0) return base.WriteAsync(buffer, token);
            WriteByte(buffer.Span[0]);
            throw new IOException("Synthetic disk full.", unchecked((int)0x80070070));
        }
    }

    private static async Task Interrupted(bool cancel)
    {
        // One successful two-byte write. Either abandon the second request and
        // reject its late response, or simulate disk exhaustion inside that write.
        var policy = new RdpClipboardPolicy { MaximumReceiveTotalFileBytes = 4 };
        await using var session = Open(policy, out var wire, Formats, Listing(true, 4),
            Pdu(9, 1, [1, 0, 0, 0, 11, 12]), Pdu(9, 1, [2, 0, 0, 0, 13, 14]), Formats);
        await Next<RdpClipboardReady>(session);
        await Next<RdpClipboardFormatsChanged>(session);
        await session.RequestClipboardTreeAsync();
        var file = (await Next<RdpClipboardTreeList>(session)).Entries[1].File!;
        using MemoryStream output = cancel ? new MemoryStream() : new FullDisk();
        using var download = new RdpClipboardDownload(file, output);
        string label = cancel ? "Limits.Cancel." : "Limits.DiskFull.";
        try
        {
            await Throws<ArgumentOutOfRangeException>(label + "HighOffset",
                () => session.RequestClipboardFileChunkAsync(file, 1L << 32, 1));
            await download.RequestNextAsync(session, 2);
            await download.AppendAsync(await Next<RdpClipboardFileChunk>(session));
            await download.RequestNextAsync(session, MiB);
            Require(wire.Sent[^1].AsSpan().EndsWith(Query(2, 1, 2, 2)), label + "ClampToRemaining");
            if (cancel)
            {
                await session.CancelClipboardFileRequestAsync();
                download.Dispose();
                Require(output.ToArray().SequenceEqual(new byte[] { 11, 12 }), label + "Prefix");
            }
            else
            {
                var last = await Next<RdpClipboardFileChunk>(session);
                try { await download.AppendAsync(last); throw new Exception("Expected disk exhaustion."); }
                catch (IOException ex) when (ex.HResult == unchecked((int)0x80070070)) { }
                Require(output.ToArray().SequenceEqual(new byte[] { 11, 12, 13 }), label + "PartialWrite");
            }
            Require(!download.Complete && download.Sha256 == null && download.BytesWritten == 2, label + "Incomplete");
            await Throws<InvalidOperationException>(label + "Stopped", () => download.RequestNextAsync(session));
            Require((await Next<RdpClipboardFormatsChanged>(session)).HasFiles && session.IsActive, label + "SessionUsable");
        }
        finally
        {
            // The SDK borrows the destination. Its owner discards uncommitted output.
            if (!download.Complete) output.SetLength(0);
        }
        Require(output.CanWrite && output.Length == 0, label + "CallerCleanup");
    }

    internal static async Task RunAsync()
    {
        ValidateLimits();
        foreach (bool tree in new[] { false, true }) await Boundaries(tree);
        long[] maximum = Enumerable.Repeat((long)uint.MaxValue, 128).ToArray();
        await Receive(false, "Limits.Flat.Receive.Legacy128", new(), null, maximum);
        await Receive(false, "Limits.Flat.Receive.Total64Bit", new() { MaximumReceiveTotalFileBytes = ReceiveCeiling - 1 },
            "FilePolicy", maximum);
        Console.WriteLine("PASS Independent clipboard file and list limits preserve legacy flat and tree budgets");

        byte[] bytes = new byte[24 * MiB];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i * 31 + (i >> 20));
        await Send(false, "Limits.Flat.DefaultExact", new(), true, bytes.AsMemory(0, 16 * MiB));
        foreach (bool tree in new[] { false, true }) await LargeSend(tree, bytes);
        Console.WriteLine("PASS Raised 24 MiB flat and tree offers serve bounded ranges without negotiating huge files");

        foreach (bool tree in new[] { false, true }) await LargeReceive(tree, bytes);
        await SelectedStreams();
        Console.WriteLine("PASS Flat and tree downloads verify 24 MiB in 1 MiB ranges and selected streams respect the budget");

        await Interrupted(cancel: true);
        await Interrupted(cancel: false);
        Console.WriteLine("PASS Cancellation and partial disk writes leave incomplete data for caller cleanup");
        Report();
    }
}
