using System.Numerics;
using System.Runtime.InteropServices;

namespace SuirenSDK.RDP;

public abstract record RdpEvent;
public sealed record RdpLogonNotification : RdpEvent;
public sealed record RdpBitmap(int X, int Y, int Width, int Height, ReadOnlyMemory<byte> Bgra32) : RdpEvent;

// Only these SDK-defined labels can reach the failure report. Never record pixel data or peer text.
internal enum BitmapCheck
{
    FastPathCompression, FastPathLength, FastPathFragment, FastPathBitmapType,
    BitmapCount, BitmapHeader, BitmapLength, BitmapDepth, BitmapFlags, BitmapBounds, BitmapExtent,
    BitmapBudget, BitmapRaw, BitmapCompressionHeader, BitmapPlanar, BitmapRle, BitmapTrailing, BitmapUpdateTrailing
}

internal static class BitmapUpdate
{
    // MS-RDPBCGR 2.2.9.1.1.3.1.1.1. There are no palette indices in our true-color surfaces.
    internal static void ReadPalette(PacketReader body)
    {
        body.U16(); // padding
        if (body.U32() != 256) throw new InvalidDataException("Invalid palette entry count.");
        body.Take(256 * 3);
        body.End();
    }

    internal static IReadOnlyList<RdpBitmap> Decode(PacketReader p, RdpSessionInfo info)
    {
        BitmapCheck? check = null;
        return Decode(p, info, ref check);
    }

