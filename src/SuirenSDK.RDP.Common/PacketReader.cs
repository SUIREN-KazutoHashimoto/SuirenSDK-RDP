using System.Buffers.Binary;

namespace SuirenSDK.RDP;

// Only local protocol diagnostics may be included in CLI errors. OS and peer text stays private.
internal sealed class RdpUnsupportedException(string detail) : NotSupportedException(detail);

// All slices stay within one length-delimited PDU. No unbounded stream buffering.
internal sealed class PacketReader(ReadOnlyMemory<byte> data)
{
    private int position;
    internal int Remaining => data.Length - position;
    internal ReadOnlyMemory<byte> Take(int count)
    {
        if ((uint)count > Remaining) throw new InvalidDataException("Truncated RDP field.");
        var slice = data.Slice(position, count);
        position += count;
        return slice;
    }

    internal int PeekByte() => Remaining > 0 ? data.Span[position] : throw new InvalidDataException("Truncated RDP field.");
    internal int Byte() => Take(1).Span[0];
    internal int U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2).Span);
    internal int Big16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2).Span);
    internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4).Span);
    internal int PerLength()
    {
        int first = Byte();
        if (first >= 0xc0) throw new RdpUnsupportedException("Fragmented PER lengths are unsupported.");
        return first < 128 ? first : ((first & 63) << 8) | Byte();
    }
    internal void Expect(ReadOnlySpan<byte> value)
    {
        if (!Take(value.Length).Span.SequenceEqual(value))
            throw new InvalidDataException("Unexpected RDP field.");
    }
    internal void End()
    {
        if (Remaining != 0) throw new InvalidDataException("Unexpected trailing RDP data.");
    }
}
