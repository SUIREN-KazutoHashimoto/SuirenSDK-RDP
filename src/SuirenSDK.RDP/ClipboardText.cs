using System.Text;

namespace SuirenSDK.RDP;

public sealed record RdpClipboardReady : RdpEvent;
public sealed record RdpClipboardFormatsChanged(bool HasUnicodeText) : RdpEvent;
public sealed record RdpClipboardOfferResult(bool Accepted) : RdpEvent;
/// <summary>Text is null if the request failed or the offer changed before the response.</summary>
public sealed record RdpClipboardText(string? Text) : RdpEvent
{
    public override string ToString() => nameof(RdpClipboardText);
}

public sealed partial class RdpSession
{
    private readonly TextClipboard clipboard = new();

    /// <summary>Offer only the given text. Pass null to withdraw it. Never reads the system clipboard.</summary>
    public ValueTask OfferClipboardTextAsync(string? text, CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", () => clipboard.Offer(text), token);

    /// <summary>Request the current remote CF_UNICODETEXT. Continue reading until RdpClipboardText.</summary>
    public ValueTask RequestClipboardTextAsync(CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", clipboard.Request, token);
}

// MS-RDPECLIP. No file, HTML, image, lock or local clipboard access.
// Changes and replies run under the session write gate. Clear may also run during read-side abort.
internal sealed class TextClipboard
{
    private const int Limit = 16384;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private bool starting, ready, longNames, hasRemote, awaitingData, invalidated, awaitingAcceptance, overridden;
    private volatile string? offered;
    internal void Clear() => offered = null;

    internal byte[] Offer(string? value)
    {
        if (!ready || awaitingAcceptance || awaitingData) throw new InvalidOperationException("Clipboard not ready for an offer.");
        if (value is not null)
        {
            if (value.Length > Limit || value.Contains('\0')) throw new ArgumentException("Invalid clipboard length or NUL.");
            try { _ = Utf16.GetByteCount(value); }
            catch (EncoderFallbackException) { throw new ArgumentException("Invalid UTF-16 clipboard data."); }
        }
        offered = value;
        awaitingAcceptance = true;
        overridden = false;
        hasRemote = false;
        byte[] format = value is null ? [] : new byte[longNames ? 6 : 36];
        if (value is not null) format[0] = 13;
        return Pdu(2, 0, format);
    }

    internal byte[] Request()
    {
        if (!ready || !hasRemote || awaitingData || awaitingAcceptance)
            throw new InvalidOperationException("No available Unicode clipboard offer.");
        awaitingData = true;
        invalidated = false;
        return Pdu(4, 0, [13, 0, 0, 0]);
    }

    internal byte[][] Process(byte[] message, Queue<RdpEvent> events)
    {
        var p = new PacketReader(message);
        int type = p.U16(), flags = p.U16();
        uint length = p.U32();
        if (length != p.Remaining) throw new InvalidDataException("Clipboard length mismatch.");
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
                    longNames = (cap.U32() & 2) != 0;
                }
                p.End();
                return [];
            case 1 when !starting && !ready && flags == 0 && length == 0: // CB_MONITOR_READY
                starting = true;
                return [Pdu(7, 0, [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 2, 0, 0, 0]), Pdu(2, 0, [])];
            case 3 when starting && flags is 1 or 2 && length == 0:
                starting = false;
                ready = true;
                events.Enqueue(new RdpClipboardReady());
                return [];
            case 2 when (ready || starting) && flags is 0 or 4:
                bool unicode = false;
                while (p.Remaining != 0)
                {
                    if (p.U32() == 13) unicode = true;
                    if (!longNames) p.Take(32);
                    else while (p.U16() != 0) { }
                }
                Clear();
                if (awaitingData) invalidated = true;
                if (awaitingAcceptance) overridden = true;
                hasRemote = unicode;
                events.Enqueue(new RdpClipboardFormatsChanged(unicode));
                return [Pdu(3, 1, [])];
            case 3 when ready && awaitingAcceptance && flags is 1 or 2 && length == 0:
                awaitingAcceptance = false;
                if (flags == 2) Clear();
                events.Enqueue(new RdpClipboardOfferResult(flags == 1 && !overridden));
                return [];
            case 4 when ready && flags == 0 && length == 4:
                if (p.U32() != 13 || awaitingAcceptance || offered is not { } value)
                    return [Pdu(5, 2, [])];
                return [Pdu(5, 1, Utf16.GetBytes(value + "\0"))];
            case 5 when ready && awaitingData && flags is 1 or 2:
                awaitingData = false;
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
            default: throw new InvalidDataException("Unexpected clipboard PDU.");
        }
    }

    private static byte[] Pdu(int type, int flags, byte[] data) => RdpWire.Build(w =>
    {
        w.U16(type); w.U16(flags); w.Write(data.Length); w.Write(data);
    });
}
