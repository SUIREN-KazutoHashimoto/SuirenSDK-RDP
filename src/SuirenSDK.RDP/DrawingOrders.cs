namespace SuirenSDK.RDP;

// MS-RDPEGDI primary OpaqueRect, MemBlt and secondary revision 1 bitmap cache.
// Each activation owns the order history, desktop and cache. No persistent storage.
internal sealed class DrawingOrders(RdpSessionInfo info, Queue<RdpEvent>? windows = null)
{
    internal const int Slots = 128;
    internal static int CellSize(int bank, int bpp) => (256 << (2 * bank)) * (bpp / 8);
    private readonly RdpBitmap?[,] cache = new RdpBitmap[3, Slots];
    private readonly RdpDesktopBuffer desktop = new(info);
    private readonly int[] clip = new int[4], fill = new int[7], blit = new int[9];
    private int kind = -1;

    internal void Remember(RdpBitmap update) => desktop.Apply(update);

    internal IReadOnlyList<RdpBitmap> Decode(PacketReader p, int count)
    {
        if (count is < 1 or > 1024) throw new InvalidDataException("Invalid drawing order count.");
        int budget = 4194304;
        var rectangles = new List<RdpBitmap>();
        for (int n = 0; n < count; n++)
        {
            int flags = p.Byte();
            if (flags == 0x2e && windows is not null)
            {
                RemoteProgram.Window(p, windows);
                continue;
            }
            if (!info.DrawingOrdersEnabled && windows is not null) throw new RdpUnsupportedException("Drawing orders disabled.");
            if ((flags & 1) == 0) throw new RdpUnsupportedException("Alternate secondary order.");
            if ((flags & 2) != 0)
            {
                Cache(p, ref budget);
                continue;
            }
            if ((flags & 8) != 0) kind = p.Byte();
            if (kind is not (10 or 13)) throw new RdpUnsupportedException("Unexpected primary drawing order.");
            bool copy = kind == 13;
            int fieldBytes = (copy ? 2 : 1) - (flags >> 6);
            int fields = fieldBytes switch
            {
                2 => p.U16(), 1 => p.Byte(), 0 => 0,
                _ => throw new InvalidDataException("Invalid order field mask.")
            };
            if (fields > (copy ? 511 : 127)) throw new InvalidDataException("Invalid order fields.");
            bool bounded = (flags & 4) != 0, delta = (flags & 16) != 0;
            if (bounded && (flags & 32) == 0)
            {
                int bounds = p.Byte();
                for (int i = 0; i < 4; i++)
                {
                    if ((bounds & (1 << i)) != 0) clip[i] = (short)p.U16();
                    else if ((bounds & (16 << i)) != 0) clip[i] = Coordinate(p, clip[i], true);
                }
            }
            var state = copy ? blit : fill;
            for (int i = 0; i < state.Length; i++)
            {
                if ((fields & (1 << i)) == 0) continue;
                if (copy && i is 0 or 8) state[i] = p.U16();
                else if (copy ? i == 5 : i >= 4) state[i] = p.Byte();
                else state[i] = Coordinate(p, state[i], delta);
            }
            int offset = copy ? 1 : 0;
            int x = state[offset], y = state[offset + 1], w = state[offset + 2], h = state[offset + 3];
            if (w < 0 || h < 0) throw new InvalidDataException("Invalid drawing dimensions.");
            int left = Math.Max(x, 0), top = Math.Max(y, 0);
            int right = Math.Min(x + w, info.Width), bottom = Math.Min(y + h, info.Height);
            if (bounded)
            {
                left = Math.Max(left, clip[0]); top = Math.Max(top, clip[1]);
                right = Math.Min(right, clip[2] + 1); bottom = Math.Min(bottom, clip[3] + 1);
            }
            if (right <= left || bottom <= top) continue;
            w = right - left; h = bottom - top;
            if ((budget -= w * h) < 0) throw new InvalidDataException("Drawing pixel budget exceeded.");
            var pixels = new byte[w * h * 4];
            if (copy) Copy(pixels, left, top, w, h, left - x, top - y);
            else
            {
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = (byte)fill[6]; pixels[i + 1] = (byte)fill[5];
                    pixels[i + 2] = (byte)fill[4]; pixels[i + 3] = 255;
                }
            }
            var rectangle = new RdpBitmap(left, top, w, h, pixels);
            Remember(rectangle);
            rectangles.Add(rectangle);
        }
        p.End();
        return rectangles;
    }

    private static int Coordinate(PacketReader p, int previous, bool delta)
    {
        int value = delta ? previous + (sbyte)p.Byte() : (short)p.U16();
        if (value is < short.MinValue or > short.MaxValue) throw new InvalidDataException("Invalid order coordinate.");
        return value;
    }

    private void Copy(Span<byte> dest, int x, int y, int w, int h, int dx, int dy)
    {
        int bank = blit[0] & 255, slot = blit[8], rop = blit[5];
        if (bank >= 3 || slot >= Slots || cache[bank, slot] is not { } source)
            throw new InvalidDataException("Invalid bitmap cache reference.");
        int sx = blit[6] + dx, sy = blit[7] + dy;
        if (sx < 0 || sy < 0 || sx + w > source.Width || sy + h > source.Height)
            throw new InvalidDataException("Invalid bitmap source.");
        if ((rop & 15) != (rop >> 4)) throw new RdpUnsupportedException("MemBlt requires a binary raster operation.");
        for (int i = 0; i < h; i++)
        {
            var from = source.Bgra32.Span.Slice(((sy + i) * source.Width + sx) * 4, w * 4);
            var to = dest.Slice(i * w * 4, w * 4);
            if (rop == 0xcc) { from.CopyTo(to); continue; }
            var old = desktop.Bgra32.Span.Slice(((y + i) * desktop.Width + x) * 4, w * 4);
            for (int j = 0; j < to.Length; j++)
            {
                int a = from[j], b = old[j];
                to[j] = (j & 3) == 3 ? (byte)255 : (byte)(
                    ((rop & 1) == 0 ? 0 : ~a & ~b) | ((rop & 2) == 0 ? 0 : ~a & b) |
                    ((rop & 4) == 0 ? 0 : a & ~b) | ((rop & 8) == 0 ? 0 : a & b));
            }
        }
    }

    private void Cache(PacketReader p, ref int budget)
    {
        int length = (short)p.U16() + 7, flags = p.U16(), type = p.Byte();
        if (type is not (0 or 2)) throw new RdpUnsupportedException("Unexpected secondary drawing order.");
        var order = new PacketReader(p.Take(length));
        int bank = order.Byte();
        order.Byte();
        int w = order.Byte(), h = order.Byte(), depth = order.Byte(), bytes = order.U16(), slot = order.U16();
        if (bank >= 3 || slot >= Slots || w == 0 || h == 0 || depth != info.BitsPerPixel ||
            w * h * (depth / 8) > CellSize(bank, depth) || (budget -= w * h) < 0)
            throw new InvalidDataException("Invalid bitmap cache entry.");
        int compression = type == 0 ? 0 : 1 | (flags & 0x400);
        var data = order.Take(bytes);
        order.End();
        var encoded = RdpWire.Build(writer =>
        {
            writer.U16(1); writer.U16(0); writer.U16(0); writer.U16(w - 1); writer.U16(h - 1);
            writer.U16(w); writer.U16(h); writer.U16(depth); writer.U16(compression);
            writer.U16(bytes); writer.Write(data.Span);
        });
        cache[bank, slot] = BitmapUpdate.Decode(new PacketReader(encoded), info)[0];
    }
}