    internal static IReadOnlyList<RdpBitmap> Decode(PacketReader p, RdpSessionInfo info, ref BitmapCheck? check)
    {
        check = BitmapCheck.BitmapCount;
        int count = p.U16();
        // MS-RDPBCGR 2.2.9.1.1.3.1.2.1: UINT16 count. A legal tiled repaint can exceed
        // 512 rectangles. Bound object overhead and require space for the fixed headers
        // before allocating. The decoded pixel budget still applies to the whole update.
        if (count is 0 or > 4096 || count > p.Remaining / 18)
            throw new InvalidDataException("Invalid bitmap rectangle count.");
        var updates = new List<RdpBitmap>(count);
        int pixelBudget = 4 * 1024 * 1024;
        for (int i = 0; i < count; i++)
        {
            check = BitmapCheck.BitmapHeader;
            int x = p.U16(), y = p.U16(), right = p.U16(), bottom = p.U16();
            int width = p.U16(), height = p.U16(), bpp = p.U16(), flags = p.U16();
            int length = p.U16();
            check = BitmapCheck.BitmapLength;
            var bitmap = new PacketReader(p.Take(length));
            int visibleWidth = right - x + 1, visibleHeight = bottom - y + 1;
            // TS_BITMAP_DATA describes each rectangle independently of the desktop format.
            // A BGR24 rectangle on a 32-bit surface is opaque, with its own stride and RLE.
            check = BitmapCheck.BitmapDepth;
            if (bpp is not (16 or 24 or 32) || (bpp != info.BitsPerPixel && !(info.BitsPerPixel == 32 && bpp == 24)))
                throw new RdpUnsupportedException("Unsupported bitmap depth.");
            // Only BITMAP_COMPRESSION selects a compressed payload. NO_BITMAP_COMPRESSION_HDR
            // is independent of it (MS-RDPBCGR 2.2.9.1.1.3.1.2.2).
            check = BitmapCheck.BitmapFlags;
            if ((flags & ~0x401) != 0) throw new RdpUnsupportedException("Unsupported bitmap flags.");
            check = BitmapCheck.BitmapBounds;
            if (right >= info.Width || bottom >= info.Height || visibleWidth <= 0 || visibleHeight <= 0)
                throw new InvalidDataException("Invalid bitmap bounds.");
            check = BitmapCheck.BitmapExtent;
            if (visibleWidth > width || visibleHeight > height || width > info.Width + 3 || height > info.Height)
                throw new InvalidDataException("Invalid bitmap extent.");
            check = BitmapCheck.BitmapBudget;
            if ((long)width * height > pixelBudget) throw new InvalidDataException("Bitmap update exceeds pixel budget.");
            pixelBudget -= width * height;
            var bgra = new byte[visibleWidth * visibleHeight * 4];
            int bytes = bpp / 8;
            if ((flags & 1) == 0)
            {
                check = BitmapCheck.BitmapRaw;
                int stride = (width * bytes + 3) & ~3;
                var raw = bitmap.Take(stride * height).Span;
                for (int yOut = 0; yOut < visibleHeight; yOut++)
                {
                    var line = raw.Slice((height - 1 - yOut) * stride, stride);
                    var dest = bgra.AsSpan(yOut * visibleWidth * 4, visibleWidth * 4);
                    if (bpp == 32)
                    {
                        CopyOpaque(line[..dest.Length], dest);
                        continue;
                    }
                    for (int col = 0; col < visibleWidth; col++)
                    {
                        int offset = col * bytes;
                        if (bpp == 16) Write565(dest[(col * 4)..], line[offset] | line[offset + 1] << 8);
                        if (bpp == 24) line.Slice(offset, 3).CopyTo(dest[(col * 4)..]);
                        dest[col * 4 + 3] = 255;
                    }
                }
            }
            else
            {
                if (flags == 1)
                {
                    check = BitmapCheck.BitmapCompressionHeader;
                    int first = bitmap.U16(), compressed = bitmap.U16(), scan = bitmap.U16(), size = bitmap.U16();
                    if (first != 0 || compressed != bitmap.Remaining || scan != width || size != width * height * bytes)
                        throw new InvalidDataException("Invalid bitmap compression header.");
                }
                check = bpp == 32 ? BitmapCheck.BitmapPlanar : BitmapCheck.BitmapRle;
                if (bpp == 32) PlanarBitmap.Decode(bitmap, width, height, bgra, visibleWidth, visibleHeight);
                else
                {
                    InterleavedRle.Decode(bitmap, width, height, bpp, (sourceY, line) =>
                    {
                        int row = height - sourceY - 1;
                        if (row >= visibleHeight) return;
                        var dest = bgra.AsSpan(row * visibleWidth * 4, visibleWidth * 4);
                        for (int col = 0; col < visibleWidth; col++)
                        {
                            int rgb = line[col];
                            var pixel = dest.Slice(col * 4, 4);
                            if (bpp == 16) Write565(pixel, rgb);
                            else
                            {
                                pixel[0] = (byte)rgb;
                                pixel[1] = (byte)(rgb >> 8);
                                pixel[2] = (byte)(rgb >> 16);
                            }
                            pixel[3] = 255;
                        }
                    });
                }
            }
            check = BitmapCheck.BitmapTrailing;
            bitmap.End();
            updates.Add(new(x, y, visibleWidth, visibleHeight, bgra));
        }
        check = BitmapCheck.BitmapUpdateTrailing;
        p.End();
        check = null;
        return updates;
    }

    // The incoming fourth byte is padding. Copy and set opaque alpha in one pass.
    private static void CopyOpaque(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        uint alpha = BitConverter.IsLittleEndian ? 0xff000000u : 0xffu;
        var input = MemoryMarshal.Cast<byte, uint>(source);
        var output = MemoryMarshal.Cast<byte, uint>(destination);
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var mask = new Vector<uint>(alpha);
            for (; i <= input.Length - Vector<uint>.Count; i += Vector<uint>.Count)
                (new Vector<uint>(input[i..]) | mask).CopyTo(output[i..]);
        }
        for (; i < input.Length; ++i) output[i] = input[i] | alpha;
    }

    private static void Write565(Span<byte> pixel, int rgb)
    {
        pixel[0] = Expand5(rgb & 31);
        int green = rgb >> 5 & 63;
        pixel[1] = (byte)((green << 2) | (green >> 4));
        pixel[2] = Expand5(rgb >> 11);
    }

    private static byte Expand5(int c) => (byte)((c << 3) | (c >> 2));
}

