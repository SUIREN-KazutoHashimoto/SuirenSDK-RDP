namespace SuirenSDK.RDP;

// MS-RDPEGDI 2.2.2.5.1, 3.1.9. Lossless, non-subsampled RDP 6 bitmap planes.
// Planes arrive bottom-up in A/R/G/B order. One scanline suffices for delta reconstruction.
internal static class PlanarBitmap
{
    internal static void Decode(PacketReader data, int width, int height, byte[] dest, int visibleWidth, int visibleHeight)
    {
        int header = data.Byte();
        if ((header & 0xcf) != 0)
            throw new RdpUnsupportedException("Lossy or subsampled planes were not negotiated.");
        bool rle = (header & 0x10) != 0, opaque = (header & 0x20) != 0;
        if (!rle)
        {
            // Raw planes are contiguous. Interleave the visible area in one pass without
            // allocating a scanline or touching padding at the right and bottom edges.
            int size = checked(width * height);
            var a = opaque ? default : data.Take(size).Span;
            var r = data.Take(size).Span;
            var g = data.Take(size).Span;
            var b = data.Take(size).Span;
            for (int y = 0; y < visibleHeight; ++y)
            {
                int pos = (height - y - 1) * width;
                var row = dest.AsSpan(y * visibleWidth * 4, visibleWidth * 4);
                for (int x = 0; x < visibleWidth; x++, pos++)
                {
                    row[x * 4] = b[pos];
                    row[x * 4 + 1] = g[pos];
                    row[x * 4 + 2] = r[pos];
                    row[x * 4 + 3] = opaque ? (byte)255 : a[pos];
                }
            }
            if (data.Remaining == 1) data.Byte();
            return;
        }
        var line = new byte[width];
        if (opaque) for (int i = 3; i < dest.Length; i += 4) dest[i] = 255;
        for (int channel = opaque ? 2 : 3; channel >= 0; channel--)
        for (int row = 0; row < height; row++)
        {
            DecodeLine(data, line, row != 0);
            int y = height - row - 1;
            if (y >= visibleHeight) continue;
            for (int x = 0; x < visibleWidth; x++)
                dest[(y * visibleWidth + x) * 4 + channel] = line[x];
        }
    }

    private static void DecodeLine(PacketReader data, Span<byte> line, bool delta)
    {
        int x = 0, value = 0;
        while (x < line.Length)
        {
            int control = data.Byte(), raw = control >> 4, run = control & 15;
            if (run is 1 or 2) { run = run * 16 + raw; raw = 0; }
            if (raw + run == 0 || raw + run > line.Length - x)
                throw new InvalidDataException("Invalid planar run length.");
            for (int i = 0; i < raw + run; i++, x++)
            {
                if (i < raw) value = data.Byte();
                int change = (value >> 1) ^ -(value & 1);
                line[x] = unchecked((byte)(delta ? line[x] + change : value));
            }
        }
    }
}
