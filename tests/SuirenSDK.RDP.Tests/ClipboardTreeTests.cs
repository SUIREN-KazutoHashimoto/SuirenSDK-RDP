using System.Security.Cryptography;
using System.Text;
using SuirenSDK.RDP;
using static ClipboardAssertions;
using Upload = SuirenSDK.RDP.RdpClipboardTreeUpload;

internal static class ClipboardTreeTests
{
    // Keep the legacy suite summaries separate from the individual assertions.
    private static void Summary(string name) => Console.WriteLine("PASS " + name);

    private static readonly RdpClientOptions Enabled = new() { EnableClipboardFiles = true };
    private static readonly byte[] Accepted = Pdu(3, 1);
    private static readonly byte[] Formats = Pdu(2, 0, [3, 192, 0, 0, .. Encoding.Unicode.GetBytes("FileGroupDescriptorW\0"),
        4, 192, 0, 0, .. Encoding.Unicode.GetBytes("FileContents\0")]);
    private static readonly byte[] GetList = Pdu(4, 0, [3, 192, 0, 0]);

    private static byte[] Pdu(int type, int flags = 0, params byte[] data) => RdpWire.Build(w =>
    {
        w.U16(type); w.U16(flags); w.Write(data.Length); w.Write(data);
    });

    // Independent FILEDESCRIPTORW fixture. Write code units verbatim, including malformed surrogates.
    private sealed record Item(string Path, uint Size = 0, uint Attributes = 0x80, uint Flags = 0x44, uint High = 0);
    private static Item Dir(string path) => new(path, Attributes: 0x10);
    private static byte[] Listing(params Item[] items) => Pdu(5, 1, RdpWire.Build(w =>
    {
        w.Write(items.Length);
        foreach (var item in items)
        {
            w.Write(item.Flags); w.Write(new byte[32]); w.Write(item.Attributes); w.Write(new byte[24]);
            w.Write(item.High); w.Write(item.Size);
            foreach (char c in item.Path.PadRight(260, '\0')) w.Write((ushort)c);
        }
    }));

    private static byte[] Query(int id, int index, int flags, uint offset = 0, int size = 8, int? clipId = null) =>
        Pdu(8, 0, RdpWire.Build(w =>
        {
            w.Write(id); w.Write(index); w.Write(flags); w.Write(offset); w.Write(0); w.Write(size);
            if (clipId.HasValue) w.Write(clipId.Value);
        }));

    private static byte[] Reply(int id, params byte[] bytes) => Pdu(9, bytes.Length == 0 ? 2 : 1,
        RdpWire.Build(w => { w.Write(id); w.Write(bytes); }));

    private static RdpSession Open(RdpClientOptions options, out ScriptedStream stream, params byte[][] messages)
    {
        byte[][] start = [Pdu(7, 0, [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 14, 0, 0, 0]), Pdu(1), Accepted];
        using var wire = new MemoryStream();
        foreach (var data in start.Concat(messages))
        for (int i = 0; i < data.Length; i += 1600)
        {
            int end = Math.Min(data.Length, i + 1600);
            int flags = 0x10 | (i == 0 ? 1 : 0) | (end == data.Length ? 2 : 0);
            wire.Write(ChannelTests.Indication(1008, data[i..end], flags, data.Length));
        }
        stream = new ScriptedStream(wire.ToArray());
        var mcs = new McsConnection(stream, 1010, 1007) { Channels = new Dictionary<string, int> { ["cliprdr"] = 1008 } };
        return new(new(mcs, 1, 1002, new(800, 600, 16)), new(mcs), options: options);
    }

    // Skip the handshake. Count one assertion per substantive PDU, even if fragmented.
    // Null categories still verify acknowledgements and previously checked prefixes.
    private static void Sent(ScriptedStream wire, params (byte[] Data, string? Category)[] expected)
    {
        int packet = 2;
        foreach (var (data, category) in expected)
        {
            bool matched = true;
            for (int i = 0; i < data.Length; i += 1600)
            {
                int n = Math.Min(1600, data.Length - i);
                matched &= packet < wire.Sent.Count && wire.Sent[packet].AsSpan().EndsWith(data.AsSpan(i, n));
                packet++;
            }
            if (category != null) Require(matched, category);
            else if (!matched) throw new Exception($"Unexpected clipboard packet {packet - 1}.");
        }
        if (packet != wire.Sent.Count) throw new Exception("Unsolicited clipboard traffic.");
    }

