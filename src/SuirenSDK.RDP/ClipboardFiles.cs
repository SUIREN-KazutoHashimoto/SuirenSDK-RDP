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
    public override string ToString() => nameof(RdpClipboardFileList);
}

public sealed record RdpClipboardFileChunk(RdpClipboardFile File, long Offset, bool Success, ReadOnlyMemory<byte> Data) : RdpEvent
{
    public long BytesThrough => Offset + Data.Length;
    public bool IsLast => Success && BytesThrough == File.Size;
    public override string ToString() => nameof(RdpClipboardFileChunk);
}

public sealed partial class RdpSession
{
    /// <summary>Offer a copy of a single named buffer, never a path. The peer can request ranges until withdrawn.</summary>
    public ValueTask OfferClipboardFileAsync(string name, ReadOnlyMemory<byte> data, CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", () => clipboard.OfferFile(name, data), token);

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
    private const int MaxOffer = 16 * 1024 * 1024, MaxChunk = 1024 * 1024;
    private volatile byte[][]? files;
    private RdpClipboardFile[] descriptors = [];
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

    internal byte[] OfferFiles(RdpClipboardUpload[] batch)
    {
        EnsureOffer();
        if (!streamFiles || !CanSend(RdpClipboardKinds.Files)) throw new RdpException(RdpError.Unsupported);
        if (batch.Length is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(batch));
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int total=0;
        foreach(var item in batch)
        {
            if (item is null || !SafeName(item.Name) || !names.Add(item.Name) ||
                !options.ClipboardPolicy.Allows(item.Name,item.Content.Length))
                throw new ArgumentException("Invalid, duplicate or disallowed file.");
            if (item.Content.Length>MaxOffer-total) throw new ArgumentOutOfRangeException(nameof(batch));
            total+=item.Content.Length;
        }
        var descriptor=RdpWire.Build(w=>
        {
            w.Write(batch.Length);
            foreach(var item in batch)
            {
                var bytes=Utf16.GetBytes(item.Name);
                w.Write(0x44u); w.Write(new byte[32]); w.Write(0x80u); w.Write(new byte[24]);
                w.Write(0u); w.Write(item.Content.Length);
                w.Write(bytes); w.Write(new byte[520-bytes.Length]);
            }
        });
        var copies=batch.Select(f=>f.Content.ToArray()).ToArray();
        StartOffer();
        binary=new(FileId,descriptor);
        files=copies;
        return Advertise(FileId,"FileGroupDescriptorW");
    }

    private static RdpClipboardFile[] ParseFiles(PacketReader p)
    {
        uint count = p.U32();
        if (count > 128 || p.Remaining != count * 592) throw new InvalidDataException("Invalid clipboard file list.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new RdpClipboardFile[count];
        for (int i = 0; i < count; i++)
        {
            uint flags = p.U32();
            p.Take(32);
            uint attributes = p.U32();
            p.Take(24);
            uint high = p.U32(), low = p.U32();
            var raw = p.Take(520).Span;
            int n = 0;
            while (n < 520 && (raw[n] != 0 || raw[n + 1] != 0)) n += 2;
            if ((flags & 0x40) == 0 || (attributes & 0x410) != 0 || high != 0 || n == 520)
                throw new RdpUnsupportedException("Only regular named files under 4 GiB with a known size are supported.");
            string name;
            try { name = Utf16.GetString(raw[..n]); }
            catch (DecoderFallbackException) { throw new InvalidDataException("Invalid file name."); }
            if (!SafeName(name) || !names.Add(name)) throw new InvalidDataException("Invalid file name.");
            result[i] = new(name, low);
        }
        return result;
    }

    private byte[] ServeFile(PacketReader p)
    {
        uint id = p.U32(), index = p.U32(), flags = p.U32(), offset = p.U32(), high = p.U32(), size = p.U32();
        if (p.Remaining == 4) p.U32(); // optional clipDataId is ignored without locking
        p.End();
        var snapshot = files;
        var data = snapshot != null && index < snapshot.Length ? snapshot[index] : null;
        byte[] Reply(bool accepted, ReadOnlyMemory<byte> bytes) =>
            Pdu(9, accepted ? 1 : 2, RdpWire.Build(w => { w.Write(id); w.Write(bytes.Span); }));
        if (awaitingAcceptance || data is null || high != 0) return Reply(false, default);
        if (flags == 1 && size == 8 && offset == 0) return Reply(true, RdpWire.Build(w => w.Write((long)data.Length)));
        if (flags != 2 || size is 0 or > MaxChunk || offset > data.Length) return Reply(false, default);
        return Reply(true, data.AsMemory((int)offset, Math.Min((int)size, data.Length - (int)offset)));
    }

    internal byte[] RequestChunk(RdpClipboardFile descriptor, long offset, int count)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        EnsureOffer();
        int index = Array.IndexOf(descriptors, descriptor);
        if (index < 0 || !streamFiles) throw new InvalidOperationException("Stale clipboard file.");
        if (count is < 1 or > MaxChunk) throw new ArgumentOutOfRangeException(nameof(count));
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
        events?.Enqueue(new RdpClipboardFileChunk(request.File, request.Offset, false, default));
    }

    private void ReceiveChunk(PacketReader p, bool ok, Queue<RdpEvent> events)
    {
        uint id = p.U32();
        if (id == 0 || id > streamId) throw new InvalidDataException("Unexpected clipboard stream ID.");
        if (pendingChunk is not { } request || request.Stream != id) return; // cancelled or stale
        if (ok && (p.Remaining == 0 || p.Remaining > request.Count))
            throw new InvalidDataException("Invalid clipboard range response.");
        pendingChunk = null;
        events.Enqueue(new RdpClipboardFileChunk(request.File, request.Offset, ok, ok ? p.Take(p.Remaining) : default));
    }
}
