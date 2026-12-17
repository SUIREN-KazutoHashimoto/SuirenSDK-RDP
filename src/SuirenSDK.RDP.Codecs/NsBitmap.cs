namespace SuirenSDK.RDP;

// ClearCodec subcodec 1 (MS-RDPEGFX 2.2.4.1.1.3.1, MS-RDPNSC 2.2.2).
// The enclosing ClearCodec rectangle has already been checked and charged.
internal static class NsBitmap
{
    private static InvalidDataException Bad() => new("Invalid NSCodec bitmap.");

    internal static void Decode(PacketReader packet, int width, int height, Action<uint> pixel)
    {
        uint yBytes = packet.U32(), coBytes = packet.U32(), cgBytes = packet.U32(), alphaBytes = packet.U32();
        int loss = packet.Byte(), sub = packet.Byte();
        packet.U16(); // reserved
        if (loss is < 1 or > 7 || sub > 1 || width < 1 || height < 1 ||
            width > 8192 || height > 8192 || width * height > DecodeLimits.MaxPixels ||
            (ulong)yBytes + coBytes + cgBytes + alphaBytes != (ulong)packet.Remaining) throw Bad();

        int stride = sub == 1 ? (width + 7) & ~7 : width;
        int chromaStride = stride >> sub;
        int chromaSize = chromaStride * ((height + sub) >> sub);
        var y = Plane(packet, yBytes, stride * height).Span;
        var co = Plane(packet, coBytes, chromaSize).Span;
        var cg = Plane(packet, cgBytes, chromaSize).Span;
        var alpha = alphaBytes == 0 ? default : Plane(packet, alphaBytes, width * height).Span;
        packet.End();

        // MS-RDPEGDI 3.1.9.1.2-4. Restore the signed chroma including the
        // factor of 1/2 in the inverse transform, then saturate, never wrap.
        static uint Clamp(int v) => (uint)Math.Clamp(v, 0, 255);
        for (int row = 0; row < height; row++)
        for (int col = 0; col < width; col++)
        {
            int n = (row >> sub) * chromaStride + (col >> sub);
            int orange = unchecked((sbyte)(co[n] << (loss - 1)));
            int green = unchecked((sbyte)(cg[n] << (loss - 1)));
            int luma = y[row * stride + col];
            uint a = alpha.IsEmpty ? 255u : alpha[row * width + col];
            uint b = Clamp(luma - orange - green), g = Clamp(luma + green), r = Clamp(luma + orange - green);
            pixel(b | (g << 8) | (r << 16) | (a << 24));
        }
    }

    private static ReadOnlyMemory<byte> Plane(PacketReader packet, uint size, int expected)
    {
        if (size == 0 || size > expected) throw Bad();
        var data = packet.Take((int)size);
        if (size == expected) return data;
        if (size < 5) throw Bad();

        // The final four bytes are always literal and never run markers.
        var runs = new PacketReader(data[..^4]);
        var decoded = new byte[expected];
        int pos = 0;
        while (runs.Remaining > 0)
        {
            int left = expected - 4 - pos;
            if (left <= 0) throw Bad();
            byte value = (byte)runs.Byte();
            if (left > 1 && runs.Remaining > 0 && runs.PeekByte() == value)
            {
                runs.Byte();
                uint count = (uint)runs.Byte();
                count = count == 255 ? runs.U32() : count + 2;
                if (count < 2 || count > left) throw Bad();
                decoded.AsSpan(pos, (int)count).Fill(value);
                pos += (int)count;
            }
            else decoded[pos++] = value;
        }
        if (pos != expected - 4) throw Bad();
        data.Span[^4..].CopyTo(decoded.AsSpan(pos));
        return decoded;
    }
}