    private static async Task<T> Next<T>(RdpSession session) where T : RdpEvent =>
        await session.ReadEventAsync() as T ?? throw new Exception($"Expected {typeof(T).Name}.");

    private static async Task Throws<T>(string category, Func<ValueTask> action) where T : Exception
    {
        bool caught = false;
        try { await action(); }
        catch (T) { caught = true; }
        Require(caught, category);
    }

    private static async Task Start(RdpSession session)
    {
        await Next<RdpClipboardReady>(session);
        if (!(await Next<RdpClipboardFormatsChanged>(session)).HasFiles) throw new Exception("Missing file offer.");
    }

    private static async Task<RdpClipboardTreeList> Request(RdpSession session)
    {
        await session.RequestClipboardTreeAsync();
        return await Next<RdpClipboardTreeList>(session);
    }

    private static readonly Item[] Mixed = [Dir("資料😀"), Dir(@"資料😀\空"), new(@"資料😀\同名.txt", 1),
        Dir("別"), new(@"別\同名.txt", 3), new("empty.txt"), new("top.txt", 2)];

    private static async Task Send()
    {
        await using var session = Open(Enabled, out var wire, Query(1, 4, 2), Accepted, GetList,
            Query(2, 0, 1), Query(3, 1, 2), Query(4, 4, 1), Query(5, 4, 2, 1), Query(6, 2, 2),
            Query(7, 4, 2, clipId: 7), Query(8, 4, 2, size: 1048577), Query(9, 7, 1),
            Formats, Query(10, 4, 2), Formats);
        await Next<RdpClipboardReady>(session);
        byte[] bytes = [10, 20, 30];
        Upload[] batch = [Upload.Directory("資料😀"), Upload.Directory(@"資料😀\空"),
            Upload.File(@"資料😀\同名.txt", new byte[] { 7 }), Upload.Directory("別"),
            Upload.File(@"別\同名.txt", bytes), Upload.File("empty.txt", default), Upload.File("top.txt", new byte[2])];
        await Throws<OperationCanceledException>("Tree.Send.Cancel", () => session.OfferClipboardTreeAsync(batch, new(true)));
        await session.OfferClipboardTreeAsync(batch);
        bytes[1] = 99;
        batch[4] = Upload.Directory("changed");
        Sent(wire, (Formats, "Tree.Send.Advertisement"));
        Require((await Next<RdpClipboardOfferResult>(session)).Accepted, "Tree.Send.Accepted");
        await Next<RdpClipboardFormatsChanged>(session);
        await Next<RdpClipboardFormatsChanged>(session);
        Sent(wire, (Formats, null), (Reply(1), "Tree.Send.BeforeAcceptance"), (Listing(Mixed), "Tree.Send.Descriptors"),
            (Reply(2), "Tree.Send.DirectorySize"), (Reply(3), "Tree.Send.DirectoryRange"),
            (Reply(4, 3, 0, 0, 0, 0, 0, 0, 0), "Tree.Send.FileSize"), (Reply(5, 20, 30), "Tree.Send.Snapshot"),
            (Reply(6, 7), "Tree.Send.Lindex"), (Reply(7), "Tree.Send.LockedId"), (Reply(8), "Tree.Send.ChunkLimit"),
            (Reply(9), "Tree.Send.InvalidIndex"), (Accepted, null), (Reply(10), "Tree.Send.Revoked"), (Accepted, null));
        Require(!batch[2].ToString()!.Contains("同名"), "Tree.Send.Redaction");
        Summary("Tree offer snapshots bytes, preserves lindex and refuses directory, locked, oversized and revoked requests");
    }

