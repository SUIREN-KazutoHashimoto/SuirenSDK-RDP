using System.Buffers.Binary;
using System.Numerics;

namespace SuirenSDK.RDP;

// MS-RDPEGFX 2.2.4.1. These caches live only for the negotiated channel.
internal sealed class ClearBitmap
{
    // MS-RDPEGFX Example 5: a cached glyph is a linear pixel stream.
    // Each destination rectangle supplies its own row width.
    private readonly Dictionary<int, byte[]> glyphs = [];
    private readonly uint[]?[] bars = new uint[32768][], shortBars = new uint[16384][];
    private int barIndex, shortIndex, sequence;

    private static readonly object diagnosticKey = new();
    internal static string? Diagnostic(InvalidDataException error) => error.Data[diagnosticKey] as string;
    private static InvalidDataException Bad(string check)
    {
        var error = new InvalidDataException("Invalid ClearCodec stream.");
        error.Data[diagnosticKey] = check;
        return error;
    }
    private static uint Color(PacketReader p) => (uint)(p.Byte() | p.Byte() << 8 | p.Byte() << 16) | 0xff000000u;
    internal static int Run(PacketReader p, int remaining, string check = "AlphaRun")
    {
        uint value = (uint)p.Byte();
        if (value == 255)
        {
            value = (uint)p.U16();
            if (value == 65535) value = p.U32();
        }
        if (value > remaining) throw Bad(check);
        return (int)value;
    }

    private static void Put(byte[] data, int index, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(index * 4), value);

    internal byte[] Decode(PacketReader p, int width, int height)
    {
        int area = width * height, flags = p.Byte();
        if (flags > 7 || (flags & 3) == 2) throw Bad("ClearCodecFlags");
        if (p.Byte() != sequence) throw Bad("ClearCodecSequence");
        sequence = (sequence + 1) & 255;
        if ((flags & 4) != 0) barIndex = shortIndex = 0;
        int glyph = (flags & 1) != 0 ? p.U16() : -1;
        if (glyph >= 4000) throw Bad("ClearCodecGlyphIndex");
        if (glyph >= 0 && area > 1024) throw Bad("ClearCodecGlyphArea");
        if ((flags & 2) != 0)
        {
            if (!glyphs.TryGetValue(glyph, out var cached)) throw Bad("ClearCodecGlyphMiss");
            if (cached.Length != area * 4) throw Bad("ClearCodecGlyphSize");
            p.End();
            return cached;
        }
        int a = (int)p.U32(), b = (int)p.U32(), c = (int)p.U32();
        var residual = new PacketReader(p.Take(a));
        var bands = new PacketReader(p.Take(b));
        var parts = new PacketReader(p.Take(c));
        p.End();
        if (a == 0 && b == 0 && c == 0) throw Bad("ClearCodecLayers");
        byte[] pixels = new byte[area * 4];
        int index = 0;
        while (residual.Remaining != 0)
        {
            uint color = Color(residual);
            int n = Run(residual, area - index, "ClearCodecResidual");
            if (n == 0) throw Bad("ClearCodecResidual");
            for (int j = 0; j < n; j++) Put(pixels, index++, color);
        }
        // MS-RDPEGFX 2.2.4.1.1.1: the residual can be a row-major prefix.
        // Track only its missing suffix. Overlapping layers must not conceal
        // holes, and an NSCodec pixel may have zero alpha.
        System.Collections.BitArray? suffix = index > 0 && index < area
            ? new System.Collections.BitArray(area - index) : null;
        void Overlay(int offset, uint color)
        {
            Put(pixels, offset, color);
            if (suffix != null && offset >= index) suffix[offset - index] = true;
        }

        int budget = 4 * DecodeLimits.MaxPixels;
        while (bands.Remaining > 0)
        {
            int left = bands.U16(), right = bands.U16(), top = bands.U16(), bottom = bands.U16();
            int h = bottom - top + 1;
            // MS-RDPEGFX 2.2.4.1.1.2.1: both end coordinates are inclusive.
            if (left > right || right >= width || h is < 1 or > 52 || bottom >= height ||
                (budget -= (right - left + 1) * h) < 0) throw Bad("ClearCodecBand");
            uint background = Color(bands);
            for (int x = left; x <= right; x++)
            {
                uint[] bar = Column(bands, h, background);
                for (int row = 0; row < h; row++) Overlay((row + top) * width + x, bar[row]);
            }
        }
        while (parts.Remaining != 0)
        {
            int left = parts.U16(), top = parts.U16(), w = parts.U16(), h = parts.U16();
            uint size = parts.U32();
            int codec = parts.Byte();
            if (w == 0 || h == 0 || w > width - left || h > height - top ||
                size > w * h * 3 || (budget -= w * h) < 0) throw Bad("ClearCodecSubcodec");
            var payload = new PacketReader(parts.Take((int)size));
            int count = 0;
            void Pixel(uint color)
            {
                if (count >= w * h) throw Bad("ClearCodecSubcodec");
                Overlay((top + count / w) * width + left + count % w, color);
                count++;
            }

            if (codec == 0)
            {
                while (payload.Remaining != 0) Pixel(Color(payload));
            }
            else if (codec == 1)
            {
                NsBitmap.Decode(payload, w, h, Pixel);
            }
            else if (codec == 2)
            {
                int n = payload.Byte();
                if (n is < 1 or > 127) throw Bad("ClearCodecRlex");
                var palette = new uint[n];
                for (int i = 0; i < n; i++) palette[i] = Color(payload);
                int widthBits = 32 - BitOperations.LeadingZeroCount((uint)n - 1);
                while (payload.Remaining > 0)
                {
                    int packed = payload.Byte();
                    int end = packed & ((1 << widthBits) - 1), start = end - (packed >> widthBits);
                    if (start < 0 || end >= n) throw Bad("ClearCodecRlex");
                    int repetitions = Run(payload, w * h - count, "ClearCodecRlex");
                    for (int i = 0; i < repetitions; i++) Pixel(palette[start]);
                    for (int i = start; i <= end; i++) Pixel(palette[i]);
                }
            }
            else throw new RdpUnsupportedException($"Unsupported ClearCodec subcodec. Id={codec}.");
            if (count != w * h) throw Bad("ClearCodecSubcodec");
        }
        if (suffix != null && !suffix.HasAllSet()) throw Bad("ClearCodecResidual");
        if (glyph >= 0) glyphs[glyph] = pixels;
        return pixels;
    }

