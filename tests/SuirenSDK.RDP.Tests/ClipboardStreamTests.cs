using SuirenSDK.RDP;
using static ClipboardAssertions;
using Upload = SuirenSDK.RDP.RdpClipboardStreamUpload;

internal static partial class ClipboardStreamTests
{
    private const int MiB = 1024 * 1024;
    private const long Max = uint.MaxValue;
    private static readonly RdpClipboardPolicy Large = new() { MaximumSendFileBytes = Max, MaximumSendTotalFileBytes = Max };
    private static readonly byte[] Accepted = Pdu(3, 1);
    // Request an unsupported format after the ranges. Its rejection is an ordered
    // acknowledgement before the fixture announces a *new* clipboard owner.
    private static readonly byte[] Barrier = Pdu(4, 0, [0, 0, 0, 0]);
    private static readonly byte[] Formats = Pdu(2, 0);
    private static readonly byte[] Hello = [
        .. Frame(Pdu(7, 0, [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 0x2e, 0, 0, 0])),
        .. Frame(Pdu(1, 0)), .. Frame(Accepted)];

    private enum Fault { None, Grow, Eof, ReadError }

    // A seekable virtual file. Only the requested bytes exist, including across
    // the signed 32-bit boundary. Short reads force a partial-range retry.
    private sealed class Source(long length, Fault fault = Fault.None) : Stream
    {
        internal bool Readable = true, Seekable = true, Closed;
        internal long Size = length;
        internal long BytesRead;
        internal int Calls;
        public override bool CanRead => Readable && !Closed;
        public override bool CanSeek => Seekable && !Closed;
        public override bool CanWrite => false;
        public override long Length => Size;
        public override long Position { get; set; }
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Size + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        public override int Read(byte[] buffer, int offset, int count) => Fill(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Fill(buffer.Span));
        }
        private int Fill(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(Closed, this);
            if (!Readable || Position < 0 || Position > Size || buffer.Length > MiB)
                throw new IOException("Invalid source read.");
            Calls++;
            if (Calls > 1 && fault == Fault.Eof) return 0;
            if (Calls > 1 && fault == Fault.ReadError) throw new IOException("Synthetic source failure.");
            int n = (int)Math.Min(Size - Position, Math.Min(buffer.Length, 8191));
            for (int i = 0; i < n; i++) buffer[i] = (byte)((Position + i) % 251);
            Position += n;
            BytesRead += n;
            if (fault == Fault.Grow) Size++;
            return n;
        }
        protected override void Dispose(bool disposing) { Closed = true; base.Dispose(disposing); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Pdu(int type, int flags, params byte[] data) => RdpWire.Build(w =>
    {
        w.U16(type); w.U16(flags); w.Write(data.Length); w.Write(data);
    });
    private static byte[] Frame(byte[] pdu) => ChannelTests.Indication(1008, pdu);
    private static byte[] Query(int id, int index, long offset, int size, int flags = 2, int? clipId = null) =>
        Pdu(8, 0, RdpWire.Build(w =>
        {
            w.Write(id); w.Write(index); w.Write(flags); w.Write(offset); w.Write(size);
            if (clipId.HasValue) w.Write(clipId.Value);
        }));
    private static byte[] Failed(int id) => Pdu(9, 2, BitConverter.GetBytes(id));

    private static RdpSession Open(RdpClipboardPolicy policy, out ScriptedStream wire, params byte[][] messages)
        => Session(policy, wire = new ScriptedStream([.. Hello, .. messages.SelectMany(Frame)]));

    private static RdpSession Session(RdpClipboardPolicy policy, ScriptedStream wire)
    {
        var options = new RdpClientOptions { EnableClipboardFiles = true, ClipboardPolicy = policy };
        options.Validate();
        var mcs = new McsConnection(wire, 1010, 1007) { Channels = new Dictionary<string, int> { ["cliprdr"] = 1008 } };
        return new(new(mcs, 1, 1002, new(800, 600, 16)), new(mcs), options: options);
    }

    private static async Task<T> Next<T>(RdpSession session) where T : RdpEvent =>
        await session.ReadEventAsync() as T ?? throw new Exception($"Expected {typeof(T).Name}.");

    private static async Task RoundTrip(bool tree)
    {
        string label = tree ? "Stream.Tree." : "Stream.Flat.";
        int index = tree ? 2 : 0;
        (long Offset, int Count)[] requests = [
            (Max - MiB - 5, MiB), (Max - 5, MiB), (int.MaxValue - 2L, 17), (0, 7), (Max - 1, 1)];
        var queries = requests.Select((r, i) => Query(i + 1, index, r.Offset, (int)Math.Min(Max - r.Offset, r.Count)));
        using var data = new Source(Max);
        using var empty = new Source(0);
        Upload[] batch = tree ? [Upload.Directory("資料"), Upload.Directory(@"資料\空"),
            Upload.File(@"資料\a.bin", data), Upload.Directory("other"), Upload.File(@"other\a.bin", empty)]
            : [Upload.File("a.bin", data)];
        await using (var sender = Open(Large, out var sent, [Accepted, Pdu(4, 0, [3, 192, 0, 0]), .. queries, Barrier, Formats]))
        {
            await Next<RdpClipboardReady>(sender);
            long baseline = GC.GetTotalAllocatedBytes(precise: true);
            await using var offer = await sender.OfferClipboardStreamsAsync(batch);
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - baseline;
            Require(allocated < 16 * MiB, label + "BoundedDeclaration");
            Console.WriteLine($"MEASURE {label}Size={Max} offerProcessAllocatedBytes={allocated} sourceBytesRead={data.BytesRead}");
            batch[index] = Upload.Directory("changed");
            Require((await Next<RdpClipboardOfferResult>(sender)).Accepted && data.Calls == 0 &&
                sent.Sent.Count == 3, label + "MetadataOnly");
            await Next<RdpClipboardFormatsChanged>(sender);
            Require(data.BytesRead == MiB + 5 + 17 + 7 + 1 && empty.Calls == 0, label + "OnlyRequestedBytes");
            Require(data.Position == 0 && sent.Sent[^2].AsSpan().EndsWith(Pdu(5, 2)) && sent.Sent[^1].AsSpan().EndsWith(Accepted), label + "RestoredPosition");

            // Replay the actual advertisement, descriptors and every range fragment.
            // Adapt the MCS Send Data Request to an Indication for the receiving session.
            using var frames = new MemoryStream();
            frames.Write(Hello);
            foreach (var packet in sent.Sent.Skip(2).SkipLast(2))
            {
                if (packet[7] != 0x64) throw new Exception("Expected an MCS request.");
                frames.Write(packet, 0, 7);
                frames.WriteByte(0x68);
                frames.Write(packet, 8, packet.Length - 8);
            }
            var replay = new ScriptedStream(frames.ToArray());
            await using var receiver = Session(new(), replay);
            await Next<RdpClipboardReady>(receiver);
            if (!(await Next<RdpClipboardFormatsChanged>(receiver)).HasFiles) throw new Exception("Missing files.");
            RdpClipboardFile file;
            if (tree)
            {
                await receiver.RequestClipboardTreeAsync();
                var list = await Next<RdpClipboardTreeList>(receiver);
                Require(list.Success && list.Entries.Select(e => e.RelativePath)
                    .SequenceEqual(["資料", @"資料\空", @"資料\a.bin", "other", @"other\a.bin"]) &&
                    list.Entries[1].IsDirectory && list.Entries[4].File is { Size: 0 }, label + "Hierarchy");
                file = list.Entries[index].File!;
            }
            else
            {
                await receiver.RequestClipboardFilesAsync();
                file = (await Next<RdpClipboardFileList>(receiver)).Files.Single();
            }
            Require(file.Size == Max && file.Name == "a.bin", label + "UnsignedLength");
            for (int i = 0; i < requests.Length; i++)
            {
                var (offset, requested) = requests[i];
                int size = (int)Math.Min(requested, Max - offset);
                await receiver.RequestClipboardFileChunkAsync(file, offset, requested);
                if (i == 0)
                {
                    int packets = replay.Sent.Count;
                    try
                    {
                        await receiver.RequestClipboardFileChunkAsync(file, 0, 1);
                        throw new Exception("Overlapping range accepted.");
                    }
                    catch (InvalidOperationException)
                    {
                        Require(receiver.IsActive && replay.Sent.Count == packets, label + "NoOverlappingDownload");
                    }
                }
                var part = await Next<RdpClipboardFileChunk>(receiver);
                Require(replay.Sent[^1].AsSpan().EndsWith(Query(i + 1, index, offset, size)) &&
                    part.Success && part.File == file && part.Offset == offset && part.Data.Length == size &&
                    part.IsLast == (offset + size == Max) && part.BytesThrough == offset + size, label + "Ranges");
                for (int j = 0; j < size; j++)
                    if (part.Data.Span[j] != (offset + j) % 251) throw new Exception("Incorrect stream range bytes.");
            }
            Require(replay.Position == replay.Length && receiver.IsActive, label + "ExactReplay");
        }
        Require(data.CanRead && empty.CanRead, label + "Ownership");
    }

    private static async Task CheckPolicy(string name, RdpClipboardPolicy policy, bool allow, params long[] sizes)
    {
        var sources = sizes.Select(size => new Source(size)).ToArray();
        var entries = sources.Select((file, i) => Upload.File($"f{i}.bin", file)).ToArray();
        await using var session = Open(policy, out var wire, Accepted);
        await Next<RdpClipboardReady>(session);
        try
        {
            await using var lease = await session.OfferClipboardStreamsAsync(entries);
            Require(allow && (await Next<RdpClipboardOfferResult>(session)).Accepted, "Stream.Policy." + name);
        }
        catch (ArgumentException) when (!allow)
        {
            Require(wire.Sent.Count == 2 && session.IsActive, "Stream.Policy." + name);
        }
        finally
        {
            foreach (var source in sources)
            {
                if (!source.CanRead || source.Calls != 0) throw new Exception("Policy accessed or closed source data.");
                source.Dispose();
            }
        }
    }

    private static async Task Limits()
    {
        await CheckPolicy("DefaultExact", new(), true, 16 * MiB);
        await CheckPolicy("DefaultOver", new(), false, 16 * MiB + 1);
        var totalRaised = new RdpClipboardPolicy { MaximumSendTotalFileBytes = Max };
        await CheckPolicy("DefaultFileExact", totalRaised, true, 64 * MiB);
        await CheckPolicy("DefaultFileOver", totalRaised, false, 64 * MiB + 1);
        await CheckPolicy("HighWord", Large, false, Max + 1);
        await CheckPolicy("TotalExact", Large, true, Max - 1, 1);
        await CheckPolicy("TotalOver", Large, false, Max - 1, 2);
        await CheckPolicy("FileOnly", Large with { MaximumSendFileBytes = Max - 1 }, false, Max);
        await CheckPolicy("TotalOnly", Large with { MaximumSendTotalFileBytes = Max - 1 }, false, Max - 1, 1);
        await CheckPolicy("LegacySingle", Large with { MaximumFileBytes = 1 }, false, 2);
        await CheckPolicy("LegacyTree", Large with { MaximumTreeBytes = 1 }, false, 1, 1);
        await CheckPolicy("Extension", Large with { FileExtensions = ".txt" }, false, 1);
        await CheckPolicy("ReceiveIndependent", Large with { MaximumReceiveFileBytes = 1,
            MaximumReceiveTotalFileBytes = 1 }, true, Max);

        // Raising stream limits must not turn the old byte snapshots into unbounded copies.
        // Reuse one block to declare 64 MiB + 1 without allocating the advertised length.
        await using var session = Open(Large, out var wire);
        await Next<RdpClipboardReady>(session);
        var block = new byte[MiB];
        var batch = Enumerable.Range(0, 64).Select(i => new RdpClipboardUpload($"f{i}", block))
            .Append(new RdpClipboardUpload("last", new byte[1])).ToArray();
        try { await session.OfferClipboardFilesAsync(batch); throw new Exception("Unbounded flat copy."); }
        catch (ArgumentException) { Require(wire.Sent.Count == 2, "Stream.BufferGuard.Flat"); }
        var tree = batch.Select(f => RdpClipboardTreeUpload.File(f.Name, f.Content)).ToArray();
        try { await session.OfferClipboardTreeAsync(tree); throw new Exception("Unbounded tree copy."); }
        catch (ArgumentException) { Require(wire.Sent.Count == 2, "Stream.BufferGuard.Tree"); }
    }

    private static async Task Validation()
    {
        await using var session = Open(Large, out var wire, Accepted);
        await Next<RdpClipboardReady>(session);
        using var file = new Source(1);
        async Task Reject(string label, params Upload[] entries)
        {
            try
            {
                await using var lease = await session.OfferClipboardStreamsAsync(entries);
                throw new Exception("Invalid stream selection accepted.");
            }
            catch (ArgumentException)
            {
                Require(wire.Sent.Count == 2 && file.Calls == 0 && !file.Closed && session.IsActive,
                    "Stream.Invalid." + label);
            }
        }
        await Reject("Empty");
        await Reject("Count", Enumerable.Range(0, 129).Select(i => Upload.Directory($"d{i}")).ToArray());
        await Reject("Depth", Enumerable.Range(1, 17).Select(i =>
            Upload.Directory(string.Join('\\', Enumerable.Repeat("d", i)))).ToArray());
        await Reject("Path", Upload.Directory("root"), Upload.File(@"root\" + new string('a', 255), file));
        await Reject("Parent", Upload.File(@"missing\file", file));
        await Reject("ParentCase", Upload.Directory("a"), Upload.File(@"A\file", file));
        await Reject("Conflict", Upload.Directory("a"), Upload.File("A", file));
        await Reject("Normalization", Upload.Directory("café"), Upload.File("cafe\u0301", file));
        foreach (string name in new[] { @"C:\x", @"\\server\share", @"..\a", "bad/leaf", "file:ads",
            "NUL.txt", "COM¹", "end.", "end ", "a\0hidden", "bad\ud800", "\u202eexe" })
            await Reject("Name", Upload.File(name, file));

        await Reject("DuplicateSource", Upload.File("a", file), Upload.File("b", file));
        file.Size = -1;
        await Reject("NegativeLength", Upload.File("data", file));
        file.Size = 1;
        file.Seekable = false;
        await Reject("NonSeekable", Upload.File("data", file));
        file.Seekable = true;
        file.Readable = false;
        await Reject("Unreadable", Upload.File("data", file));
        file.Readable = true;
        file.Position = 1;
        await Reject("Position", Upload.File("data", file));
        file.Position = 0;
        try
        {
            await using var lease = await session.OfferClipboardStreamsAsync([Upload.File("file", file)], new(true));
            throw new Exception("Cancelled offer advertised.");
        }
        catch (OperationCanceledException) { Require(wire.Sent.Count == 2 && file.Calls == 0, "Stream.CancelOffer"); }
        await using var valid = await session.OfferClipboardStreamsAsync([Upload.Directory("empty")]);
        Require((await Next<RdpClipboardOfferResult>(session)).Accepted, "Stream.EmptyFolderAfterRejection");
    }

    private static async Task Refused()
    {
        using var file = new Source(1);
        Upload[] entries = [Upload.File("data", file)];
        await using (var blocked = Open(Large with { Send = RdpClipboardKinds.None }, out var disabled))
        {
            await Next<RdpClipboardReady>(blocked);
            try
            {
                await using var lease = await blocked.OfferClipboardStreamsAsync(entries);
                throw new Exception("File offer bypassed send policy.");
            }
            catch (RdpException ex) when (ex.Error == RdpError.Unsupported)
            {
                Require(disabled.Sent.Count == 2 && file.CanRead && file.Calls == 0, "Stream.SendDisabled");
            }
        }
        await using var session = Open(Large, out var wire, Pdu(3, 2), Pdu(4, 0, [3, 192, 0, 0]),
            Query(1, 0, 0, 8, flags: 1), Query(2, 0, 0, 1), Formats);
        await Next<RdpClipboardReady>(session);
        await using var offer = await session.OfferClipboardStreamsAsync(entries);
        Require(!(await Next<RdpClipboardOfferResult>(session)).Accepted, "Stream.PeerRefused");
        await Next<RdpClipboardFormatsChanged>(session);
        Require(wire.Sent.Count == 7 && wire.Sent[3].AsSpan().EndsWith(Pdu(5, 2)) &&
            wire.Sent[4].AsSpan().EndsWith(Failed(1)) && wire.Sent[5].AsSpan().EndsWith(Failed(2)) &&
            file.CanRead && file.Calls == 0, "Stream.NoDataAfterRefusal");
    }

    private static async Task Requests()
    {
        using var data = new Source(Max);
        await using var session = Open(Large, out var wire,
            Query(1, 1, 0, 1), Accepted, Query(2, 0, 0, 8, flags: 1), Query(3, 0, 0, 1),
            Query(4, 1, 1L << 32, 1), Query(5, 1, 0, MiB + 1), Query(6, 1, 0, 0),
            Query(7, 1, 0, 1, clipId: 2), Query(8, 2, 0, 1), Query(9, 1, 1, 8, flags: 1),
            Query(10, 1, 0, 8, flags: 1), Barrier, Formats);
        await Next<RdpClipboardReady>(session);
        await using var lease = await session.OfferClipboardStreamsAsync(
            [Upload.Directory("root"), Upload.File(@"root\x", data)]);
        if (!(await Next<RdpClipboardOfferResult>(session)).Accepted) throw new Exception("Offer not accepted.");
        await Next<RdpClipboardFormatsChanged>(session);
        for (int id = 1; id <= 9; id++)
            Require(wire.Sent[id + 2].AsSpan().EndsWith(Failed(id)), "Stream.InvalidRequest");
        Require(wire.Sent[12].AsSpan().EndsWith(Pdu(9, 1, [10, 0, 0, 0, 255, 255, 255, 255, 0, 0, 0, 0])) &&
            data.Calls == 0 && wire.Sent.Count == 15, "Stream.SizeWithoutContent");
    }

    private static async Task Changed(Fault fault)
    {
        using var first = new Source(20000, fault);
        using var second = new Source(1);
        await using var session = Open(Large, out var wire, Accepted, Query(1, 0, 0, 20000),
            Query(2, 1, 0, 1), Barrier, Formats);
        await Next<RdpClipboardReady>(session);
        await using var lease = await session.OfferClipboardStreamsAsync(
            [Upload.File("first", first), Upload.File("second", second)]);
        await Next<RdpClipboardOfferResult>(session);
        if (fault == Fault.None) first.Size--; // changed between approval and the first request
        await Next<RdpClipboardFormatsChanged>(session);
        string name = "Stream.Source." + (fault == Fault.None ? "Shrank" : fault.ToString());
        Require(wire.Sent[3].AsSpan().EndsWith(Failed(1)) && wire.Sent[4].AsSpan().EndsWith(Failed(2)) &&
            wire.Sent.Count == 7 && second.Calls == 0, name + ".NoPartialOrSibling");
        Require((fault == Fault.None ? first.Calls == 0 : first.BytesRead > 0) &&
            first.CanRead && second.CanRead && session.IsActive && session.FailureReport == null, name + ".Ownership");
    }

    private static async Task Lifetime(bool clear)
    {
        using var file = new Source(32);
        byte[][] replies = clear ? [Accepted, Accepted, Query(1, 0, 0, 1), Formats]
            : [Accepted, Query(1, 0, 0, 1), Formats];
        await using var session = Open(Large, out var wire, replies);
        await Next<RdpClipboardReady>(session);
        var lease = await session.OfferClipboardStreamsAsync([Upload.File("data", file)]);
        await Next<RdpClipboardOfferResult>(session);
        if (clear)
        {
            await session.ClearClipboardOfferAsync();
            await Next<RdpClipboardOfferResult>(session);
        }
        else await lease.DisposeAsync();
        await Next<RdpClipboardFormatsChanged>(session);
        Require(wire.Sent[^2].AsSpan().EndsWith(Failed(1)) && wire.Sent.Count == (clear ? 6 : 5) &&
            file.Calls == 0 && file.CanRead, clear ? "Stream.Clear" : "Stream.Disposed");
        if (clear) await lease.DisposeAsync();
    }

    private static async Task Disconnect()
    {
        using var file = new Source(2);
        await using var session = Open(Large, out _, Accepted);
        await Next<RdpClipboardReady>(session);
        await using (var lease = await session.OfferClipboardStreamsAsync([Upload.File("data", file)]))
        {
            await Next<RdpClipboardOfferResult>(session);
            try { await session.ReadEventAsync(); throw new Exception("Missing disconnect."); }
            catch (RdpException ex) when (ex.Error == RdpError.Disconnected) { }
        }
        Require(session.IsClosed && file.CanRead && file.Calls == 0, "Stream.DisconnectOwnership");
    }

    internal static async Task RunAsync()
    {
        await Limits();
        await Validation();
        await Refused();
        Console.WriteLine("PASS Stream policy, hierarchy, cancellation, unsafe selections and buffered API ceilings");
        await RoundTrip(tree: false);
        await RoundTrip(tree: true);
        await Requests();
        Console.WriteLine("PASS Stream sessions transfer exact sparse ranges up to the last byte of a 4 GiB minus one file");
        foreach (var fault in Enum.GetValues<Fault>()) await Changed(fault);
        await Lifetime(clear: false);
        await Lifetime(clear: true);
        await Disconnect();
        Console.WriteLine("PASS Stream changes, early EOF, I/O failures, withdrawal and disconnect preserve caller ownership");
        Report();
    }
}
