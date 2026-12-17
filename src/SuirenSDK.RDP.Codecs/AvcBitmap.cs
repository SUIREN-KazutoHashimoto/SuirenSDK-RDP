namespace SuirenSDK.RDP;

// AVC420 and AVC444 v1/v2, MS-RDPEGFX 2.2.4.4-5 and 3.3.8.3. Each surface owns
// one decoder. MAIN and AUX are successive pictures in the same Annex B stream.
internal interface IAvcDecoder : IDisposable
{
    byte[] Decode(ReadOnlyMemory<byte> picture);
}

internal sealed class AvcBitmap(int width, int height, Func<int, int, IAvcDecoder> create) : IDisposable
{
    private readonly int stride = (width + 15) & ~15, rows = (height + 15) & ~15;
    private IAvcDecoder? decoder;
    // Keep the original main-view samples per pixel. A later refinement may
    // cover a different set of rectangles, even within the same macroblock.
    private byte[]? main;
    private sealed record View(RdpRegion[] Regions, ReadOnlyMemory<byte> Picture);
    private static InvalidDataException Invalid() => new("Invalid AVC graphics update.");

    internal void Apply(PacketReader p, bool fullChroma, RdpRegion bounds, byte[] target,
        Action<RdpRegion> mark, Action<int> charge, bool version2 = false)
    {
        View Read(PacketReader packet)
        {
            uint count = packet.U32();
            if (count > 4096 || count * 10 >= packet.Remaining) throw Invalid();
            var regions = new RdpRegion[count];
            for (int i = 0; i < count; i++)
            {
                int x = packet.U16(), y = packet.U16(), right = packet.U16(), bottom = packet.U16();
                if (x < bounds.X || y < bounds.Y || right <= x || bottom <= y ||
                    right > bounds.X + bounds.Width || bottom > bounds.Y + bounds.Height) throw Invalid();
                charge((right - x) * (bottom - y));
                regions[i] = new(x, y, right - x, bottom - y);
            }
            packet.Take((int)count * 2); // Quantization and quality are informational.
            charge(stride * rows);
            var picture = packet.Take(packet.Remaining);
            if (picture.Length < 5 || picture.Span.IndexOfAnyExcept((byte)0) is not (2 or 3) ||
                picture.Span[picture.Span[2] == 0 ? 3 : 2] != 1) throw Invalid();
            return new(regions, picture);
        }

        View? luma = null, chroma = null;
        if (!fullChroma) luma = Read(p);
        else
        {
            uint header = p.U32();
            int mode = (int)(header >> 30), length = (int)(header & 0x3fffffff);
            if (mode == 3 || (mode == 2) != (length == 0)) throw Invalid();
            if (mode != 2) luma = Read(new(p.Take(length)));
            if (mode != 1) chroma = Read(p);
        }
        p.End();
        decoder ??= create(stride, rows);
        if (luma is not null) Paint(luma, false);
        if (chroma is not null) Paint(chroma, true);

        void Paint(View view, bool auxiliary)
        {
            if (auxiliary && main is null) throw Invalid();
            var samples = decoder.Decode(view.Picture);
            try
            {
                if (samples.Length != stride * rows * 3 / 2) throw Invalid();
                main ??= new byte[width * height * 4];
                foreach (var r in view.Regions)
                {
                    for (int y = r.Y; y < r.Y + r.Height; y++)
                    for (int x = r.X; x < r.X + r.Width; x++)
                    {
                        int i = (y * width + x) * 4;
                        int uv = (rows + (y >> 1)) * stride + (x & ~1);
                        int value, u, v;
                        if (!auxiliary)
                        {
                            value = main[i] = samples[y * stride + x];
                            u = main[i + 1] = samples[uv];
                            v = main[i + 2] = samples[uv + 1];
                            main[i + 3] = 1;
                        }
                        else
                        {
                            if (main[i + 3] == 0) throw Invalid();
                            value = main[i];
                            if (version2)
                            {
                                // MS-RDPEGFX 3.3.8.3.3. Odd columns come from the two halves
                                // of Y. Even columns on odd rows alternate NV12 U/V lanes.
                                int odd = y * stride + x / 2;
                                int even = (rows + y / 2) * stride + (x / 4) * 2 + (x / 2 & 1);
                                int half = stride / 2;
                                if ((x & 1) != 0) { u = samples[odd]; v = samples[odd + half]; }
                                else if ((y & 1) != 0) { u = samples[even]; v = samples[even + half]; }
                                else
                                {
                                    u = Reverse(main[i+1],samples[odd],samples[even],samples[odd+stride]);
                                    v = Reverse(main[i+2],samples[odd+half],samples[even+half],samples[odd+stride+half]);
                                }
                            }
                            else
                            {
                                // B4/B5 alternate every eight scanlines. B6/B7
                                // supply the odd samples on even scanlines.
                                int b4 = ((y & ~15) + ((y & 15) >> 1)) * stride + x;
                                int b5 = b4 + 8 * stride;
                                if ((y & 1) != 0) { u = samples[b4]; v = samples[b5]; }
                                else if ((x & 1) != 0) { u = samples[uv]; v = samples[uv + 1]; }
                                else
                                {
                                    u = Reverse(main[i + 1], samples[uv], samples[b4], samples[b4 + 1]);
                                    v = Reverse(main[i + 2], samples[uv + 1], samples[b5], samples[b5 + 1]);
                                }
                            }
                        }
                        u -= 128; v -= 128;
                        // Full-range BT.709, fixed point with 14 fractional bits.
                        target[i] = Clip(value + ((30402 * u + 8192) >> 14));
                        target[i + 1] = Clip(value - ((3069 * u + 7670 * v + 8192) >> 14));
                        target[i + 2] = Clip(value + ((25802 * v + 8192) >> 14));
                        target[i + 3] = 255;
                    }
                    mark(r);
                }
            }
            finally { Array.Clear(samples); }
        }
    }

    private static int Reverse(int original, int right, int below, int diagonal)
    {
        int result = 4 * original - right - below - diagonal;
        return Math.Abs(result - original) < 30 ? original : Clip(result);
    }

    private static byte Clip(int x) => (byte)Math.Clamp(x, 0, 255);

    public void Dispose()
    {
        if (main is not null) Array.Clear(main);
        main = null;
        decoder?.Dispose();
        decoder = null;
    }
}
