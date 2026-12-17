namespace SuirenSDK.RDP;

public abstract record RdpPointerUpdate : RdpEvent;
public sealed record RdpPointerPosition(int X, int Y) : RdpPointerUpdate;
public sealed record RdpSystemPointer(bool Hidden) : RdpPointerUpdate;

/// <summary>Bottom-up BGR24 pixels and a 1-bit AND mask. Rows are padded to 16-bit boundaries.</summary>
public sealed record RdpPointerShape(int HotX, int HotY, int Width, int Height,
    ReadOnlyMemory<byte> Bgr24, ReadOnlyMemory<byte> AndMask) : RdpPointerUpdate;

// MS-RDPBCGR 2.2.9.1.1.4. Slot contents and event buffers are per session.
internal sealed class PointerUpdates
{
    internal const int Slots = 20;
    private readonly RdpPointerShape?[] cache = new RdpPointerShape[Slots];

    internal RdpPointerUpdate ReadSlow(PacketReader body)
    {
        int kind = body.U16();
        body.U16();
        return Read(kind switch
        {
            1 => body.U32() switch { 0 => 5, 0x7f00 => 6, _ => throw new InvalidDataException("Invalid system pointer.") },
            3 => 8, 6 => 9, 7 => 10, 8 => 11,
            _ => throw new RdpUnsupportedException("Unsupported pointer update.")
        }, body);
    }

    internal RdpPointerUpdate Read(int kind, PacketReader body)
    {
        RdpPointerUpdate result;
        switch (kind)
        {
            case 5 or 6: result = new RdpSystemPointer(kind == 5); break;
            case 8: result = new RdpPointerPosition(body.U16(), body.U16()); break;
            case 10:
                int index = body.U16();
                result = index < Slots && cache[index] is { } shape ? shape :
                    throw new InvalidDataException("Unknown pointer cache entry.");
                break;
            case 9 or 11:
                if (kind == 11 && body.U16() != 24)
                    throw new RdpUnsupportedException("Only 24-bit color pointers were negotiated.");
                int slot = body.U16(), x = body.U16(), y = body.U16();
                int width = body.U16(), height = body.U16(), andLength = body.U16(), xorLength = body.U16();
                if (slot >= Slots || width is < 1 or > 32 || height is < 1 or > 32 || x >= width || y >= height ||
                    andLength != (width + 15) / 16 * 2 * height || xorLength != ((width * 3 + 1) & ~1) * height)
                    throw new InvalidDataException("Invalid color pointer.");
                var color = new RdpPointerShape(x, y, width, height, body.Take(xorLength).ToArray(),
                    body.Take(andLength).ToArray());
                if (body.Remaining == 1) body.Byte();
                body.End();
                cache[slot] = color;
                return color;
            default: throw new RdpUnsupportedException("Unsupported pointer update.");
        }
        body.End();
        return result;
    }
}
