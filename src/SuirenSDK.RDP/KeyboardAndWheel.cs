namespace SuirenSDK.RDP;

public sealed partial class RdpSession
{
    /// <summary>One wheel delta in Windows units. Positive values scroll up or right. One notch is 120.</summary>
    public ValueTask SendWheelAsync(int x, int y, int delta, bool horizontal = false, CancellationToken token = default)
    {
        if ((uint)x >= Info.Width || (uint)y >= Info.Height) throw new ArgumentOutOfRangeException(nameof(x));
        if (delta is < -256 or 0 or > 255) throw new ArgumentOutOfRangeException(nameof(delta));
        if (horizontal && !Info.SupportsHorizontalWheel)
            throw new RdpException(RdpError.Unsupported, "Horizontal scrolling is unavailable.");
        return InputAsync(0x8001, (horizontal ? 0x400 : 0x200) | (delta & 0x1ff), x, y, token);
    }

    /// <summary>Send committed text as Unicode key transitions. No clipboard or local IME state is transferred.</summary>
    public ValueTask SendTextAsync(string text, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length is 0 or > 64 || text.Contains('\0'))
            throw new ArgumentException("Expected 1 to 64 valid UTF-16 code units without NUL.", nameof(text));
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) throw new ArgumentException("Invalid UTF-16 input.", nameof(text));
            i++;
        }
        if (!Info.SupportsUnicodeInput)
            throw new RdpException(RdpError.Unsupported, "Unicode keyboard input is unavailable.");
        return WriteDataAsync(28, () => RdpWire.Build(w =>
        {
            w.U16(text.Length * 2); w.U16(0);
            foreach (char c in text)
            {
                Transition(w, 5, 0, c);
                Transition(w, 5, 0x8000, c);
            }
        }), token);
    }

    /// <summary>Send the complete E1 Pause sequence atomically.</summary>
    public ValueTask SendPauseAsync(CancellationToken token = default) =>
        WriteDataAsync(28, () => RdpWire.Build(w =>
        {
            w.U16(4); w.U16(0);
            Transition(w, 4, 0x0200, 0x1d);
            Transition(w, 4, 0, 0x45);
            Transition(w, 4, 0xc200, 0x1d);
            Transition(w, 4, 0xc000, 0x45);
        }), token);

    private static void Transition(BinaryWriter w, int type, int flags, int code)
    {
        w.Write(0u); w.U16(type); w.U16(flags); w.U16(code); w.U16(0);
    }
}
