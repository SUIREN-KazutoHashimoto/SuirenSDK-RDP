namespace SuirenSDK.RDP;

// MS-RDPBCGR 2.2.9.1.2.1. A fast-path output PDU contains one or more sized updates.
internal static class FastPathOutput
{
    // Return the rectangle list shared with slow-path TS_UPDATE_BITMAP_DATA.
    internal static PacketReader? ReadUpdate(PacketReader updates, PointerUpdates? pointers, Queue<RdpEvent> pending,
        FastPathFragments? fragments, Action<PacketReader, int> orders, ref BitmapCheck? check)
    {
        int header = updates.Byte();
        bool bitmap = (header & 15) == 1;
        if (bitmap) check = BitmapCheck.FastPathFragment;
        if ((header & 0x30) != 0 && fragments is null)
            throw new RdpUnsupportedException("Multifragment updates were not negotiated.");
        if (bitmap) check = BitmapCheck.FastPathCompression;
        switch (header >> 6)
        {
            case 0: break;
            case 2:
                // Optional compressionFlags is separate from interleaved bitmap RLE.
                if ((updates.Byte() & 0x20) != 0)
                    throw new RdpUnsupportedException("Bulk compression was not negotiated.");
                break;
            default: throw new InvalidDataException("Invalid fast-path compression field.");
        }

        if (bitmap) check = BitmapCheck.FastPathLength;
        var payload = updates.Take(updates.U16());
        if (fragments is not null)
        {
            if (bitmap) check = BitmapCheck.FastPathFragment;
            if (fragments.Accept(header & 15, (header >> 4) & 3, payload) is not { } assembled) return null;
            payload = assembled;
        }
        var body = new PacketReader(payload);
        switch (header & 15)
        {
            case 1:
                check = BitmapCheck.FastPathBitmapType;
                if (body.U16() != 1) throw new InvalidDataException("Invalid fast-path bitmap update type.");
                return body;
            case 0:
                orders(body, body.U16());
                break;
            case 3: // Synchronize may include two bytes of padding.
                if (body.Remaining == 2) body.Take(2);
                body.End();
                break;
            case 2:
                if (body.U16() != 2) throw new InvalidDataException("Invalid fast-path palette update type.");
                BitmapUpdate.ReadPalette(body);
                break;
            case 5 or 6 or 8 or 9 or 10 or 11 or 12:
                if (pointers is not null) pending.Enqueue(pointers.Read(header & 15, body));
                break;
            default: throw new RdpUnsupportedException("Unsupported fast-path graphics update.");
        }
        return null;
    }
}

// SINGLE=0, LAST=1, FIRST=2, NEXT=3. A fragment may cross any field boundary.
internal sealed class FastPathFragments
{
    internal const int Limit = 4 * 1024 * 1024;
    private MemoryStream? buffer;
    private int type, fragments;

    internal ReadOnlyMemory<byte>? Accept(int code, int part, ReadOnlyMemory<byte> payload)
    {
        if (part == 0 && buffer is null) return payload;
        if (part == 2 && buffer is null)
        {
            buffer = new MemoryStream();
            type = code;
            fragments = 0;
        }
        else if (part is not (1 or 3) || buffer is null || type != code)
            throw new InvalidDataException("Unexpected fast-path fragment.");
        if (payload.IsEmpty || ++fragments > 4096 || payload.Length > Limit - buffer.Length)
            throw new InvalidDataException("Invalid fast-path assembly size.");
        buffer.Write(payload.Span);
        if (part != 1) return null;
        var result = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        buffer = null;
        return result;
    }
}
