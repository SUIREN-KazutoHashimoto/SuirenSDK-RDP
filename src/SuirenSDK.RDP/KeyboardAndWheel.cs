namespace SuirenSDK.RDP;

/// <summary>Set 1 scan code. Extended indicates E0, including right Ctrl and Alt.</summary>
public readonly record struct RdpScanKey(byte Code, bool Extended = false);

public static class RdpJapaneseKeys
{
    public static RdpScanKey HalfFullWidth => new(0x29);
    public static RdpScanKey Hiragana => new(0x70);
    public static RdpScanKey Backslash => new(0x73);
    public static RdpScanKey Convert => new(0x79);
    public static RdpScanKey NonConvert => new(0x7b);
    public static RdpScanKey Yen => new(0x7d);
}

public sealed partial class RdpSession
{
    /// <summary>Send a chord in one input PDU. Keys held by the caller stay down. Releases run in reverse order.</summary>
    public ValueTask SendKeyChordAsync(IReadOnlyList<RdpScanKey> keys, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(keys));
        var codes = new int[keys.Count];
        for (int i = 0; i < codes.Length; i++)
        {
            var key = keys[i];
            CheckScan(key.Code,key.Extended);
            if (key.Code is 0 or > 127) throw new ArgumentOutOfRangeException(nameof(keys));
            codes[i] = key.Code | (key.Extended ? 0x100 : 0);
            if (codes.AsSpan(0, i).Contains(codes[i])) throw new ArgumentException("Duplicate key.", nameof(keys));
        }
        return WriteDataAsync(28, () =>
        {
            var fresh = codes.Where(k => !pressedKeys.Contains(k)).ToArray();
            if (fresh.Length == 0) return [];
            return RdpWire.Build(w =>
            {
                w.U16(fresh.Length * 2); w.U16(0);
                foreach (int k in fresh) Transition(w, 4, k & 0x100, k & 127);
                for (int i = fresh.Length - 1; i >= 0; i--)
                    Transition(w, 4, 0xc000 | (fresh[i] & 0x100), fresh[i] & 127);
            });
        }, token);
    }

    /// <summary>Release the session scan codes on focus loss. No local keyboard inspection.</summary>
    public ValueTask ReleasePressedKeysAsync(CancellationToken token = default) =>
        WriteDataAsync(28, () =>
        {
            if (pressedKeys.Count == 0) return [];
            var releases = RdpWire.Build(w =>
            {
                w.U16(pressedKeys.Count); w.U16(0);
                foreach (int k in pressedKeys.OrderBy(k => (k & 127) is 0x1d or 0x2a or 0x36 or 0x38))
                    Transition(w, 4, 0xc000 | (k & 0x100), k & 127);
            });
            pressedKeys.Clear();
            return releases;
        }, token);

    /// <summary>Accept one signed Windows wheel message. Preserve fractional notches and split large deltas atomically.</summary>
    public ValueTask SendScrollAsync(int x, int y, short delta, bool horizontal = false, CancellationToken token = default)
    {
        if ((uint)x >= Info.Width || (uint)y >= Info.Height) throw new ArgumentOutOfRangeException(nameof(x));
        if (delta == 0) throw new ArgumentOutOfRangeException(nameof(delta));
        if (horizontal && !Info.SupportsHorizontalWheel) throw new RdpException(RdpError.Unsupported);
        return WriteDataAsync(28, () => RdpWire.Build(w =>
        {
            int rest = delta;
            w.U16((Math.Abs(rest) + 239) / 240); w.U16(0);
            while (rest != 0)
            {
                int step = Math.Clamp(rest, -240, 240);
                w.Write(0u); w.U16(0x8001); w.U16((horizontal ? 0x400 : 0x200) | (step & 511));
                w.U16(x); w.U16(y);
                rest -= step;
            }
        }), token);
    }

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
        ValidateText(text, 64);
        return SendTextChunkAsync(text, token);
    }

    /// <summary>Send a committed IME result of up to 4096 UTF-16 units. Never sends pre-edit text.</summary>
    public async ValueTask SendCommittedTextAsync(string text, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ValidateText(text, 4096);
        var original = share;
        for (int offset = 0; offset < text.Length;)
        {
            int length = Math.Min(64, text.Length - offset);
            if (char.IsHighSurrogate(text[offset + length - 1])) length--;
            if (!ReferenceEquals(original, share)) throw new InactiveSessionException();
            await SendTextChunkAsync(text.Substring(offset, length), token, original).ConfigureAwait(false);
            offset += length;
        }
    }

    private static void ValidateText(string text, int limit)
    {
        if (text.Length == 0 || text.Length > limit || text.Contains('\0'))
            throw new ArgumentException("Invalid text length or embedded NUL.", nameof(text));
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) throw new ArgumentException("Invalid UTF-16 input.", nameof(text));
            i++;
        }
    }

    private ValueTask SendTextChunkAsync(string text, CancellationToken token, ActiveShare? expected = null)
    {
        if (!Info.SupportsUnicodeInput)
            throw new RdpException(RdpError.Unsupported, "Unicode keyboard input is unavailable.");
        return WriteDataAsync(28, () => RdpWire.Build(w =>
        {
            if (expected is not null && !ReferenceEquals(expected, share)) throw new InactiveSessionException();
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
