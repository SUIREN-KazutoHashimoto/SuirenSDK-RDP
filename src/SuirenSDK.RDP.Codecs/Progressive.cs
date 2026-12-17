namespace SuirenSDK.RDP;

// MS-RDPEGFX 2.2.4.2, 3.3.8.2. A tile stores dequantized coefficients in
// stream order. Inversion uses a scratch copy so upgrades keep the reference.
internal sealed partial class RemoteFx
{
    private sealed class Tile(bool reduced)
    {
        internal bool Reduced = reduced;
        internal uint? Context;
        internal void DropUpgrade()
        {
            Context = null;
            Array.Clear(Signs);
            Array.Clear(Precision);
        }
        internal readonly short[] Reference = new short[3 * 4096];
        internal readonly sbyte[] Signs = new sbyte[3 * 4096];
        internal readonly byte[] Precision = new byte[30];
        internal void Clear()
        {
            Array.Clear(Reference);
            DropUpgrade();
        }
    }

    // MS-RDPEGFX 3.3.1.2–3. Sign/precision state belongs to an encoding
    // context. The latest sub-band reference survives until surface deletion.
    private readonly Dictionary<(int Surface, int X, int Y), Tile> history = [];
    private readonly HashSet<Tile> currentFrame = [];

    internal void EndFrame() => currentFrame.Clear();

    internal void Forget(int? surface = null, uint? context = null)
    {
        foreach (var key in history.Keys.ToArray())
        {
            if (surface.HasValue && key.Surface != surface) continue;
            var tile = history[key];
            if (context.HasValue)
            {
                if (tile.Context == context) tile.DropUpgrade();
                continue;
            }
            currentFrame.Remove(tile);
            tile.Clear();
            history.Remove(key);
        }
        foreach (var channel in channels) Array.Clear(channel);
        Array.Clear(scratch);
    }

    private ref struct ZeroRun(ReadOnlySpan<byte> data)
    {
        private GraphicsBits bits = new(data);
        private int state = 8, zeroes;
        private bool symbol;

        internal int Next(int width)
        {
            if (zeroes > 0) { zeroes--; return 0; }
            if (!symbol)
            {
                int k = state >> 3;
                if (bits.Read(1) == 0)
                {
                    zeroes = (1 << k) - 1;
                    state = Math.Min(80, state + 4);
                    return 0;
                }
                symbol = true;
                zeroes = bits.Read(k);
                state = Math.Max(0, state - 6);
                if (zeroes > 0) { zeroes--; return 0; }
            }
            symbol = false;
            bool negative = bits.Read(1) != 0;
            int magnitude = 1;
            while (magnitude < (1 << width) - 1 && bits.Read(1) == 0) magnitude++;
            return negative ? -magnitude : magnitude;
        }
    }

    private void ProgressiveComponent(Tile tile, int component, ReadOnlySpan<byte> baseTable, ReadOnlySpan<byte> extra,
        ReadOnlySpan<byte> input, ReadOnlySpan<byte> raw, bool delta, bool upgrade, ref string check)
    {
        var output = channels[component];
        var previous = tile.Reference.AsSpan(4096 * component, 4096);
        var signs = tile.Signs.AsSpan(4096 * component, 4096);
        var shifts = tile.Precision.AsSpan(10 * component, 10);
        ReadOnlySpan<int> lengths = tile.Reduced ?
            [1023,1023,961,272,272,256,72,72,64,81] : [1024,1024,1024,256,256,256,64,64,64,64];
        ReadOnlySpan<byte> indices = [7,8,9,4,5,6,1,2,3,0];
        if (!upgrade)
        {
            check = "Rlgr";
            Entropy(input, output, false);
            for (int j = 4096 - lengths[9] + 1; j < 4096; j++) output[j] += output[j - 1];
        }
        var runs = new ZeroRun(input);
        var bits = new GraphicsBits(raw);
        int cursor = 0;
        for (int band = 0; band < 10; band++)
        {
            int q = indices[band], bit = (q & 1) * 4;
            check = "Quantizer";
            int factor = (baseTable[q >> 1] >> bit) & 15;
            int extraBits = extra.IsEmpty ? 0 : (extra[q >> 1] >> bit) & 15;
            if (factor < 1 || extraBits > 8) throw Bad();
            int shift = factor + extraBits - 1;
            int width = shifts[band] - shift;
            if (upgrade && width is < 0 or > 8)
            {
                check = "Precision";
                throw Bad();
            }
            shifts[band] = (byte)shift;
            int stop = cursor + lengths[band];
            for (; cursor < stop; cursor++)
            {
                int value = output[cursor];
                if (upgrade)
                {
                    if (width == 0) { output[cursor] = previous[cursor]; continue; }
                    if (band != 9 && signs[cursor] == 0)
                    {
                        check = "Srl";
                        value = runs.Next(width);
                    }
                    else
                    {
                        check = "Raw";
                        value = bits.Read(width);
                        if (band != 9) value *= signs[cursor];
                    }
                }
                if (!upgrade || signs[cursor] == 0) signs[cursor] = (sbyte)Math.Sign(value);
                int baseline = upgrade || delta ? previous[cursor] : 0;
                output[cursor] = previous[cursor] = (short)(baseline + (value << shift));
            }
        }
        Inverse(output, tile.Reduced);
    }

