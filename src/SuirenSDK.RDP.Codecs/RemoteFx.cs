using System.Numerics;

namespace SuirenSDK.RDP;

// MS-RDPRFX 2.2.2, 3.1.8.2. The graphics DVC negotiates the thin-client profile.
internal sealed partial class RemoteFx
{
    private readonly int[][] channels = [new int[4096], new int[4096], new int[4096]];
    private readonly int[] scratch = new int[4096];
    private static InvalidDataException Bad() => new("Invalid RemoteFX tile stream.");

    private static int Rice(ref GraphicsBits bits, ref int state)
    {
        int shift = state >> 3, unary = 0;
        while (bits.Read(1) != 0) if (++unary > (131070 >> shift)) throw Bad();
        state = Math.Clamp(state + (unary == 0 ? -2 : unary == 1 ? 0 : unary), 0, 80);
        return (unary << shift) | bits.Read(shift);
    }

    internal static void Entropy(ReadOnlySpan<byte> input, Span<int> values, bool pairs)
    {
        var bits = new GraphicsBits(input);
        values.Clear();
        int runState = 8, rice = 8, i = 0;
        while (i < values.Length)
        {
            if (runState >= 8)
            {
                while (bits.Read(1) == 0)
                {
                    i += 1 << (runState >> 3);
                    if (i >= values.Length) return;
                    runState = Math.Min(80, runState + 4);
                }
                i += bits.Read(runState >> 3);
                if (i >= values.Length) return;
                int sign = bits.Read(1);
                int magnitude = Rice(ref bits, ref rice) + 1;
                if (magnitude > 32768) throw Bad();
                values[i++] = sign == 0 ? magnitude : -magnitude;
                runState -= 6;
            }
            else
            {
                static int Signed(int n) => (n >> 1) ^ -(n & 1);
                int code = Rice(ref bits, ref rice);
                int first = pairs ? bits.Read(32 - BitOperations.LeadingZeroCount((uint)code)) : code;
                if (first > code || first > 65535 || code - first > 65535) throw Bad();
                values[i++] = Signed(first);
                if (pairs && i < values.Length) values[i++] = Signed(code - first);
                int delta = pairs ? (code == 0 ? 6 : first == 0 || first == code ? 0 : -6) : code == 0 ? 3 : -3;
                runState = Math.Clamp(runState + delta, 0, 80);
            }
        }
    }

    private void DecodeComponent(ReadOnlySpan<byte> data, int[] band, ReadOnlySpan<byte> quant, bool pairs)
    {
        Entropy(data, band, pairs);
        for (int i = 4033; i < 4096; i++) band[i] += band[i - 1];
        // Stream order HL, LH, HH at levels 1, 2 and 3, then LL3. Quantizers are low nibble first.
        ReadOnlySpan<byte> indices = [8, 7, 9, 5, 4, 6, 2, 1, 3, 0];
        int start = 0;
        foreach (int index in indices)
        {
            int q = (quant[index / 2] >> ((index & 1) * 4)) & 15;
            if (q < 6) throw Bad();
            int end = start + (start < 3072 ? 1024 : start < 3840 ? 256 : 64);
            for (; start < end; start++) band[start] = (short)(band[start] << (q - 1));
        }
        Invert(band.AsSpan(3840), 8);
        Invert(band.AsSpan(3072), 16);
        Invert(band, 32);
    }

    private void Invert(Span<int> block, int side)
    {
        int area = side * side, stride = 2 * side;
        var temp = scratch.AsSpan(0, 4 * area);
        for (int row = 0; row < side; row++)
        {
            int x = side * row;
            Lift(block[(3 * area + x)..], block[x..], temp[(2 * x)..], 1, side);
            Lift(block[(area + x)..], block[(2 * area + x)..], temp[(2 * area + 2 * x)..], 1, side);
        }
        for (int x = 0; x < stride; x++)
            Lift(temp[x..], temp[(area * 2 + x)..], block[x..], stride, side);
    }

    private static void Lift(ReadOnlySpan<int> low, ReadOnlySpan<int> high, Span<int> output, int step, int n)
    {
        for (int i = 0; i < n * step; i += step)
            output[2 * i] = low[i] - ((high[Math.Max(i - step, 0)] + high[i] + 1) >> 1);
        int last = step * (n - 1);
        for (int i = 0; i <= last; i += step)
            output[2 * i + step] = 2 * high[i] + ((output[2 * i] + output[2 * Math.Min(last, i + step)]) >> 1);
    }

