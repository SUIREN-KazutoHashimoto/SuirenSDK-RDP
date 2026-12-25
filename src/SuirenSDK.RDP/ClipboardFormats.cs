using System.Text;

namespace SuirenSDK.RDP;

/// <summary>Windows CF_DIB, HTML Format or Rich Text Format wire bytes. Never render untrusted content automatically.</summary>
public enum RdpClipboardFormat { Dib, Html, RichText }

public sealed record RdpClipboardData(RdpClipboardFormat Format, bool Success, ReadOnlyMemory<byte> Data) : RdpEvent
{
    public override string ToString() => nameof(RdpClipboardData);
}

public sealed partial class RdpSession
{
    public ValueTask OfferClipboardDataAsync(RdpClipboardFormat format, ReadOnlyMemory<byte> data, CancellationToken token = default) =>
        SendPreparedClipboardAsync(() => clipboard.PrepareData(format, data, token), token,
            deferPreparation: data.Length >= RdpClipboardPolicy.MaxChunkBytes);

    public ValueTask RequestClipboardDataAsync(RdpClipboardFormat format, CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", () => clipboard.RequestData(format), token);

    public ValueTask ClearClipboardOfferAsync(CancellationToken token = default) =>
        OfferClipboardTextAsync(null, token);
}

internal sealed partial class TextClipboard
{
    internal const int MaxData = RdpClipboardPolicy.DefaultDataBytes;
    private const uint HtmlId = 0xc001, RichId = 0xc002, FileId = 0xc003;
    private readonly RdpClientOptions options;
    // Hold one immutable, framed snapshot. Repeated peer requests reuse the same bytes.
    private sealed record OfferBytes(uint Id, byte[] Response);
    // Publish the size and encoding constraints together for FIRST, outside the clipboard gate.
    // An invalidated request still consumes exactly one reply without returning its bytes.
    internal sealed record ResponseBounds(int Maximum, bool UnicodeText = false);
    private volatile ResponseBounds? pendingResponse;
    internal ResponseBounds? PendingResponse => pendingResponse;
    internal int PendingResponseLimit => pendingResponse?.Maximum ?? 0;
    private volatile OfferBytes? binary;
    private uint html, rich, list;
    private bool dib, streamFiles, requestingList;
    private RdpClipboardFormat? requesting;

    private void EnsureOffer()
    {
        if (!ready || awaitingAcceptance || awaitingData || pendingChunk is not null)
            throw new InvalidOperationException("Clipboard not ready for an offer.");
    }

    private void StartOffer()
    {
        Clear();
        html = rich = list = 0;
        hasRemote = dib = false;
        descriptors = [];
        awaitingAcceptance = true;
        overridden = false;
    }

    private void ReadFormats(PacketReader p, int flags, Queue<RdpEvent> events)
    {
        hasRemote = dib = false;
        html = rich = list = 0;
        descriptors = [];
        if (pendingChunk is not null) CancelChunk(events);
        for (int n = 0; p.Remaining > 0; n++)
        {
            if (n >= 1024) throw new InvalidDataException("Too many clipboard formats.");
            uint id = p.U32();
            string name;
            if (longNames)
            {
                var label = new StringBuilder();
                int unit;
                while ((unit = p.U16()) != 0)
                {
                    if (label.Length >= 255) throw new InvalidDataException("Clipboard format name too long.");
                    label.Append((char)unit);
                }
                name = label.ToString();
            }
            else
            {
                var data = p.Take(32).Span;
                name = (flags == 4 ? Encoding.ASCII : Encoding.Unicode).GetString(data).TrimEnd('\0');
            }
            if (id == 13 && options.EnableClipboardText && CanReceive(RdpClipboardKinds.Text)) hasRemote = true;
            if (id == 8 && options.EnableClipboardImages && CanReceive(RdpClipboardKinds.Image)) dib = true;
            if (id < 0xc000 || id > 0xffff || !longNames) continue;
            if (name == "HTML Format" && CanReceive(RdpClipboardKinds.Html) && options.EnableClipboardRichText) html = id;
            if (name == "Rich Text Format" && CanReceive(RdpClipboardKinds.RichText) && options.EnableClipboardRichText) rich = id;
            if (name == "FileGroupDescriptorW" && streamFiles && CanReceive(RdpClipboardKinds.Files)) list = id;
        }
        if ((html != 0 && (html == rich || html == list)) || (rich != 0 && rich == list))
            throw new InvalidDataException("Ambiguous clipboard format.");
        events.Enqueue(new RdpClipboardFormatsChanged(hasRemote)
            { HasDib = dib, HasHtml = html != 0, HasRichText = rich != 0, HasFiles = list != 0 });
    }