    private void Restore(Tile tile)
    {
        for (int c = 0; c < 3; c++)
        {
            int[] output = channels[c];
            for (int i = 0; i < 4096; i++) output[i] = tile.Reference[4096 * c + i];
            Inverse(output, tile.Reduced);
        }
    }

    private void Inverse(int[] output, bool reduced)
    {
        if (reduced)
        {
            InvertOdd(output.AsSpan(3807), 9, 8);
            InvertOdd(output.AsSpan(3007), 17, 16);
            InvertOdd(output, 33, 31);
        }
        else
        {
            Invert(output.AsSpan(3840), 8);
            Invert(output.AsSpan(3072), 16);
            Invert(output, 32);
        }
    }

    // In the last inverse pass the missing final high coefficient is zero.
    // The extrapolated 65th sample is needed for interpolation only.
    private void InvertOdd(Span<int> block, int low, int high)
    {
        int size = low + high, cross = low * high;
        var temp = scratch.AsSpan();
        for (int y = 0; y < low; y++)
            OddLine(block[(cross * 2 + high * high + y * low)..], block[(y * high)..], temp[(y * size)..], 1, low, high);
        for (int y = 0; y < high; y++)
            OddLine(block[(cross + y * low)..], block[(cross * 2 + y * high)..], temp[((low + y) * size)..], 1, low, high);
        for (int x = 0; x < size; x++)
            OddLine(temp[x..], temp[(low * size + x)..], block[x..], size, low, high);
    }

    private static void OddLine(ReadOnlySpan<int> l, ReadOnlySpan<int> h, Span<int> dst, int step, int low, int high)
    {
        int left = h[0], previous = 0;
        for (int i = 0; i < low; i++)
        {
            int right = i < high ? h[i * step] : low == high + 1 ? left : 0;
            int even = l[i * step] - ((left + right + 1) >> 1);
            if (i > 0) dst[(2 * i - 1) * step] = 2 * left + ((previous + even) >> 1);
            if (2 * i < low + high) dst[2 * i * step] = even;
            previous = even;
            left = right;
        }
    }

    private static readonly object progressiveKey = new();
    internal static string? ProgressiveDiagnostic(InvalidDataException error) => error.Data[progressiveKey] as string;

    internal void Progressive(PacketReader input, int surface, uint context, byte[] data, int width, int height,
        Action<RdpRegion> mark, Action<int> charge)
    {
        string check = "Frame";
        try { DecodeProgressive(input, surface, context, data, width, height, mark, charge, ref check); }
        catch (InvalidDataException error)
        {
            error.Data[progressiveKey] = "Progressive" + check;
            throw;
        }
    }

