using System.Text;

namespace SuirenSDK.RDP;

/// <summary>Display name only. Choose a separate local destination after user approval.</summary>
public sealed class RdpClipboardFile
{
    public string Name { get; }
    public long Size { get; }
    internal RdpClipboardFile(string name, long size) { Name = name; Size = size; }
}

public sealed record RdpClipboardFileList(bool Success, IReadOnlyList<RdpClipboardFile> Files) : RdpEvent
{
    /// <summary>SDK-defined rejection reason, or null on success. Never contains a file name.</summary>
    public string? FailureCode { get; internal init; }
    public override string ToString() => nameof(RdpClipboardFileList);
}

public sealed record RdpClipboardFileChunk(RdpClipboardFile File, long Offset, bool Success, ReadOnlyMemory<byte> Data) : RdpEvent
{
    /// <summary>SDK-defined rejection reason, or null on success. Never contains file data.</summary>
    public string? FailureCode { get; internal init; }
    public long BytesThrough => Offset + Data.Length;
    public bool IsLast => Success && BytesThrough == File.Size;
    public override string ToString() => nameof(RdpClipboardFileChunk);
}

public sealed partial class RdpSession
{
    /// <summary>Offer a copy of a single named buffer, never a path. The peer can request ranges until withdrawn.</summary>
    public ValueTask OfferClipboardFileAsync(string name, ReadOnlyMemory<byte> data, CancellationToken token = default) =>
        SendPreparedClipboardAsync(() => clipboard.PrepareFiles([new(name, data)], token), token,
            deferPreparation: data.Length >= RdpClipboardPolicy.MaxChunkBytes);