    private static async Task SelectedStreams()
    {
        await using var session = Open(Enabled, out var wire, Accepted, GetList, Query(1, 2, 2), Formats);
        await Next<RdpClipboardReady>(session);
        using var empty = new MemoryStream();
        using var file = new MemoryStream([7, 8, 9]);
        (string RelativePath, Stream? File)[] selection = [("選択", null), (@"選択\empty", empty), (@"選択\data", file)];
        await Throws<OperationCanceledException>("Tree.SelectedStreams.Cancel",
            () => new ValueTask(ClipboardSelection.OfferApprovedAsync(session, selection, new(true))));
        Require(file.Position == 0, "Tree.SelectedStreams.CancelWithoutReading");
        file.Position = 1;
        await Throws<ArgumentException>("Tree.SelectedStreams.Position",
            () => new ValueTask(ClipboardSelection.OfferApprovedAsync(session, selection)));
        Sent(wire);
        file.Position = 0;
        await ClipboardSelection.OfferApprovedAsync(session, selection);
        Require((await Next<RdpClipboardOfferResult>(session)).Accepted, "Tree.SelectedStreams.Accepted");
        file.Position = 0;
        file.WriteByte(99);
        await Next<RdpClipboardFormatsChanged>(session);
        Sent(wire, (Formats, null),
            (Listing(Dir("選択"), new Item(@"選択\empty"), new Item(@"選択\data", 3)), "Tree.SelectedStreams.Descriptors"),
            (Reply(1, 7, 8, 9), "Tree.SelectedStreams.Snapshot"), (Accepted, null));
        Require(empty.CanRead && file.CanRead, "Tree.SelectedStreams.Ownership");
        Summary("Approved stream sample respects cancellation, borrows streams and snapshots exact bytes");
    }

    private static async Task Receive()
    {
        var data = Listing(Mixed);
        await using var session = Open(Enabled, out var wire, Formats, data, Reply(1, 99), Reply(2, 20, 30),
            Reply(3, 7), Formats, Reply(4, 99), Formats, data, data, Listing(new Item("flat.txt", 3)));
        await Start(session);
        Sent(wire, (Accepted, null));
        await Throws<OperationCanceledException>("Tree.Receive.Cancel", () => session.RequestClipboardTreeAsync(new(true)));
        await session.RequestClipboardTreeAsync();
        await Throws<InvalidOperationException>("Tree.Receive.OverlappingFlatRequest", () => session.RequestClipboardFilesAsync());
        var list = await Next<RdpClipboardTreeList>(session);
        Sent(wire, (Accepted, null), (GetList, "Tree.Receive.MetadataOnly"));
        var entries = list.Entries;
        Require(list.Success && list.FailureCode == null, "Tree.Receive.Success");
        Require(entries.Select(e => e.RelativePath).SequenceEqual(Mixed.Select(i => i.Path)), "Tree.Receive.UnicodeOrder");
        Require(!list.ToString().Contains("資料"), "Tree.Receive.Redaction");
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            string display = entry.ToString()!;
            Require(entry.RelativePath.Split('\\').All(part => !display.Contains(part)), "Tree.Receive.EntryRedaction");
            if (Mixed[i].Attributes == 0x10)
                Require(entry.IsDirectory && entry.File == null, i == 1 ? "Tree.Receive.EmptyDirectory" : "Tree.Receive.RootDirectory");
            else
                Require(!entry.IsDirectory && entry.File is { } f && f.Name == entry.RelativePath.Split('\\')[^1] &&
                    f.Size == Mixed[i].Size, "Tree.Receive.FileMetadata");
        }
        var first = entries[2].File!;
        var second = entries[4].File!;
        using var empty = new RdpClipboardDownload(entries[5].File!, Stream.Null);
        await Throws<ArgumentOutOfRangeException>("Tree.Receive.ChunkLimit", () => session.RequestClipboardFileChunkAsync(second, 0, 1048577));
        await session.RequestClipboardFileChunkAsync(first, 0);
        await session.CancelClipboardFileRequestAsync();
        await session.RequestClipboardFileChunkAsync(second, 1);
        var chunk = await Next<RdpClipboardFileChunk>(session);
        await session.RequestClipboardFileChunkAsync(first, 0);
        var other = await Next<RdpClipboardFileChunk>(session);
        Sent(wire, (Accepted, null), (GetList, null), (Query(1, 2, 2, 0, 1), "Tree.Receive.Lindex"),
            (Query(2, 4, 2, 1, 2), "Tree.Receive.Lindex"), (Query(3, 2, 2, 0, 1), "Tree.Receive.Retry"));
        Require(empty.Complete, "Tree.Receive.EmptyFile");
        Require(chunk.IsLast && chunk.File == second && chunk.Data.Span.SequenceEqual(new byte[] { 20, 30 }),
            "Tree.Receive.CancelledReplyIgnored");
        Require(first.Name == second.Name && first != second && other.IsLast && other.File == first &&
            other.Data.Span.SequenceEqual(new byte[] { 7 }), "Tree.Receive.EqualLeafNames");
        Summary("Explicit tree metadata, Unicode, empty directories and files, equal leaf names and cancelled range isolation");