    private void DecodeProgressive(PacketReader input, int surface, uint context, byte[] data, int width, int height,
        Action<RdpRegion> mark, Action<int> charge, ref string check)
    {
        bool started = false, ended = false;
        int regions = 0, operations = 0;
        while (input.Remaining > 0)
        {
            check = "Block";
            int type = input.U16();
            var p = Block(input);
            // MS-RDPEGFX 2.2.4.2.1.1–5. Respect the block boundary even
            // when ignoring a misplaced sync or a region outside the frame.
            check = "Frame";
            switch (type)
            {
                case 0xccc0 when started: continue;
                case 0xccc0: p.Take(6); break;
                case 0xccc3:
                    p.Byte();
                    if (p.U16() != 64) throw Bad();
                    p.Byte();
                    break;
                case 0xccc1 when !started:
                    started = true;
                    p.U32(); regions = p.U16();
                    break;
                // The advertised region count can exceed the actual count.
                case 0xccc2 when started: ended = true; break;
                case 0xccc4 when !started || ended: continue;
                case 0xccc4 when regions > 0:
                {
                    check = "Region";
                    if (p.Byte() != 64) throw Bad();
                    int count = p.U16(), quant = p.Byte(), prog = p.Byte();
                    bool reduced = (p.Byte() & 1) != 0;
                    int n = p.U16();
                    uint byteCount = p.U32();
                    if (count is < 1 or > 4096 || quant > 7 || n > 8192 || (operations += count * n) > 4_000_000)
                        throw Bad();
                    check = "Rectangle";
                    var clips = new RdpRegion[count];
                    for (int i = 0; i < count; i++)
                    {
                        var r = new RdpRegion(p.U16(), p.U16(), p.U16(), p.U16());
                        if (r.Width > width - r.X || r.Height > height - r.Y || r.IsEmpty) throw Bad();
                        clips[i] = r;
                    }
                    check = "Region";
                    var tables = p.Take(quant * 5).Span;
                    var refinements = p.Take(prog * 16).Span;
                    if (byteCount != p.Remaining) throw Bad();
                    var rendered = new HashSet<Tile>();
                    for (int i = 0; i < n; i++)
                    {
                        check = "Tile";
                        charge(4096);
                        int kind = p.U16();
                        if (kind is < 0xccc5 or > 0xccc7) throw Bad();
                        bool upgrade = kind == 0xccc7;
                        var t = Block(p);
                        var ids = t.Take(3).Span;
                        int x = t.U16() * 64, y = t.U16() * 64;
                        if (x >= width || y >= height) throw Bad();
                        bool delta = !upgrade && (t.Byte() & 1) != 0;
                        int quality = kind == 0xccc5 ? 255 : t.Byte();
                        int[] sizes = upgrade ? [t.U16(),t.U16(),t.U16(),t.U16(),t.U16(),t.U16()] :
                            [t.U16(),t.U16(),t.U16(),t.U16()];
                        check = "Quantizer";
                        if (quality != 255 && quality >= prog) throw Bad();
                        var key = (surface, x, y);
                        check = upgrade ? "UpgradeContext" : delta ? "Difference" : "History";
                        if (!history.TryGetValue(key, out var tile))
                        {
                            if (delta || upgrade || history.Count >= 4096) throw Bad();
                            history[key] = tile = new(reduced);
                        }
                        if ((upgrade && tile.Context != context) || ((upgrade || delta) && tile.Reduced != reduced))
                            throw Bad();
                        tile.Reduced = reduced;
                        tile.Context = context;
                        for (int c = 0; c < 3; c++)
                        {
                            check = "Quantizer";
                            if (ids[c] >= quant) throw Bad();
                            check = upgrade ? "Upgrade" : delta ? "DeltaData" : "FirstPass";
                            var extra = quality == 255 ? default : refinements.Slice(quality * 16 + 1 + c * 5, 5);
                            var first = t.Take(sizes[upgrade ? c * 2 : c]).Span;
                            var raw = upgrade ? t.Take(sizes[c * 2 + 1]).Span : default;
                            ProgressiveComponent(tile, c, tables.Slice(ids[c] * 5, 5), extra, first, raw, delta, upgrade, ref check);
                        }
                        check = "Tile";
                        if (!upgrade) t.Take(sizes[3]);
                        t.End();
                        currentFrame.Add(tile);
                        rendered.Add(tile);
                        PaintTile(data, width, x, y, clips, mark, charge);
                    }

                    // Regions in one graphics frame may reuse tiles sent in
                    // earlier regions, including in a preceding WIRE_TO_SURFACE_2.
                    // Reconstruct only the newly exposed pixels. Never copy
                    // stale frame contents from the persistent diff history.
                    check = "SharedRegion";
                    if (currentFrame.Count > rendered.Count)
                    {
                        foreach (var clip in clips)
                        for (int y = clip.Y & ~63; y < clip.Y + clip.Height; y += 64)
                        for (int x = clip.X & ~63; x < clip.X + clip.Width; x += 64)
                        {
                            if (++operations > 4_000_000) throw Bad();
                            if (!history.TryGetValue((surface, x, y), out var tile) ||
                                !currentFrame.Contains(tile) || !rendered.Add(tile)) continue;
                            if ((operations += count) > 4_000_000) throw Bad();
                            charge(4096);
                            Restore(tile);
                            PaintTile(data, width, x, y, clips, mark, charge);
                        }
                    }
                    regions--;
                    break;
                }
                default: throw Bad();
            }
            p.End();
        }
        check = "Frame";
        if (!ended) throw Bad();
    }

    private void PaintTile(byte[] data, int width, int x, int y, RdpRegion[] clips,
        Action<RdpRegion> mark, Action<int> charge)
    {
        foreach (var clip in clips)
        {
            int left = Math.Max(x, clip.X), top = Math.Max(y, clip.Y);
            int w = Math.Min(x + 64, clip.X + clip.Width) - left;
            int h = Math.Min(y + 64, clip.Y + clip.Height) - top;
            if (w <= 0 || h <= 0) continue;
            charge(w * h);
            Copy(data, width, 0, 0, x, y, clip);
            mark(new(left, top, w, h));
        }
    }
}