    /// <summary>Request metadata only. To read, pass the returned file instance to RequestClipboardFileChunkAsync.</summary>
    public ValueTask RequestClipboardFilesAsync(CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", () => clipboard.RequestData(null), token);

    public ValueTask RequestClipboardFileChunkAsync(RdpClipboardFile file, long offset, int count = 65536,
        CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", () => clipboard.RequestChunk(file, offset, count), token);

    /// <summary>Discard any pending range response. Stop requesting ranges to end a download.</summary>
    public ValueTask CancelClipboardFileRequestAsync(CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", () => { clipboard.CancelChunk(null); return []; }, token);
}

internal sealed partial class TextClipboard
{
    private readonly record struct FileEntry(string RelativePath, bool IsDirectory, long Length);
    private sealed record FileOffer(byte[]?[]? Contents, bool Tree, RdpClipboardStreamOffer? Lease = null,
        FileEntry[]? Sources = null);
    private volatile FileOffer? files;
    private RdpClipboardFile?[] descriptors = [];
    private sealed record Chunk(uint Stream, RdpClipboardFile File, long Offset, int Count);
    private Chunk? pendingChunk;
    private uint streamId;

    private static bool SafeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) || c is >= '\u202a' and <= '\u202e')) return false;
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]));
    }

    internal byte[] OfferFile(string name, ReadOnlyMemory<byte> data) => OfferFiles([new(name,data)]);

    internal byte[] OfferFiles(RdpClipboardUpload[] batch) => PrepareFiles(batch, default)();

    internal Func<byte[]> PrepareFiles(RdpClipboardUpload[] batch, CancellationToken token)
    {
        EnsureOffer();
        if (!streamFiles || !CanSend(RdpClipboardKinds.Files)) throw new RdpException(RdpError.Unsupported);
        if (batch.Length is < 1 or > RdpClipboardPolicy.MaxEntries) throw new ArgumentOutOfRangeException(nameof(batch));
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var budget = new RdpClipboardPolicy.FileBudget(options.ClipboardPolicy, sending: true, tree: false, buffered: true);
        foreach(var item in batch)
        {
            if (item is null || !SafeName(item.Name) || !names.Add(item.Name))
                throw new ArgumentException("Invalid, duplicate or disallowed file.");
            if (!budget.TryInclude(item.Name, item.Content.Length))
                throw new ArgumentOutOfRangeException(nameof(batch), "File exceeds the clipboard policy.");
        }
        return PrepareBuffers(batch.Select(f => RdpClipboardTreeUpload.File(f.Name, f.Content)).ToArray(), tree: false, token);
    }

    private Func<byte[]> PrepareBuffers(RdpClipboardTreeUpload[] batch, bool tree, CancellationToken token)
    {
        var entries = batch.Select(item => new FileEntry(item.RelativePath, item.IsDirectory, item.Content.Length)).ToArray();
        var copies = new byte[]?[batch.Length];
        for (int i = 0; i < batch.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!batch[i].IsDirectory) copies[i] = batch[i].Content.ToArray();
        }
        return () => PublishFiles(entries, new FileOffer(copies, tree));
    }

    private byte[] PublishFiles(FileEntry[] batch, FileOffer offer)
    {
        // MS-RDPECLIP 2.2.5.2.3.1. A directory occupies its own lindex, even if empty.
        var descriptor = RdpWire.Build(w =>
        {
            w.Write(batch.Length);
            foreach (var item in batch)
            {
                var bytes = Utf16.GetBytes(item.RelativePath);
                w.Write(0x44u); w.Write(new byte[32]); w.Write(item.IsDirectory ? 0x10u : 0x80u);
                w.Write(new byte[24]); w.Write(0u); w.Write(checked((uint)item.Length));
                w.Write(bytes); w.Write(new byte[520 - bytes.Length]);
            }
        });
        StartOffer();
        binary = new(FileId, Pdu(5, 1, descriptor));
        files = offer;
        if (!offer.Tree) return Advertise(FileId, "FileGroupDescriptorW");
        return Pdu(2, 0, RdpWire.Build(w =>
        {
            w.Write(FileId); w.Write(Utf16.GetBytes("FileGroupDescriptorW\0"));
            w.Write(FileContentsId); w.Write(Utf16.GetBytes("FileContents\0"));
        }));
    }

    // Parse only a complete CB_FORMAT_DATA_RESPONSE for the outstanding file list.
    // Never publish a prefix of a rejected list: lindex refers to the original order.
    private string? ParseFiles(PacketReader p, bool tree, out RdpClipboardTreeEntry[] entriesOut)
    {
        entriesOut = [];
        if (p.Remaining < 4) return "FileListLength";
        uint count = p.U32();
        if (count > RdpClipboardPolicy.MaxEntries || (tree && count == 0)) return "FileListCount";
        int length = (int)count * 592;
        int extra = p.Remaining - length;
        // Compatibility with an allocation rounded to 8 or 16 bytes. The packed
        // list uses 4 + 592*n bytes. Only accept zero fill INSIDE the declared payload.
        if (extra != 0 && (count == 0 || extra is not (4 or 12))) return "FileListLength";
        var entries = new PacketReader(p.Take(length));
        if (p.Take(extra).Span.IndexOfAnyExcept((byte)0) >= 0) return "FileListPadding";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var budget = new RdpClipboardPolicy.FileBudget(options.ClipboardPolicy, sending: false, tree);
        var validation = tree ? new TreeValidation(budget) : null;
        var result = new RdpClipboardFile?[count];
        var nodes = tree ? new RdpClipboardTreeEntry[count] : [];
        for (int i = 0; i < result.Length; i++)
        {
            uint flags = entries.U32();
            entries.Take(32);
            uint attributes = entries.U32();
            entries.Take(24);
            uint high = entries.U32(), low = entries.U32();
            var raw = entries.Take(520).Span;
            int n = 0;
            while (n < 520 && (raw[n] != 0 || raw[n + 1] != 0)) n += 2;
            bool directory = (attributes & 0x10) != 0;
            // CB_HUGE_FILE_SUPPORT_ENABLED is never advertised. Do not truncate a high word.
            if (high != 0 || (attributes & 0x400) != 0) return "FileDescriptor";
            if (directory ? !tree || low != 0 : (flags & 0x40) == 0) return "FileDescriptor";
            // In tree mode require explicit attributes. Never infer a directory from a name,
            // accept a device, or treat FILE_ATTRIBUTE_NORMAL as a composable flag.
            if (tree && ((flags & 4) == 0 || (attributes & 0x40) != 0 ||
                ((attributes & 0x80) != 0 && attributes != 0x80))) return "FileDescriptor";
            if (n == 520 || (tree && raw[n..].IndexOfAnyExcept((byte)0) >= 0)) return "FileName";
            string name;
            try { name = Utf16.GetString(raw[..n]); }
            catch (DecoderFallbackException) { return "FileName"; }
            if (validation != null)
            {
                string? failure = validation.Add(name, directory, low, out string leaf);
                if (failure != null) return failure;
                if (!directory) result[i] = new(leaf, low);
                nodes[i] = new(name, result[i]);
                continue;
            }
            if (!SafeName(name) || !names.Add(name)) return "FileName";
            if (!budget.TryInclude(name, low)) return "FilePolicy";
            result[i] = new(name, low);
        }
        entriesOut = nodes;
        descriptors = result;
        return null;
    }

    private byte[][] ServeFile(PacketReader p, out Func<ValueTask<byte[]>>? deferred)
    {
        deferred = null;
        uint id = p.U32(), index = p.U32(), flags = p.U32(), offset = p.U32(), high = p.U32(), size = p.U32();
        uint clipDataId = p.Remaining == 4 ? p.U32() : 0;
        p.End();
        var snapshot = files;
        byte[][] Reject() => [FileReply(id, false, 0)];
        bool query = flags == 1 && size == 8 && offset == 0;
        if (awaitingAcceptance || snapshot is null || high != 0 || (snapshot.Tree && clipDataId != 0) ||
            (!query && (flags != 2 || size is 0 or > RdpClipboardPolicy.MaxChunkBytes))) return Reject();

        if (snapshot.Lease is { } lease && snapshot.Sources is { } entries)
        {
            if (lease.Revoked || index >= entries.Length || entries[index].IsDirectory) return Reject();
            long length = entries[index].Length;
            if (offset > length) return Reject();
            // Subtract in Int64 before narrowing the final, bounded range. No high-word truncation.
            int count = query ? 0 : (int)Math.Min(size, length - offset);
            deferred = () => StreamReplyAsync(lease, (int)index, length, id, offset, count, query);
            return [];
        }

        if (snapshot.Contents is not { } data || index >= data.Length || data[index] is not { } bytes ||
            offset > bytes.Length) return Reject();
        if (query)
        {
            var response = FileReply(id, true, 8);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(12), bytes.Length);
            return [response];
        }
        int take = Math.Min((int)size, bytes.Length - (int)offset);
        var reply = FileReply(id, true, take);
        bytes.AsSpan((int)offset, take).CopyTo(reply.AsSpan(12));
        return [reply];
    }

    internal byte[] RequestChunk(RdpClipboardFile descriptor, long offset, int count)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        EnsureOffer();
        int index = Array.IndexOf(descriptors, descriptor);
        if (index < 0 || !streamFiles) throw new InvalidOperationException("Stale clipboard file.");
        if (count is < 1 or > RdpClipboardPolicy.MaxChunkBytes) throw new ArgumentOutOfRangeException(nameof(count));
        if (offset < 0 || offset >= descriptor.Size) throw new ArgumentOutOfRangeException(nameof(offset));
        int requested = (int)Math.Min(count, descriptor.Size - offset);
        if (streamId == uint.MaxValue) throw new InvalidOperationException("No stream identifiers available.");
        pendingChunk = new(++streamId, descriptor, offset, requested);
        return Pdu(8, 0, RdpWire.Build(w =>
        {
            w.Write(streamId); w.Write(index); w.Write(2u); w.Write(offset); w.Write(requested);
        }));
    }

    internal void CancelChunk(Queue<RdpEvent>? events)
    {
        var request = pendingChunk;
        if (request is null) return;
        pendingChunk = null;
        events?.Enqueue(new RdpClipboardFileChunk(request.File, request.Offset, false, default)
            { FailureCode = "OfferChanged" });
    }

    private void ReceiveChunk(PacketReader p, bool ok, Queue<RdpEvent> events)
    {
        uint id = p.U32();
        if (id == 0 || id > streamId) throw new InvalidDataException("Unexpected clipboard stream ID.");
        if (pendingChunk is not { } request || request.Stream != id) return; // cancelled or stale
        // A complete response for the pending stream is consumed exactly once.
        // Bad ranges cannot advance the download or expose partial content.
        pendingChunk = null;
        string? failure = !ok ? "RemoteRejected" : p.Remaining == 0 ? "EmptyRange" :
            p.Remaining > request.Count ? "RangeLength" : null;
        events.Enqueue(new RdpClipboardFileChunk(request.File, request.Offset, failure == null,
            failure == null ? p.Take(p.Remaining) : default) { FailureCode = failure });
    }
}
