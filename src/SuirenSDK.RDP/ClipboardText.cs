using System.Buffers.Binary;
using System.Runtime.InteropServices;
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
    public ValueTask OfferClipboardTextAsync(string? text, CancellationToken token = default)
    {
        if (text is null && !token.IsCancellationRequested) clipboard.RevokeStreams();
        return SendPreparedClipboardAsync(() => clipboard.PrepareText(text, token), token,
            deferPreparation: text?.Length >= RdpClipboardPolicy.MaxChunkBytes / 2);
    }

    /// <summary>Request the current remote CF_UNICODETEXT. Continue reading until RdpClipboardText.</summary>
    public ValueTask RequestClipboardTextAsync(CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", clipboard.Request, token);
}

// MS-RDPECLIP. No operating-system clipboard or filesystem access.
// Changes and replies are serialized by the session. Clear may also run during read-side abort.
internal sealed partial class TextClipboard
{
    private const int TrailerSize = 4;
    internal const int MaxMessage = 8 + MaxData + TrailerSize;
    internal int NormalMessageLimit => options.ComplexClipboard ? MaxMessage : 65536;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private bool starting, ready, longNames, hasRemote, awaitingData, invalidated, awaitingAcceptance, overridden;
    internal TextClipboard(RdpClientOptions? options = null)
    {
        this.options = options ?? new RdpClientOptions { EnableClipboardText = true };
    }

    internal void Clear()
    {
        binary = null;
        RevokeStreams();
        files = null;
    }

    internal byte[] Offer(string? value) => PrepareText(value, default)();

    internal Func<byte[]> PrepareText(string? value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        OfferBytes? snapshot = null;
        if (value is not null)
        {
            if (!options.EnableClipboardText || !CanSend(RdpClipboardKinds.Text)) throw new RdpException(RdpError.Unsupported);
            // Count UTF-16 code units including the final NUL, before multiplying by two.
            if (value.Length > options.ClipboardPolicy.MaximumSendTextBytes / 2 - 1 || value.Contains('\0'))
                throw new ArgumentException("Invalid clipboard length or NUL.");
            int bytes;
            try { bytes = Utf16.GetByteCount(value); }
            catch (EncoderFallbackException) { throw new ArgumentException("Invalid UTF-16 clipboard data."); }
            token.ThrowIfCancellationRequested();
            EnsureOffer();
            // Encode directly into the reusable response. Its final two bytes stay zero.
            var response = AllocatePdu(5, 1, checked(bytes + 2));
            Utf16.GetBytes(value.AsSpan(), response.AsSpan(8, bytes));
            snapshot = new(13, response);
        }
        return () =>
        {
            token.ThrowIfCancellationRequested();
            EnsureOffer();
            var announcement = snapshot is null ? Pdu(2, 0, []) : Advertise(snapshot.Id, "");
            StartOffer();
            binary = snapshot;
            return announcement;
        };
    }

    internal byte[] Request()
    {
        if (!CanReceive(RdpClipboardKinds.Text) || !options.EnableClipboardText || !ready || !hasRemote || awaitingData || awaitingAcceptance || pendingChunk is not null)
            throw new InvalidOperationException("No available Unicode clipboard offer.");
        awaitingData = true;
        invalidated = false;
        requesting = null;
        requestingList = false;
        pendingResponse = new(options.ClipboardPolicy.MaximumReceiveTextBytes, UnicodeText: true);
        return Pdu(4, 0, [13, 0, 0, 0]);
    }

    private static readonly object metadataKey = new();
    internal static (int? Type, string Check)? Metadata(Exception error) =>
        error.Data[metadataKey] as (int?, string)?;

