using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SuirenSDK.RDP;

// MS-RDPEGFX 2.2.2. Desktop mappings only. Publish immutable damage snapshots at END_FRAME.
internal sealed class GraphicsSurfaces(RdpGraphicsMode mode = RdpGraphicsMode.Progressive,
    Func<int, int, IAvcDecoder>? createDecoder = null, bool smallCache = true)
{
    internal sealed record Frame(uint Id, uint Count, List<RdpBitmap> Pixels);
    private sealed record Image(int Width, int Height, byte[] Data);
    private sealed class Surface(int width, int height)
    {
        internal readonly int Width = width, Height = height;
        internal readonly byte[] Data = new byte[width * height * 4];
        internal int X = -1, Y;
        internal RdpRegion Dirty;
        internal AvcBitmap? Video;

        internal void Validate(RdpRegion r)
        {
            if (r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 ||
                r.Width > Width - r.X || r.Height > Height - r.Y) throw Bad();
        }

        internal void Mark(RdpRegion r)
        {
            if (Dirty.IsEmpty) { Dirty = r; return; }
            int x = Math.Min(Dirty.X, r.X), y = Math.Min(Dirty.Y, r.Y);
            Dirty = new(x, y, Math.Max(Dirty.X + Dirty.Width, r.X + r.Width) - x,
                Math.Max(Dirty.Y + Dirty.Height, r.Y + r.Height) - y);
        }

        internal Image Capture(RdpRegion r)
        {
            Validate(r);
            var data = new byte[r.Width * r.Height * 4];
            for (int y = 0; y < r.Height; y++)
                Data.AsSpan(((r.Y + y) * Width + r.X) * 4, r.Width * 4).CopyTo(data.AsSpan(y * r.Width * 4));
            return new(r.Width, r.Height, data);
        }

        internal void Apply(int x, int y, Image image)
        {
            var r = new RdpRegion(x, y, image.Width, image.Height);
            Validate(r);
            for (int row = 0; row < image.Height; row++)
                image.Data.AsSpan(row * image.Width * 4, image.Width * 4)
                    .CopyTo(Data.AsSpan(((y + row) * Width + x) * 4));
            Mark(r);
        }
    }

    private readonly Dictionary<int, Surface> surfaces = [];
    // MS-RDPEGFX 3.3.1.4. One-based slots, populated only on demand.
    private readonly int maxCacheSlots = smallCache ? 4096 : 25600;
    private readonly int maxCacheBytes = (smallCache ? 16 : 100) * 1024 * 1024;
    private readonly Dictionary<int, Image> cache = [];
    private readonly RemoteFx remote = new();
    private readonly ClearBitmap clear = new();
    private uint? frame;
    private uint decoded;
    private int allocated, cached, work, videoCount;
    private static InvalidDataException Bad() => new("Invalid graphics surface operation.");
    private Surface Get(int id) => surfaces.TryGetValue(id, out var result) ? result : throw Bad();
    private void Charge(int pixels)
    {
        if (pixels <= 0 || pixels > 8 * MonitorLayout.MaxPixels - work) throw Bad();
        work += pixels;
    }

    private static RdpRegion Rect(PacketReader p, Surface target)
    {
        int x = p.U16(), y = p.U16();
        var rect = new RdpRegion(x, y, p.U16() - x, p.U16() - y);
        target.Validate(rect);
        return rect;
    }

    internal Frame? Process(int kind, PacketReader p, RdpSessionInfo info, ref int pixels)
    {
        switch (kind)
        {
            case 0x01:
                Wire(p);
                break;
            case 0x02:
            {
                int id = p.U16();
                var dest = Get(id);
                if (p.U16() != 9) throw new RdpUnsupportedException("Unsupported graphics context codec.");
                uint context = p.U32();
                if (p.Byte() is not (32 or 33) || p.U32() != p.Remaining) throw Bad();
                remote.Progressive(p, id, context, dest.Data, dest.Width, dest.Height, dest.Mark, Charge);
                break;
            }
            case 0x03:
            {
                int id = p.U16();
                _ = Get(id);
                remote.Forget(id, p.U32());
                break;
            }
            case 0x04:
            {
                var target = Get(p.U16());
                uint color = p.U32();
                int n = p.U16();
                for (int i = 0; i < n; i++)
                {
                    var r = Rect(p, target);
                    Charge(r.Width * r.Height);
                    for (int y = r.Y; y < r.Y + r.Height; y++)
                        MemoryMarshal.Cast<byte, uint>(target.Data.AsSpan((y * target.Width + r.X) * 4, r.Width * 4))
                            .Fill(BitConverter.IsLittleEndian ? color : BinaryPrimitives.ReverseEndianness(color));
                    target.Mark(r);
                }
                break;
            }
            case 0x05:
            {
                var source = Get(p.U16());
                var target = Get(p.U16());
                var rect = Rect(p, source);
                Charge(rect.Width * rect.Height);
                Copy(p, source.Capture(rect), target);
                break;
            }
            case 0x06:
            {
                var source = Get(p.U16());
                p.Take(8); // Session-local cache. Do not retain persistent cache keys.
                int slot = p.U16();
                var rect = Rect(p, source);
                int count = rect.Width * rect.Height;
                Charge(count);
                if (slot < 1 || slot > maxCacheSlots) throw Bad();
                Evict(slot);
                if (count * 4 > maxCacheBytes - cached) throw Bad();
                cache.Add(slot, source.Capture(rect));
                cached += count * 4;
                break;
            }
            case 0x07:
                if (!cache.TryGetValue(p.U16(), out var image)) throw Bad();
                Copy(p, image, Get(p.U16()));
                break;
            case 0x08: Evict(p.U16()); break;
            case 0x09:
            {
                int id = p.U16(), width = p.U16(), height = p.U16();
                if (width is 0 or > 8192 || height is 0 or > 8192 || p.Byte() is not (32 or 33) ||
                    surfaces.Count >= 256 || surfaces.ContainsKey(id) ||
                    width * height > 2 * MonitorLayout.MaxPixels - allocated) throw Bad();
                Charge(width * height);
                allocated += width * height;
                surfaces.Add(id, new(width, height));
                break;
            }
            case 0x0a:
                int removedId = p.U16();
                if (!surfaces.Remove(removedId, out var removed)) throw Bad();
                remote.Forget(removedId);
                allocated -= removed.Width * removed.Height;
                if (removed.Video is not null) { removed.Video.Dispose(); videoCount--; }
                Array.Clear(removed.Data);
                break;
            case 0x0b:
                if (frame is not null) throw Bad();
                p.U32();
                frame = p.U32();
                break;
            case 0x0c:
            {
                uint id = p.U32();
                if (id != frame) throw Bad();
                p.End();
                var output = new List<RdpBitmap>();
                foreach (var surface in surfaces.Values)
                {
                    var r = surface.Dirty;
                    if (r.IsEmpty || surface.X < 0) continue;
                    int w = Math.Min(r.Width, info.Width - surface.X - r.X);
                    int h = Math.Min(r.Height, info.Height - surface.Y - r.Y);
                    surface.Dirty = default;
                    if (w <= 0 || h <= 0) continue;
                    if (w * h > MonitorLayout.MaxPixels * 2 - pixels) throw Bad();
                    pixels += w * h;
                    var snapshot = surface.Capture(new(r.X, r.Y, w, h));
                    for (int i = 3; i < snapshot.Data.Length; i += 4) snapshot.Data[i] = 255;
                    output.Add(new(surface.X + r.X, surface.Y + r.Y, w, h, snapshot.Data));
                }
                remote.EndFrame();
                frame = null;
                work = 0;
                return new(id, ++decoded, output);
            }
            case 0x0e:
                if (p.Remaining != 332 || frame is not null) throw Bad();
                if (p.U32() != info.Width || p.U32() != info.Height)
                    throw new RdpUnsupportedException("Graphics resize requires matching desktop activation.");
                if (p.U32() > 16) throw Bad();
                p.Take(320);
                break;
            case 0x0f:
            {
                var target = Get(p.U16());
                p.U16();
                uint x = p.U32(), y = p.U32();
                if (x >= info.Width || y >= info.Height) throw Bad();
                target.X = (int)x;
                target.Y = (int)y;
                break;
            }
            default: throw new RdpUnsupportedException("Unsupported RDP graphics operation.");
        }
        return null;
    }

    private void Copy(PacketReader p, Image image, Surface dest)
    {
        int count = p.U16();
        for (int n = 0; n < count; n++)
        {
            Charge(image.Width * image.Height);
            dest.Apply(p.U16(), p.U16(), image);
        }
    }

    private void Wire(PacketReader p)
    {
        var target = Get(p.U16());
        int codec = p.U16();
        if (p.Byte() is not (32 or 33)) throw Bad();
        var rect = Rect(p, target);
        if (p.U32() != p.Remaining) throw Bad();
        int width = rect.Width, height = rect.Height, count = width * height;
        Charge(count);
        if (codec is 11 or 14 or 15)
        {
            // A v2 offer includes AVC444 and AVC420. The wire ID selects the
            // layout of each update, including when it changes on one surface.
            bool supported = mode switch
            {
                RdpGraphicsMode.Avc444V2 => true,
                RdpGraphicsMode.Avc444 => codec is 11 or 14,
                RdpGraphicsMode.Avc420 => codec == 11,
                _ => false
            };
            if (!supported)
                throw new RdpUnsupportedException("AVC codec not negotiated.");
            if (target.Video is null)
            {
                if (videoCount >= 4 || target.Width > 4096 || target.Height > 4096 ||
                    ((target.Width + 15) & ~15) * ((target.Height + 15) & ~15) > 4096 * 2304) throw Bad();
                target.Video = new(target.Width, target.Height, createDecoder ?? ((w, h) => new MediaFoundationAvc(w, h)));
                videoCount++;
            }
            target.Video.Apply(p, codec != 11, rect, target.Data, target.Mark, Charge, codec == 15);
            return;
        }
        if (codec == 3)
        {
            remote.Decode(p, target.Data, target.Width, rect);
            target.Mark(rect);
            return;
        }
        if (codec == 12)
        {
            if (p.U16() != 0x414c) throw Bad();
            bool rle = p.U16() != 0;
            int cursor = 0;
            while (cursor < count)
            {
                byte value = (byte)p.Byte();
                int run = rle ? ClearBitmap.Run(p, count - cursor) : 1;
                if (run == 0) throw Bad();
                for (int i = 0; i < run; i++, cursor++)
                    target.Data[((rect.Y + cursor / width) * target.Width + rect.X + cursor % width) * 4 + 3] = value;
            }
            target.Mark(rect);
            return;
        }
        byte[] data;
        switch (codec)
        {
            case 0: data = p.Take(count * 4).ToArray(); break;
            case 8: data = clear.Decode(p, width, height); break;
            case 10:
                data = new byte[count * 4];
                PlanarBitmap.Decode(p, width, height, data, width, height);
                break;
            default: throw new RdpUnsupportedException("Unsupported RDP graphics codec.");
        }
        target.Apply(rect.X, rect.Y, new(width, height, data));
    }

    private void Evict(int slot)
    {
        if (!cache.Remove(slot, out var old)) return;
        Array.Clear(old.Data);
        cached -= old.Data.Length;
    }

    internal void Clear()
    {
        foreach (var surface in surfaces.Values)
        {
            surface.Video?.Dispose();
            Array.Clear(surface.Data);
        }
        videoCount = 0;
        surfaces.Clear();
        foreach (var image in cache.Values) Array.Clear(image.Data);
        cache.Clear();
        clear.Clear();
        remote.Forget();
        allocated = cached = work = 0;
        frame = null;
    }
}