    private uint[] Column(PacketReader p, int height, uint background)
    {
        int code = p.U16();
        if ((code & 0x8000) != 0)
        {
            var found = bars[code & 0x7fff];
            if (found is null || found.Length != height) throw Bad("ClearCodecBarCache");
            return found;
        }
        int y;
        uint[] stripe;
        if ((code & 0x4000) != 0)
        {
            stripe = shortBars[code & 0x3fff] ?? throw Bad("ClearCodecBarCache");
            y = p.Byte();
        }
        else
        {
            y = code & 255;
            int end = code >> 8;
            if (end < y || end > height) throw Bad("ClearCodecBar");
            stripe = new uint[end - y];
            for (int i = 0; i < stripe.Length; i++) stripe[i] = Color(p);
            shortBars[shortIndex] = stripe;
            shortIndex = (shortIndex + 1) % shortBars.Length;
        }
        if (y > height - stripe.Length) throw Bad("ClearCodecBar");
        var bar = new uint[height];
        Array.Fill(bar, background);
        stripe.CopyTo(bar, y);
        bars[barIndex] = bar;
        barIndex = (barIndex + 1) % bars.Length;
        return bar;
    }

    internal void Clear()
    {
        foreach (var glyph in glyphs.Values) Array.Clear(glyph);
        glyphs.Clear();
        foreach (var bar in bars) if (bar is not null) Array.Clear(bar);
        foreach (var bar in shortBars) if (bar is not null) Array.Clear(bar);
        Array.Clear(bars); Array.Clear(shortBars);
        barIndex = shortIndex = sequence = 0;
    }
}