    // Only a solicited, successful data response may exceed the normal CLIPRDR limit. Validate
    // the first eight bytes even if split across channel fragments, then recheck at dispatch.
    internal static void ValidateHeader(ReadOnlySpan<byte> header, int total, ResponseBounds? bounds, int normalLimit)
    {
        int type = BinaryPrimitives.ReadUInt16LittleEndian(header);
        int flags = BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        // FIRST must have followed a request, even if another thread requests the
        // same format while a fragmented, unsolicited response is in flight.
        if (type == 5 && bounds is null)
        {
            var unexpected = new InvalidDataException("Unsolicited clipboard data.");
            unexpected.Data[metadataKey] = ((int?)type, "ClipboardState");
            throw unexpected;
        }
        long extra = (long)total - 8 - length;
        if (extra is 0 or TrailerSize)
        {
            if (type == 5 && flags == 1 && bounds is not null)
            {
                if (length <= bounds.Maximum && length <= RdpClipboardPolicy.MaxPayloadBytes &&
                    (!bounds.UnicodeText || (length >= 2 && (length & 1) == 0))) return;
            }
            else if (total <= normalLimit && length <= MaxData &&
                (type != 5 || bounds is not null && length <= bounds.Maximum)) return;
        }
        var error = new InvalidDataException("Clipboard length mismatch.");
        error.Data[metadataKey] = ((int?)type, "ClipboardLength");
        throw error;
    }

    internal byte[][] Process(byte[] message, Queue<RdpEvent> events) => Process(message, events, out _);

    internal byte[][] Process(byte[] message, Queue<RdpEvent> events, out Func<ValueTask<byte[]>>? deferred)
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
            ValidateHeader(message, message.Length, pendingResponse, NormalMessageLimit);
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
            return Dispatch(type.Value, flags, length, p, events, out deferred);
        }
        catch (InvalidDataException error)
        {
            error.Data[metadataKey] ??= (type, check);
            throw;
        }
    }

    private byte[][] Dispatch(int type, int flags, uint length, PacketReader p, Queue<RdpEvent> events,
        out Func<ValueTask<byte[]>>? deferred)
    {
        deferred = null;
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
                if (!awaitingAcceptance && binary is { } item && item.Id == formatId &&
                    files?.Lease?.Revoked != true) return [item.Response];
                return [Pdu(5, 2, [])];
            case 5 when ready && awaitingData && flags is 1 or 2:
                awaitingData = false;
                pendingResponse = null;
                if (requesting is not null || requestingList)
                {
                    ReceiveData(p, flags == 1 && !invalidated, events);
                    return [];
                }
                string? text = null;
                if (flags == 1 && !invalidated)
                {
                    if (length < 2 || (length & 1) != 0 || length > options.ClipboardPolicy.MaximumReceiveTextBytes)
                        throw new InvalidDataException("Invalid clipboard text length.");
                    var content = p.Take((int)length - 2).Span;
                    if (p.U16() != 0 || MemoryMarshal.Cast<byte, ushort>(content).Contains((ushort)0))
                        throw new InvalidDataException("Invalid clipboard terminator.");
                    try { text = Utf16.GetString(content); }
                    catch (DecoderFallbackException) { throw new InvalidDataException("Malformed clipboard text."); }
                }
                events.Enqueue(new RdpClipboardText(text));
                return [];
            case 8 when ready && streamFiles && flags == 0:
                return ServeFile(p, out deferred);
            case 9 when ready && streamFiles && flags is 1 or 2:
                ReceiveChunk(p, flags == 1, events);
                return [];
            default: throw new InvalidDataException("Unexpected clipboard PDU.");
        }
    }

    private static byte[] AllocatePdu(int type, int flags, int length)
    {
        var message = new byte[checked(8 + length)];
        BinaryPrimitives.WriteUInt16LittleEndian(message, checked((ushort)type));
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(2), checked((ushort)flags));
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(4), length);
        return message;
    }

    private static byte[] Pdu(int type, int flags, ReadOnlySpan<byte> data)
    {
        var message = AllocatePdu(type, flags, data.Length);
        data.CopyTo(message.AsSpan(8));
        return message;
    }
}
