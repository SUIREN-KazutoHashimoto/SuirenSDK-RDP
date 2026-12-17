using System.Diagnostics;

namespace SuirenSDK.RDP;

// MS-RDPBCGR 2.2.14, 2.2.16.1. Continuous detection on the main MCS
// message channel is independent of whether a side transport succeeded.
// Accessed by the receive loop alone. Never retain or echo measured data.
internal sealed class NetworkMeasurement
{
    private long? started;
    private uint bytes;
    internal void Observe(int length)
    {
        if (started.HasValue)
            bytes = (uint)Math.Min(uint.MaxValue, (long)bytes + length);
    }

    internal byte[]? Process(ReadOnlyMemory<byte> message)
    {
        var p = new PacketReader(message);
        uint flags = p.U32();
        if (flags == 0x4000)
        {
            // Heartbeat. No automatic reconnection or unsigned retry.
            if (p.Remaining != 4 || p.Byte() != 0) throw Invalid();
            return null;
        }
        if (flags != 0x1000) throw Invalid();
        int size = p.Byte();
        if (p.Byte() != 0) throw Invalid();
        int sequence = p.U16(), kind = p.U16();
        switch (kind)
        {
            case 0x0001 when size == 6: // RTT request
                p.End();
                Observe(size);
                return Reply(sequence, false, 0, 0);
            case 0x0014 when size == 6: // in-session bandwidth start
                p.End();
                started = Stopwatch.GetTimestamp();
                bytes = 0;
                return null;
            case 0x0002 when size == 8 && started.HasValue:
                if (p.U16() != p.Remaining) throw Invalid();
                Observe(message.Length - 4);
                return null;
            case 0x0429 when size == 6 && started.HasValue:
                p.End();
                var elapsed = (uint)Math.Clamp(Stopwatch.GetElapsedTime(started.Value).TotalMilliseconds, 1, uint.MaxValue);
                started = null;
                return Reply(sequence, true, elapsed, bytes);
            case 0x0840 or 0x0880 when size == 14:
            case 0x08c0 when size == 18:
                if (p.Remaining != size - 6) throw Invalid();
                Observe(size);
                return null; // advisory metrics, no local policy changes
            default: throw Invalid();
        }
    }

    private static byte[] Reply(int sequence, bool bandwidth, uint duration, uint count) => RdpWire.Build(w =>
    {
        w.Write(0x2000u); // SEC_AUTODETECT_RSP
        w.Write((byte)(bandwidth ? 14 : 6)); w.Write((byte)1);
        w.U16(sequence); w.U16(bandwidth ? 11 : 0);
        if (bandwidth) { w.Write(duration); w.Write(count); }
    });

    private static InvalidDataException Invalid() => new("Invalid network measurement.");
}