        await session.RequestClipboardFileChunkAsync(second, 0);
        var changed = await Next<RdpClipboardFileChunk>(session);
        await Next<RdpClipboardFormatsChanged>(session);
        await Throws<InvalidOperationException>("Tree.Receive.StaleHandle", () => session.RequestClipboardFileChunkAsync(first, 0));
        await session.RequestClipboardTreeAsync();
        await Next<RdpClipboardFormatsChanged>(session);
        var stale = await Next<RdpClipboardTreeList>(session);
        await session.RequestClipboardFilesAsync();
        var flat = await Next<RdpClipboardFileList>(session);
        await Throws<ArgumentException>("Tree.Receive.FlatRejectOffer", () => session.OfferClipboardFileAsync(@"別\同名.txt", default));
        await session.RequestClipboardFilesAsync();
        var regular = await Next<RdpClipboardFileList>(session);
        Require(changed is { Success: false, FailureCode: "OfferChanged", Data.IsEmpty: true }, "Tree.Receive.RevokedRange");
        Require(stale is { Success: false, FailureCode: "OfferChanged", Entries.Count: 0 }, "Tree.Receive.RevokedList");
        Require(flat is { Success: false, Files.Count: 0 }, "Tree.Receive.FlatRejectTree");
        Require(regular.Success && session.IsActive && regular.Files.Single() is { Name: "flat.txt", Size: 3 },
            "Tree.Receive.FlatRecovery");
        Summary("Ownership changes invalidate pending lists, ranges and handles. Flat requests recover after rejecting trees");
    }

    private static async Task Interrupted()
    {
        var list = Listing(Dir("root"), new Item(@"root\part.bin", 3));
        using var output = new MemoryStream();
        RdpClipboardFile original;
        await using (var session = Open(Enabled, out _, Formats, list, Reply(1, 1, 2)))
        {
            await Start(session);
            original = (await Request(session)).Entries[1].File!;
            using var partial = new RdpClipboardDownload(original, output);
            await partial.RequestNextAsync(session, 2);
            await partial.AppendAsync(await Next<RdpClipboardFileChunk>(session));
            await partial.RequestNextAsync(session);
            try { await session.ReadEventAsync(); throw new Exception("Missing disconnect."); }
            catch (RdpException ex) { Require(ex.Error == RdpError.Disconnected && !session.IsActive, "Tree.Interrupted.Disconnect"); }
            Require(!partial.Complete && partial.BytesWritten == 2 && output.Length == 2, "Tree.Interrupted.Partial");
            Summary("Mid-transfer EOF leaves caller-owned tree output incomplete");
        }
        string hash = Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 }));
        foreach (bool valid in new[] { false, true })
        {
            await using var session = Open(Enabled, out var wire, Formats, list, Reply(1, 3));
            await Start(session);
            var current = (await Request(session)).Entries[1].File!;
            string scenario = valid ? "Tree.Interrupted.Resume" : "Tree.Interrupted.CorruptPrefix";
            await Throws<InvalidOperationException>(scenario + ".StaleHandle", () => session.RequestClipboardFileChunkAsync(original, 2));
            using var prefix = new MemoryStream();
            prefix.Write(output.ToArray());
            if (!valid) prefix.GetBuffer()[0] = 99;
            using var resumed = await RdpClipboardDownload.ResumeAsync(current, prefix, hash);
            await resumed.RequestNextAsync(session);
            Sent(wire, (Accepted, null), (GetList, null), (Query(1, 1, 2, 2, 1), scenario + ".Offset"));
            var last = await Next<RdpClipboardFileChunk>(session);
            if (valid) await resumed.AppendAsync(last);
            else await Throws<InvalidDataException>(scenario + ".HashMismatch", () => resumed.AppendAsync(last));
            Require(prefix.CanWrite, scenario + ".Ownership");
            Require(resumed.Complete == valid && resumed.Sha256 == (valid ? hash : null), scenario + ".Completion");
            Summary($"Fresh tree handle and explicit partial resume verify the entire file, valid prefix={valid}");
        }
    }

    private static Upload[] Batch(Item[] items) => items.Select(i => i.Attributes == 0x10
        ? Upload.Directory(i.Path) : Upload.File(i.Path, new byte[i.Size])).ToArray();

    private sealed record Invalid(string Category, Item[] Items, string Code = "FileName");

    private static async Task Reject(string test, RdpClientOptions options, List<Invalid> invalid,
        params (string Category, byte[] Message, string Code)[] wireOnly)
    {
        // A send rejection and the corresponding receive rejection exercise distinct code paths.
        // Wire-only faults have no public upload equivalent. Each rejected response must be atomic.
        var cases = invalid.Select(i => (i.Category, Message: Listing(i.Items), i.Code)).Concat(wireOnly).ToArray();
        await using var session = Open(options, out var wire,
            [Formats, .. cases.Select(c => c.Message), Listing(Dir("ok") with { Flags = 4 })]);
        await Start(session);
        foreach (var item in invalid)
            await Throws<ArgumentException>($"{test}.Reject.Send.{item.Category}",
                () => session.OfferClipboardTreeAsync(Batch(item.Items)));
        Sent(wire, (Accepted, null));
        foreach (var (category, _, code) in cases)
        {
            var result = await Request(session);
            Require(!result.Success && result.Entries.Count == 0 && result.FailureCode == code &&
                !result.ToString().Contains("private"), $"{test}.Reject.Receive.{category}");
        }
        var next = await Request(session);
        Require(session.IsActive && session.FailureReport == null && next.Success && next.Entries.Single().IsDirectory,
            test + ".DirectoryOnlyRecovery");
    }

    private static async Task Boundaries()
    {
        var deep = Enumerable.Range(1, 16).Select(n => Dir(string.Join('\\', Enumerable.Repeat("節", n)))).ToArray();
        string leaf = new('月', 255);
        Item[] full = [.. deep, Dir("abc"), new(@"abc\" + leaf), .. Enumerable.Range(0, 110).Select(i => new Item($"f{i}"))];
        List<Invalid> bad =
        [
            new("EmptyList", [], "FileListCount"),
            new("UnicodeNormalization", [new("café"), new("cafe\u0301")]),
            new("DuplicateCase", [new("private"), new("PRIVATE")]),
            new("FileDirectoryConflict", [Dir("private"), new("private")]),
            new("DuplicateCase", [Dir("private"), Dir("PRIVATE")]),
            new("MissingParent", [new(@"private\leaf")]),
            new("ParentOrder", [new(@"private\leaf"), Dir("private")]),
            new("FileAsParent", [new("private"), new(@"private\leaf")]),
            new("ParentCase", [Dir("private"), new(@"PRIVATE\leaf")]),
            new("DuplicateCase", [Dir("private"), new(@"private\a"), new(@"private\A")]),
            new("Depth", [.. deep, new(deep[^1].Path + @"\x")]),
            new("Count", [.. full, new("extra")], "FileListCount"),
            new("ComponentLength", [new(leaf + "x")]),
            new("PathLength", [Dir("abcd"), new(@"abcd\" + leaf)])
        ];
        void Names(string category, params string[] names)
        {
            foreach (string name in names)
            {
                bad.Add(new(category, [Dir(name)]));
                bad.Add(new(category, [Dir("private"), new(@"private\" + name)]));
            }
        }
        Names("EmptyComponent", "", @"private\\x");
        Names("Traversal", ".", "..", @"private\..\escape", @"private\.");
        Names("Absolute", @"\root", @"\\server\share", @"\\?\C:\test", @"C:\test", "/etc");
        Names("DriveRelative", "C:file");
        Names("Separator", "a/b");
        Names("ADS", "file:stream");
        Names("TrailingDotSpace", "folder.", "trailing ");
        Names("ReservedDevice", "aux.dat", "NUL", "com¹.log", "LPT²", "CONIN$", "conout$.txt");
        Names("UnicodeBidi", "a\u202eb", "a\u2068b");
        Names("EmbeddedNul", "a\0hidden");
        Names("InvalidUtf16", "a\ud800");
        await Reject("Tree.Boundaries", Enabled, bad,
            ("RemoteFailure", Pdu(5, 2), "RemoteRejected"),
            ("TruncatedList", Pdu(5, 1, [1, 0, 0, 0]), "FileListLength"),
            ("ReparseFile", Listing(new Item("private", Attributes: 0x400)), "FileDescriptor"),
            ("ReparseDirectory", Listing(new Item("private", Attributes: 0x410)), "FileDescriptor"),
            ("DeviceAttribute", Listing(new Item("private", Attributes: 0x40)), "FileDescriptor"),
            ("ConflictingAttributes", Listing(new Item("private", Attributes: 0x90)), "FileDescriptor"),
            ("MissingAttributes", Listing(Dir("private") with { Flags = 0x40 }), "FileDescriptor"),
            ("MissingAttributes", Listing(new Item("private", Flags: 0x40)), "FileDescriptor"),
            ("MissingFileSize", Listing(new Item("private", Flags: 4)), "FileDescriptor"),
            ("DirectorySize", Listing(Dir("private") with { Size = 1 }), "FileDescriptor"),
            ("HighSizeWord", Listing(new Item("private", High: 1)), "FileDescriptor"),
            ("TotalBytes", Listing(new Item("large", uint.MaxValue), new Item("private", 1)), "FilePolicy"));
        Summary("Both directions reject traversal, Windows aliases, ADS, case conflicts, invalid parents, UTF-16 and overflows");

        await using var session = Open(Enabled, out var wire, Formats, Listing(full), Listing(new Item("large", uint.MaxValue)),
            Reply(1, 42), Accepted, Accepted);
        await Start(session);
        var limit = await Request(session);
        var max = (await Request(session)).Entries.Single().File!;
        await session.RequestClipboardFileChunkAsync(max, uint.MaxValue - 1, 1048576);
        var tail = await Next<RdpClipboardFileChunk>(session);
        Sent(wire, (Accepted, null), (GetList, null), (GetList, null),
            (Query(1, 0, 2, uint.MaxValue - 1, 1), "Tree.Boundaries.LastByteRequest"));
        await session.OfferClipboardTreeAsync(Batch(full));
        Require((await Next<RdpClipboardOfferResult>(session)).Accepted, "Tree.Boundaries.SendFullTree");
        var large = Upload.File("large", new byte[16 * 1024 * 1024]);
        await Throws<ArgumentException>("Tree.Boundaries.Reject.Send.TotalBytes",
            () => session.OfferClipboardTreeAsync([large, Upload.File("extra", new byte[1])]));
        await session.OfferClipboardTreeAsync([large]);
        Require((await Next<RdpClipboardOfferResult>(session)).Accepted, "Tree.Boundaries.Send16MiB");
        Require(limit.Success && limit.Entries.Count == 128, "Tree.Boundaries.ReceiveCount");
        Require(limit.Entries[15].RelativePath == deep[^1].Path, "Tree.Boundaries.ReceiveDepth");
        Require(limit.Entries[17].RelativePath.Length == 259, "Tree.Boundaries.ReceivePathLength");
        Require(max.Size == uint.MaxValue && tail.IsLast, "Tree.Boundaries.ReceiveTotalBytes");
        Summary("Tree limits accept 16 levels, 259 UTF-16 units, 128 entries, 16 MiB upload and uint-sized download");
    }

    private static async Task Policy()
    {
        // Registered IDs are peer-local. FileContents can precede FileGroupDescriptorW.
        var remote = Pdu(2, 0, [20, 210, 0, 0, .. Encoding.Unicode.GetBytes("FileContents\0"),
            22, 210, 0, 0, .. Encoding.Unicode.GetBytes("FileGroupDescriptorW\0")]);
        var text = new RdpClientOptions { EnableClipboardText = true };
        var inbound = Enabled with { ClipboardPolicy = new() { Send = RdpClipboardKinds.None } };
        var outbound = Enabled with { ClipboardPolicy = new() { Receive = RdpClipboardKinds.None } };
        foreach (var (options, send, receive) in new[] { (text, false, false), (inbound, false, true), (outbound, true, false) })
        {
            await using var session = Open(options, out var wire, remote, send ? Accepted : Listing(Dir("remote")));
            await Next<RdpClipboardReady>(session);
            string mode = send ? "Tree.Policy.SendOnly" : receive ? "Tree.Policy.ReceiveOnly" : "Tree.Policy.TextOnly";
            Require((await Next<RdpClipboardFormatsChanged>(session)).HasFiles == receive, mode + ".Notice");
            if (receive) Require((await Request(session)).Success, mode + ".Request");
            else await Throws<InvalidOperationException>(mode + ".Request", () => session.RequestClipboardTreeAsync());
            if (send)
            {
                await session.OfferClipboardTreeAsync([Upload.Directory("dir")]);
                Require((await Next<RdpClipboardOfferResult>(session)).Accepted, mode + ".Offer");
            }
            else
            {
                try { await session.OfferClipboardTreeAsync([Upload.Directory("dir")]); throw new Exception("Unexpected offer."); }
                catch (RdpException ex) { Require(ex.Error == RdpError.Unsupported, mode + ".Offer"); }
            }
            if (send) Sent(wire, (Accepted, null), (Formats, mode + ".Advertisement"));
            else if (receive) Sent(wire, (Accepted, null), (Pdu(4, 0, [22, 210, 0, 0]), mode + ".PeerFormatId"));
            else Sent(wire, (Accepted, null));
        }
        var optionsWithPolicy = Enabled with
        {
            ClipboardPolicy = new() { FileExtensions = ".txt", MaximumFileBytes = 3, MaximumTreeBytes = 4 }
        };
        foreach (long n in new[] { -1L, uint.MaxValue + 1L })
        {
            bool rejected = false;
            try { (Enabled with { ClipboardPolicy = new() { MaximumTreeBytes = n } }).Validate(); }
            catch (ArgumentException) { rejected = true; }
            Require(rejected, "Tree.Policy.InvalidLimit");
        }
        await Reject("Tree.Policy", optionsWithPolicy, [
            new("Extension", [Dir("private"), new(@"private\x.txt.exe")], "FilePolicy"),
            new("FileBytes", [Dir("private"), new(@"private\x.txt", 4)], "FilePolicy"),
            new("TotalBytes", [Dir("private"), new(@"private\x.txt", 3), new("y.txt", 2)], "FilePolicy")]);
        Item[] allowed = [Dir("dir"), new(@"dir\x.TXT", 3), new("y.txt", 1)];
        await using var active = Open(optionsWithPolicy, out _, Formats, Listing(allowed), Accepted);
        await Start(active);
        var list = await Request(active);
        await active.OfferClipboardTreeAsync(Batch(allowed));
        Require(!new RdpClientOptions().EnableClipboardFiles, "Tree.Policy.DefaultDisabled");
        Require(list.Success, "Tree.Policy.ReceiveAtLimit");
        Require((await Next<RdpClipboardOfferResult>(active)).Accepted, "Tree.Policy.SendAtLimit");
        Summary("Clipboard file opt-in, directional permissions, extensions, per-file and aggregate policy apply to trees");
    }

    internal static async Task RunAsync()
    {
        await Send();
        await SelectedStreams();
        await Receive();
        await Interrupted();
        await Boundaries();
        await Policy();
        ClipboardAssertions.Report();
    }
}
