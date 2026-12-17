namespace SuirenSDK.RDP;

// Check dimensions and format before passing an access unit to the Windows
// decoder. Accept only progressive 8-bit 4:2:0 in the advertised surface size.
internal static class AvcStream
{
    private static InvalidDataException Invalid() => new("Invalid AVC picture header.");

    internal static void Validate(ReadOnlySpan<byte> data, int width, int height, bool first)
    {
        bool parameters = false, picture = false;
        int count = 0;
        while (!data.IsEmpty)
        {
            int prefix = data.StartsWith("\0\0\0\u0001"u8) ? 4 : data.StartsWith("\0\0\u0001"u8) ? 3 : 0;
            if (prefix == 0 || data.Length <= prefix || ++count > 4096 || (data[prefix] & 128) != 0) throw Invalid();
            data = data[prefix..];
            int n = data.IndexOf("\0\0\u0001"u8);
            if (n < 0) n = data.Length;
            else if (n > 0 && data[n - 1] == 0) n--;
            if (n < 2) throw Invalid();
            switch (data[0] & 31)
            {
                case 7:
                    if (picture) throw Invalid();
                    CheckSequence(data[1..n], width, height);
                    parameters = true;
                    break;
                case 1: case 5:
                    if (first && !parameters) throw Invalid();
                    picture = true;
                    break;
                case 6: case 8: case 9: case 10: case 11: case 12: break;
                default: throw Invalid();
            }
            data = data[n..];
        }
        if (!picture) throw Invalid();
    }

    private static void CheckSequence(ReadOnlySpan<byte> source, int width, int height)
    {
        Span<byte> buffer = stackalloc byte[256];
        int length = 0;
        for (int i = 0; i < source.Length && length < buffer.Length; i++)
        {
            if (i >= 2 && source[i - 2] == 0 && source[i - 1] == 0 && source[i] == 3) continue;
            buffer[length++] = source[i];
        }
        var b = new Bits(buffer[..length]);
        int profile = b.Read(8);
        b.Read(16);
        if (b.Ue() > 31) throw Invalid();
        if (profile == 100)
        {
            if (b.Ue() != 1 || b.Ue() != 0 || b.Ue() != 0 || b.Read(2) != 0) throw Invalid();
        }
        else if (profile is not (66 or 77)) throw Invalid();
        if (b.Ue() > 12) throw Invalid();
        switch (b.Ue())
        {
            case 0: if (b.Ue() > 12) throw Invalid(); break;
            case 1:
                b.Read(1); b.Ue(); b.Ue();
                int cycle = b.Ue();
                if (cycle > 255) throw Invalid();
                for (int i = 0; i < cycle; i++) b.Ue();
                break;
            case 2: break;
            default: throw Invalid();
        }
        if (b.Ue() > 16) throw Invalid();
        b.Read(1);
        if (b.Ue() != width / 16 - 1 || b.Ue() != height / 16 - 1 || b.Read(1) != 1) throw Invalid();
        b.Read(1);
        // frame_cropping_flag. Progressive 4:2:0 offsets are measured in two-pixel
        // units. Permit only trailing padding within the final coded macroblock.
        // E.g. a 1920x1080 picture is stored as 120 x 68 macroblocks.
        if (b.Read(1) != 0)
        {
            int left = b.Ue(), right = b.Ue(), top = b.Ue(), bottom = b.Ue();
            if (left != 0 || top != 0 || right > 7 || bottom > 7) throw Invalid();
        }
    }

    private ref struct Bits(ReadOnlySpan<byte> source)
    {
        private readonly ReadOnlySpan<byte> bytes = source;
        private int offset;
        internal int Read(int n)
        {
            if (offset + n > bytes.Length * 8) throw Invalid();
            int v = 0;
            for (int i = 0; i < n; i++, offset++)
                v = v * 2 + ((bytes[offset / 8] >> (7 - offset % 8)) & 1);
            return v;
        }
        internal int Ue()
        {
            int zeros = 0;
            while (Read(1) == 0) if (++zeros > 23) throw Invalid();
            return (1 << zeros) - 1 + Read(zeros);
        }
    }
}