    private void Copy(byte[] target, int pitch, int dx, int dy, int tx, int ty, RdpRegion clip)
    {
        static byte Color(double value) => (byte)Math.Clamp((int)Math.Round(value / 32), 0, 255);
        for (int y = Math.Max(ty, clip.Y); y < Math.Min(ty + 64, clip.Y + clip.Height); y++)
        for (int x = Math.Max(tx, clip.X); x < Math.Min(tx + 64, clip.X + clip.Width); x++)
        {
            int at = (y - ty) * 64 + x - tx, dst = ((y + dy) * pitch + dx + x) * 4;
            double luma = channels[0][at] + 4096, cb = channels[1][at], cr = channels[2][at];
            target[dst] = Color(luma + 1.769905 * cb + 0.000013 * cr);
            target[dst + 1] = Color(luma - 0.343730 * cb - 0.714401 * cr);
            target[dst + 2] = Color(luma + 1.402525 * cr);
            target[dst + 3] = 255;
        }
    }

    internal void Decode(PacketReader input, byte[] output, int pitch, RdpRegion bounds)
    {
        bool frame = false, ended = false;
        int remaining = 0, budget = 8192, operations = 0;
        RdpRegion[]? regions = null;
        while (input.Remaining > 0)
        {
            int type = input.U16();
            var p = Block(input);
            if (type is >= 0xccc3 and <= 0xccc7)
                p.Expect([1, type == 0xccc3 ? (byte)255 : (byte)0]);
            switch (type)
            {
                case 0xccc0 when !frame: p.Expect([0xCA, 0xAC, 0xCC, 0xCA, 0, 1]); break;
                case 0xccc1 when !frame: p.Expect([1, 1, 0, 1]); break;
                case 0xccc2 when !frame: p.Expect([1, 0]); p.Take(4); break;
                case 0xccc3 when !frame: p.Expect([0, 64, 0]); p.U16(); break;
                case 0xccc4 when !frame:
                    frame = true;
                    p.U32(); remaining = p.U16();
                    break;
                case 0xccc6 when frame && !ended && remaining > 0 && regions is null:
                    p.Byte();
                    int count = p.U16();
                    if (count > 4096) throw Bad();
                    regions = count == 0 ? [new(0, 0, bounds.Width, bounds.Height)] : new RdpRegion[count];
                    for (int i = 0; i < count; i++)
                    {
                        var r = new RdpRegion(p.U16(), p.U16(), p.U16(), p.U16());
                        if (r.Width > bounds.Width - r.X || r.Height > bounds.Height - r.Y || r.IsEmpty) throw Bad();
                        regions[i] = r;
                    }
                    p.Expect([0xc1, 0xca, 1, 0]);
                    break;
                case 0xccc7 when frame && !ended && regions is not null:
                    p.Expect([0xc2, 0xca, 0, 0]);
                    int mode = (p.U16() >> 10) & 15;
                    int tables = p.Byte();
                    if (mode is not (1 or 4) || tables == 0 || p.Byte() != 64) throw Bad();
                    int tiles = p.U16();
                    uint byteCount = p.U32();
                    var quant = p.Take(5 * tables);
                    if (byteCount != p.Remaining || (budget -= tiles) < 0 ||
                        (operations += tiles * regions.Length) > 4_000_000) throw Bad();
                    int copied = 0;
                    for (int tile = 0; tile < tiles; tile++)
                    {
                        if (p.U16() != 0xcac3) throw Bad();
                        var t = Block(p);
                        var ids = t.Take(3).Span;
                        int tx = t.U16() * 64, ty = t.U16() * 64;
                        if (tx >= bounds.Width || ty >= bounds.Height) throw Bad();
                        var sizes = new[] { t.U16(), t.U16(), t.U16() };
                        for (int c = 0; c < 3; c++)
                        {
                            if (ids[c] >= tables) throw Bad();
                            DecodeComponent(t.Take(sizes[c]).Span, channels[c], quant.Span.Slice(ids[c] * 5, 5), mode == 4);
                        }
                        t.End();
                        foreach (var rect in regions)
                        {
                            if (rect.X >= tx + 64 || rect.Y >= ty + 64 || rect.X + rect.Width <= tx || rect.Y + rect.Height <= ty) continue;
                            if (++copied > 32768) throw Bad();
                            Copy(output, pitch, bounds.X, bounds.Y, tx, ty, rect);
                        }
                    }
                    regions = null;
                    remaining--;
                    break;
                case 0xccc5 when frame && !ended && remaining == 0 && regions is null:
                    ended = true;
                    break;
                default: throw Bad();
            }
            p.End();
        }
        if (!ended) throw Bad();
    }

    private static PacketReader Block(PacketReader p)
    {
        uint bytes = p.U32();
        if (bytes < 6 || bytes - 6 > p.Remaining) throw Bad();
        return new PacketReader(p.Take((int)bytes - 6));
    }
}