internal static class InterleavedRle
{
    private enum Operation { Background, Foreground, Mask, Color, Literal, Dither, White, Black }

    // MS-RDPBCGR 2.2.9.1.1.3.1.2.4. Each decode starts a new bottom-up bitmap.
    internal delegate void OutputLine(int row, ReadOnlySpan<int> pixels);

    internal static void Decode(PacketReader input, int width, int height, int depth, OutputLine output)
    {
        var line = System.Buffers.ArrayPool<int>.Shared.Rent(width);
        try { DecodeRuns(input, width, height, depth, line.AsSpan(0, width), output); }
        finally { System.Buffers.ArrayPool<int>.Shared.Return(line, clearArray: true); }
    }

    private static void DecodeRuns(PacketReader input, int width, int height, int depth, Span<int> line, OutputLine output)
    {
        int Color() => depth == 16 ? input.U16() : input.U16() | input.Byte() << 16;
        int white = depth == 16 ? 0xffff : 0xffffff;
        int size = checked(width * height), column = 0, row = 0;
        int pos = 0, foreground = white;
        bool previousBackground = false, previousFirstLine = true;
        while (input.Remaining != 0)
        {
            int header = input.Byte();
            int code = header < 0xc0 ? header >> 5 : header < 0xf0 ? header >> 4 : header;
            Operation op = code switch
            {
                0 or 0xf0 => Operation.Background,
                1 or 12 or 0xf1 or 0xf6 => Operation.Foreground,
                2 or 13 or 0xf2 or 0xf7 or 0xf9 or 0xfa => Operation.Mask,
                3 or 0xf3 => Operation.Color,
                4 or 0xf4 => Operation.Literal,
                14 or 0xf8 => Operation.Dither,
                0xfd => Operation.White,
                0xfe => Operation.Black,
                _ => throw new InvalidDataException("Invalid bitmap run code.")
            };
            int count;
            if (header >= 0xf9) count = op == Operation.Mask ? 8 : 1;
            else if (header >= 0xf0) count = input.U16();
            else
            {
                int mask = header < 0xc0 ? 31 : 15;
                count = header & mask;
                if (op == Operation.Mask) count = count == 0 ? input.Byte() + 1 : count * 8;
                else if (count == 0) count = input.Byte() + mask + 1;
            }
            if (op == Operation.Dither) count *= 2;
            if (count == 0 || count > size - pos) throw new InvalidDataException("Invalid bitmap run length.");
            if (code is 12 or 13 or 0xf6 or 0xf7) foreground = Color();
            int color = op is Operation.Color or Operation.Dither ? Color() : 0;
            int alternate = op == Operation.Dither ? Color() : 0;
            int bits = code == 0xf9 ? 3 : 5;
            bool firstLine = pos < width;
            bool insert = previousBackground && firstLine == previousFirstLine;
            for (int i = 0; i < count; i++, pos++)
            {
                int background = row == 0 ? 0 : line[column];
                if (op == Operation.Mask && code is not (0xf9 or 0xfa) && (i & 7) == 0) bits = input.Byte();
                line[column++] = op switch
                {
                    Operation.Background => i == 0 && insert ? background ^ foreground : background,
                    Operation.Foreground => background ^ foreground,
                    Operation.Mask => (bits & (1 << (i & 7))) == 0 ? background : background ^ foreground,
                    Operation.Color => color,
                    Operation.Dither => (i & 1) == 0 ? color : alternate,
                    Operation.Literal => Color(),
                    Operation.White => white,
                    Operation.Black => 0,
                    _ => throw new InvalidDataException()
                };
                if (column == width)
                {
                    output(row++, line);
                    column = 0;
                }
            }
            previousBackground = op == Operation.Background;
            previousFirstLine = firstLine;
        }
        if (pos != size) throw new InvalidDataException("Incomplete bitmap runs.");
    }
}
