using System.Buffers.Binary;
using System.Text;

namespace SuirenSDK.RDP;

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

internal static class RdpWire
{
    internal static byte[] Build(Action<BinaryWriter> encode)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        encode(writer);
        return buffer.ToArray();
    }

    internal static void U16(this BinaryWriter w, int value) => w.Write(checked((ushort)value));
    internal static void Big16(this BinaryWriter w, int value) =>
        w.Write(BinaryPrimitives.ReverseEndianness(checked((ushort)value)));
    internal static void PerLength(this BinaryWriter w, int size)
    {
        if ((uint)size > 0x3fff) throw new InvalidDataException("MCS payload exceeds the size limit.");
        if (size < 128) w.Write((byte)size);
        else w.Big16(size | 0x8000);
    }

    internal static ValueTask WriteAsync(Stream stream, byte[] mcs, CancellationToken token)
    {
        byte[] frame = Build(w =>
        {
            w.Write((byte)3); w.Write((byte)0); w.Big16(7 + mcs.Length);
            w.Write(new byte[] { 2, 0xf0, 0x80 }); w.Write(mcs);
        });
        return stream.WriteAsync(frame, token);
    }

    internal static async ValueTask<byte[]> ReadAsync(Stream stream, CancellationToken token) =>
        (await ReadFrameAsync(stream, token, allowFastPath: false).ConfigureAwait(false)).Payload;

    internal static async ValueTask<(bool FastPath, byte[] Payload)> ReadFrameAsync(
        Stream stream, CancellationToken token, bool allowFastPath)
    {
        byte[] header = new byte[7];
        await stream.ReadExactlyAsync(header.AsMemory(0, 2), token).ConfigureAwait(false);
        // MS-RDPBCGR 2.2.9.1.2.1. Fast-path output bypasses X.224 and MCS.
        // Until Confirm Active, 0x30 can instead start the final CredSSP response.
        if (allowFastPath && (header[0] & 3) == 0)
        {
            if ((header[0] & 0xc0) != 0)
                throw new InvalidDataException("Unexpected fast-path security flags inside TLS.");
            int length = header[1], headerSize = 2;
            if ((length & 0x80) != 0)
            {
                await stream.ReadExactlyAsync(header.AsMemory(2, 1), token).ConfigureAwait(false);
                length = ((length & 0x7f) << 8) | header[2];
                headerSize++;
            }
            // The 15-bit length includes the header and at least one TS_FP_UPDATE.
            if (length < headerSize + 3) throw new InvalidDataException("Invalid fast-path frame length.");
            byte[] updates = new byte[length - headerSize];
            await stream.ReadExactlyAsync(updates, token).ConfigureAwait(false);
            return (true, updates);
        }
        if (header[0] == 0x30)
        {
            byte[] frame = await CredSspFrame.ReadBodyAsync(stream, header[..2], token).ConfigureAwait(false);
            var request = CredSspRequest.Decode(frame);
            if (request.ErrorCode is uint status && status != 0)
                throw new System.Security.Authentication.AuthenticationException($"CredSSP server rejected authentication (0x{status:X8}).");
            throw new InvalidDataException("Unexpected CredSSP message after delegation.");
        }
        if (header[0] != 3 || header[1] != 0)
            throw new InvalidDataException("Expected a slow-path TPKT frame.");
        await stream.ReadExactlyAsync(header.AsMemory(2), token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        if (size < 8 || !header.AsSpan(4).SequenceEqual(new byte[] { 2, 0xf0, 0x80 }))
            throw new InvalidDataException("Invalid X.224 data frame.");
        byte[] payload = new byte[size - 7];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return (false, payload);
    }
}