    internal byte[] OfferData(RdpClipboardFormat format, ReadOnlyMemory<byte> data) =>
        PrepareData(format, data, default)();

    // Prepare outside the transport writer. Both phases own the clipboard gate.
    internal Func<byte[]> PrepareData(RdpClipboardFormat format, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (id, name) = format switch
        {
            RdpClipboardFormat.Dib when CanSend(RdpClipboardKinds.Image) && options.EnableClipboardImages => (8u, ""),
            RdpClipboardFormat.Html when CanSend(RdpClipboardKinds.Html) && options.EnableClipboardRichText => (HtmlId, "HTML Format"),
            RdpClipboardFormat.RichText when CanSend(RdpClipboardKinds.RichText) && options.EnableClipboardRichText => (RichId, "Rich Text Format"),
            _ => throw new RdpException(RdpError.Unsupported)
        };
        if (!ValidSize(format, data.Length, sending: true)) throw new ArgumentOutOfRangeException(nameof(data));
        EnsureOffer();
        if (name.Length != 0 && !longNames) throw new RdpException(RdpError.Unsupported);
        var response = AllocatePdu(5, 1, data.Length);
        var source = data.Span;
        for (int offset = 0; offset < source.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(1024 * 1024, source.Length - offset);
            source.Slice(offset, count).CopyTo(response.AsSpan(8 + offset));
            offset += count;
        }
        return () =>
        {
            token.ThrowIfCancellationRequested();
            EnsureOffer();
            var announcement = Advertise(id, name);
            StartOffer();
            binary = new(id, response);
            return announcement;
        };
    }

    private byte[] Advertise(uint id, string name) => Pdu(2, 0, RdpWire.Build(w =>
    {
        w.Write(id);
        w.Write(longNames ? Utf16.GetBytes(name + "\0") : new byte[32]);
    }));

    private int FormatLimit(RdpClipboardFormat format, bool sending)
    {
        var policy = options.ClipboardPolicy;
        return format switch
        {
            RdpClipboardFormat.Dib => sending ? policy.MaximumSendImageBytes : policy.MaximumReceiveImageBytes,
            RdpClipboardFormat.Html => sending ? policy.MaximumSendHtmlBytes : policy.MaximumReceiveHtmlBytes,
            RdpClipboardFormat.RichText => sending ? policy.MaximumSendRichTextBytes : policy.MaximumReceiveRichTextBytes,
            _ => 0
        };
    }

    internal bool ValidSize(RdpClipboardFormat format, int size, bool sending) =>
        size >= (format == RdpClipboardFormat.Dib ? 12 : 1) && size <= FormatLimit(format, sending);

    internal byte[] RequestData(RdpClipboardFormat? format)
    {
        EnsureOffer();
        uint id = format switch
        {
            null => list, RdpClipboardFormat.Dib when dib => 8,
            RdpClipboardFormat.Html => html, RdpClipboardFormat.RichText => rich, _ => 0
        };
        if (id == 0) throw new InvalidOperationException("Format unavailable.");
        awaitingData = true;
        invalidated = false;
        requesting = format;
        requestingList = format is null;
        pendingResponse = new(format is { } kind ? FormatLimit(kind, sending: false) : MaxData);
        return Pdu(4, 0, RdpWire.Build(w => w.Write(id)));
    }

    private void ReceiveData(PacketReader p, bool ok, Queue<RdpEvent> events)
    {
        if (requestingList)
        {
            requestingList = false;
            descriptors = [];
            bool tree = requestingTree;
            requestingTree = false;
            RdpClipboardTreeEntry[] nodes = [];
            string? failure = ok ? ParseFiles(p, tree, out nodes) : invalidated ? "OfferChanged" : "RemoteRejected";
            if (tree)
                events.Enqueue(new RdpClipboardTreeList(failure == null, Array.AsReadOnly(nodes))
                    { FailureCode = failure });
            else
                events.Enqueue(new RdpClipboardFileList(failure == null, Array.AsReadOnly<RdpClipboardFile>(descriptors!))
                    { FailureCode = failure });
            return;
        }
        var format = requesting!.Value;
        requesting = null;
        if (ok && !ValidSize(format, p.Remaining, sending: false)) throw new InvalidDataException("Invalid clipboard format length.");
        events.Enqueue(new RdpClipboardData(format, ok, ok ? p.Take(p.Remaining) : default));
    }
}
