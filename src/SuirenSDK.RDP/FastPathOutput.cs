namespace SuirenSDK.RDP;

// MS-RDPBCGR 2.2.9.1.2.1. A fast-path output PDU contains one or more sized updates.
internal static class FastPathOutput
{
    // Return the rectangle list shared with slow-path TS_UPDATE_BITMAP_DATA.
    internal static PacketReader? ReadUpdate(PacketReader updates, PointerUpdates? pointers, Queue<RdpEvent> pending)
    {
        int header = updates.Byte();
        if ((header & 0x30) != 0)
            throw new RdpUnsupportedException("Multifragment updates were not negotiated.");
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

        var body = new PacketReader(updates.Take(updates.U16()));
        switch (header & 15)
        {
            case 1:
                if (body.U16() != 1) throw new InvalidDataException("Invalid fast-path bitmap update type.");
                return body;
            case 0: // Empty Orders Update only. No drawing orders advertised.
                if (body.U16() != 0) throw new RdpUnsupportedException("Drawing orders were not negotiated.");
                body.End();
                break;
            case 3: // Synchronize may include two bytes of padding.
                if (body.Remaining == 2) body.Take(2);
                body.End();
                break;
            case 2: break; // True color modes ignore palette data.
            case 5 or 6 or 8 or 9 or 10 or 11 or 12:
                if (pointers is not null) pending.Enqueue(pointers.Read(header & 15, body));
                break;
            default: throw new RdpUnsupportedException("Unsupported fast-path graphics update.");
        }
        return null;
    }
}
