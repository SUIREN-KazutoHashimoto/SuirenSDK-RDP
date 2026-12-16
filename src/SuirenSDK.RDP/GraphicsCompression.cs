namespace SuirenSDK.RDP;

// MS-RDPEGFX 2.2.5 and 3.1.9.1. History belongs to one Graphics DVC.
internal sealed class GraphicsCompression
{
    internal const int MaxMessage = 16 * 1024 * 1024;
    private const int MaxSegment = 65535;
    private readonly byte[] history = new byte[2_500_000];
    private int cursor, available;

    internal ReadOnlyMemory<byte> Decode(PacketReader source)
    {
        switch (source.Byte())
        {
            case 0xe0:
                if (source.Remaining is < 2 or > MaxSegment + 1001) throw Bad();
                var segment = new byte[MaxSegment];
                return segment.AsMemory(0, DecodeSegment(source, segment));
            case 0xe1:
                int count = source.U16();
                uint size = source.U32();
                if (count is < 1 or > 4096 || size is 0 or > MaxMessage ||
                    size > count * MaxSegment || source.Remaining < count * 6) throw Bad();
                var result = new byte[size];
                int total = 0;
                for (int i = 0; i < count; i++)
                {
                    uint length = source.U32();
                    if (length is < 2 or > MaxSegment + 1001) throw Bad();
                    var chunk = new PacketReader(source.Take((int)length));
                    total += DecodeSegment(chunk, result.AsSpan(total, Math.Min(MaxSegment, result.Length - total)));
                }
                source.End();
                if (total != size) throw Bad();
                return result;
            default: throw Bad();
        }
    }

    private static InvalidDataException Bad() => new("Invalid RDP 8 bulk stream.");

    private int DecodeSegment(PacketReader segment, Span<byte> output)
    {
        int flags = segment.Byte();
        if ((flags & 15) != 4) throw Bad();
        var input = segment.Take(segment.Remaining).Span;
        if ((flags & 32) == 0)
        {
            if (input.Length > output.Length) throw Bad();
            input.CopyTo(output);
            Record(input);
            return input.Length;
        }

        if (input.Length < 2 || input[^1] > 7) throw Bad();
        var bits = new GraphicsBits(input[..^1], input[^1]);
        int used = 0;
        while (bits.Remaining > 0)
        {
            if (used >= output.Length) throw Bad();
            int prefix = bits.Read(1) == 0 ? 0 : 16 + bits.Read(4);
            if (prefix is 22 or 23 or >= 26) prefix = prefix * 2 + bits.Read(1);
            if (prefix is 46 or 47 or >= 55) prefix = prefix * 2 + bits.Read(1);
            if (prefix is 94 or 95 or >= 126) prefix = prefix * 2 + bits.Read(1);

            int literal = prefix switch
            {
                0 => bits.Read(8), 24 => 0, 25 => 1, 52 => 2, 53 => 3, 54 => 255,
                >= 110 and <= 117 => prefix - 106, >= 118 and <= 124 => prefix - 60,
                125 => 128, 252 => 12, 253 => 56, 254 => 57, 255 => 102, _ => -1
            };
            if (literal >= 0)
            {
                output[used++] = (byte)literal;
                Add((byte)literal);
                continue;
            }
            int distance = prefix switch
            {
                17 => bits.Read(5), 18 => 32 + bits.Read(7), 19 => 160 + bits.Read(9),
                20 => 672 + bits.Read(10), 21 => 1696 + bits.Read(12),
                44 => 5792 + bits.Read(14), 45 => 22176 + bits.Read(15),
                92 => 54944 + bits.Read(18), 93 => 317088 + bits.Read(20),
                188 => 1365664 + bits.Read(20), 189 => 2414240 + bits.Read(21), _ => throw Bad()
            };
            if (distance == 0)
            {
                int count = bits.Read(15);
                if (count == 0 || count > output.Length - used) throw Bad();
                var data = bits.Aligned(count);
                data.CopyTo(output[used..]);
                Record(data);
                used += count;
                continue;
            }
            if (distance > available) throw Bad();
            int n = 1;
            while (bits.Read(1) != 0) if (++n > 15) throw Bad();
            int length = n == 1 ? 3 : (1 << n) + bits.Read(n);
            if (length > output.Length - used) throw Bad();
            for (int i = 0; i < length; i++)
            {
                int at = cursor - distance;
                byte value = history[at < 0 ? at + history.Length : at];
                output[used++] = value;
                Add(value);
            }
        }
        return used;
    }

    private void Add(byte value)
    {
        history[cursor++] = value;
        if (cursor == history.Length) cursor = 0;
        if (available < history.Length) available++;
    }

    private void Record(ReadOnlySpan<byte> data)
    {
        int first = Math.Min(history.Length - cursor, data.Length);
        data[..first].CopyTo(history.AsSpan(cursor));
        data[first..].CopyTo(history);
        cursor = (cursor + data.Length) % history.Length;
        available = Math.Min(history.Length, available + data.Length);
    }

    internal void Clear() { Array.Clear(history); cursor = available = 0; }
}

internal ref struct GraphicsBits(ReadOnlySpan<byte> bytes, int unused = 0)
{
    private readonly ReadOnlySpan<byte> input = bytes;
    private readonly int limit = checked(bytes.Length * 8 - unused);
    private int position;
    internal int Remaining => limit - position;

    internal int Read(int count)
    {
        if ((uint)count > 30 || count > Remaining) throw new InvalidDataException("Truncated graphics bit stream.");
        int value = 0;
        while (count > 0)
        {
            int left = 8 - (position & 7);
            int take = Math.Min(left, count);
            value = (value << take) | ((input[position >> 3] >> (left - take)) & ((1 << take) - 1));
            position += take;
            count -= take;
        }
        return value;
    }

    internal ReadOnlySpan<byte> Aligned(int count)
    {
        position = (position + 7) & ~7;
        if (count * 8 > Remaining) throw new InvalidDataException("Truncated literal run.");
        int start = position / 8;
        position += count * 8;
        return input.Slice(start, count);
    }
}
