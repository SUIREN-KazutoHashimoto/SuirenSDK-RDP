using System.Buffers.Binary;
using System.Text;

namespace SuirenSDK.RDP;

public sealed record RdpClipboardReady : RdpEvent;
public sealed record RdpClipboardFormatsChanged(bool HasUnicodeText) : RdpEvent
{
    public bool HasDib { get; init; }
    public bool HasHtml { get; init; }
    public bool HasRichText { get; init; }
    public bool HasFiles { get; init; }
}
public sealed record RdpClipboardOfferResult(bool Accepted) : RdpEvent;
/// <summary>Text is null if the request failed or the offer changed before the response.</summary>
public sealed record RdpClipboardText(string? Text) : RdpEvent
{
    public override string ToString() => nameof(RdpClipboardText);
}

public sealed partial class RdpSession
{
    private readonly TextClipboard clipboard;

    /// <summary>Offer only the given text. Pass null to withdraw it. Never reads the system clipboard.</summary>
    public ValueTask OfferClipboardTextAsync(string? text, CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", () => clipboard.Offer(text), token);

    /// <summary>Request the current remote CF_UNICODETEXT. Continue reading until RdpClipboardText.</summary>
    public ValueTask RequestClipboardTextAsync(CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", clipboard.Request, token);
}

// MS-RDPECLIP. No operating-system clipboard or filesystem access.
// Changes and replies run under the session write gate. Clear may also run during read-side abort.
internal sealed partial class TextClipboard
{
    private const int Limit = 16384;
    private const int TrailerSize = 4;
    internal const int MaxMessage = 8 + MaxData + TrailerSize;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private bool starting, ready, longNames, hasRemote, awaitingData, invalidated, awaitingAcceptance, overridden;
    private volatile string? offered;
    internal TextClipboard(RdpClientOptions? options = null)
    {
        this.options = options ?? new RdpClientOptions { EnableClipboardText = true };
    }

    internal void Clear()
    {
        offered = null;
        binary = null;
        files = null;
    }

    internal byte[] Offer(string? value)
    {
        EnsureOffer();
        if (value is not null && (!options.EnableClipboardText || !CanSend(RdpClipboardKinds.Text))) throw new RdpException(RdpError.Unsupported);
        if (value is not null)
        {
            if (value.Length > Limit || value.Contains('\0')) throw new ArgumentException("Invalid clipboard length or NUL.");
            try { _ = Utf16.GetByteCount(value); }
            catch (EncoderFallbackException) { throw new ArgumentException("Invalid UTF-16 clipboard data."); }
        }
        StartOffer();
        offered = value;
        byte[] format = value is null ? [] : new byte[longNames ? 6 : 36];
        if (value is not null) format[0] = 13;
        return Pdu(2, 0, format);
    }

    internal byte[] Request()
    {
        if (!CanReceive(RdpClipboardKinds.Text) || !options.EnableClipboardText || !ready || !hasRemote || awaitingData || awaitingAcceptance || pendingChunk is not null)
            throw new InvalidOperationException("No available Unicode clipboard offer.");
        awaitingData = true;
        invalidated = false;
        requesting = null;
        requestingList = false;
        pendingResponseLimit = MaxData;
        return Pdu(4, 0, [13, 0, 0, 0]);
    }

    private static readonly object metadataKey = new();
    internal static (int? Type, string Check)? Metadata(Exception error) =>
        error.Data[metadataKey] as (int?, string)?;

    // Only the solicited CF_DIB response may exceed the normal CLIPRDR limit. Validate
    // the first eight bytes even if split across channel fragments, then recheck at dispatch.
    internal static void ValidateHeader(ReadOnlySpan<byte> header, int total, int responseLimit)
    {
        int type = BinaryPrimitives.ReadUInt16LittleEndian(header);
        int flags = BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        // FIRST must have followed a request, even if another thread requests the
        // same format while a fragmented, unsolicited response is in flight.
        if (type == 5 && responseLimit == 0)
        {
            var unexpected = new InvalidDataException("Unsolicited clipboard data.");
            unexpected.Data[metadataKey] = ((int?)type, "ClipboardState");
            throw unexpected;
        }
        int maximum = type == 5 && flags == 1 ? responseLimit : MaxData;
        long extra = (long)total - 8 - length;
        if (length <= maximum && extra is 0 or TrailerSize) return;
        var error = new InvalidDataException("Clipboard length mismatch.");
        error.Data[metadataKey] = ((int?)type, "ClipboardLength");
        throw error;
    }

    internal byte[][] Process(byte[] message, Queue<RdpEvent> events)
    {
        // Only fixed identifiers and the protocol message type may reach diagnostics.
        int? type = null;
        string check = "ClipboardHeader";
        try
        {
            var p = new PacketReader(message);
            type = p.U16();
            int flags = p.U16();
            uint length = p.U32();
            check = "ClipboardLength";
            // MS-RDPECLIP 2.2.1, Appendix A <1>. Some Windows senders append
            // four bytes outside dataLen. Bound the reader after channel reassembly
            // so no handler can consume the trailer as file data or a stream ID.
            ValidateHeader(message, message.Length, pendingResponseLimit);
            if (p.Remaining != length) p = new PacketReader(p.Take((int)length));
            check = type switch
            {
                2 => "ClipboardFormats",
                5 when requestingList => "ClipboardFileList",
                5 => "ClipboardData",
                7 => "ClipboardCapabilities",
                8 => "ClipboardFileRequest",
                9 => "ClipboardFileResponse",
                _ => "ClipboardState"
            };
            return Dispatch(type.Value, flags, length, p, events);
        }
        catch (InvalidDataException error)
        {
            error.Data[metadataKey] = (type, check);
            throw;
        }
    }

    private byte[][] Dispatch(int type, int flags, uint length, PacketReader p, Queue<RdpEvent> events)
    {
        switch (type)
        {
            case 7 when !starting && !ready && flags == 0: // CB_CLIP_CAPS
                int count = p.U16(); p.U16();
                for (int i = 0; i < count; i++)
                {
                    int kind = p.U16();
                    var cap = new PacketReader(p.Take(p.U16() - 4));
                    if (kind != 1) continue;
                    cap.U32();
                    uint general = cap.U32();
                    longNames = (general & 2) != 0;
                    streamFiles = options.EnableClipboardFiles && longNames && (general & 4) != 0;
                }
                p.End();
                return [];
            case 1 when !starting && !ready && flags == 0 && length == 0: // CB_MONITOR_READY
                starting = true;
                return [Pdu(7, 0, [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, (byte)(streamFiles ? 14 : 2), 0, 0, 0]), Pdu(2, 0, [])];
            case 3 when starting && flags is 1 or 2 && length == 0:
                starting = false;
                ready = true;
                events.Enqueue(new RdpClipboardReady());
                return [];
            case 2 when (ready || starting) && flags is 0 or 4:
                ReadFormats(p, flags, events);
                Clear();
                if (awaitingData) invalidated = true;
                if (awaitingAcceptance) overridden = true;
                return [Pdu(3, 1, [])];
            case 3 when ready && awaitingAcceptance && flags is 1 or 2 && length == 0:
                awaitingAcceptance = false;
                if (flags == 2) Clear();
                events.Enqueue(new RdpClipboardOfferResult(flags == 1 && !overridden));
                return [];
            case 4 when ready && flags == 0 && length == 4:
                uint formatId = p.U32();
                if (!awaitingAcceptance && binary is { } item && item.Id == formatId) return [item.Response];
                if (formatId != 13 || awaitingAcceptance || offered is not { } value)
                    return [Pdu(5, 2, [])];
                return [Pdu(5, 1, Utf16.GetBytes(value + "\0"))];
            case 5 when ready && awaitingData && flags is 1 or 2:
                awaitingData = false;
                pendingResponseLimit = 0;
                if (requesting is not null || requestingList)
                {
                    ReceiveData(p, flags == 1 && !invalidated, events);
                    return [];
                }
                string? text = null;
                if (flags == 1 && !invalidated)
                {
                    if (length < 2 || (length & 1) != 0 || length > 2 * (Limit + 1))
                        throw new InvalidDataException("Invalid clipboard text length.");
                    try { text = Utf16.GetString(p.Take((int)length - 2).Span); }
                    catch (DecoderFallbackException) { throw new InvalidDataException("Malformed clipboard text."); }
                    if (p.U16() != 0 || text.Contains('\0')) throw new InvalidDataException("Invalid clipboard terminator.");
                }
                events.Enqueue(new RdpClipboardText(text));
                return [];
            case 8 when ready && streamFiles && flags == 0:
                return [ServeFile(p)];
            case 9 when ready && streamFiles && flags is 1 or 2:
                ReceiveChunk(p, flags == 1, events);
                return [];
            default: throw new InvalidDataException("Unexpected clipboard PDU.");
        }
    }

    private static byte[] Pdu(int type, int flags, ReadOnlySpan<byte> data)
    {
        var message = new byte[checked(8 + data.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(message, checked((ushort)type));
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(2), checked((ushort)flags));
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(4), data.Length);
        data.CopyTo(message.AsSpan(8));
        return message;
    }
}
