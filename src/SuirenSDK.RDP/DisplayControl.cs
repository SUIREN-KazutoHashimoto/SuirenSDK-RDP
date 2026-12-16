namespace SuirenSDK.RDP;

public sealed record RdpDisplayControlReady(ulong MaximumPixels) : RdpEvent;
public sealed record RdpDisplayControlClosed : RdpEvent;

public sealed partial class RdpSession
{
    /// <summary>Request one monitor. Only reactivation confirms new pixel bounds. Scale is a percentage, not DPI.</summary>
    public ValueTask RequestDesktopResizeAsync(int width, int height, int desktopScalePercent = 100,
        CancellationToken token = default) =>
        SendChannelMessageAsync("drdynvc", () => display.Layout(width, height, desktopScalePercent), token);
}

// MS-RDPEDYC version 1 and MS-RDPEDISP. Only the display control endpoint is accepted.
internal sealed class DisplayControl
{
    private bool negotiated;
    private uint? channel;
    private ulong maxPixels;

    internal byte[]? Process(byte[] data, Queue<RdpEvent> events)
    {
        var p = new PacketReader(data);
        int header = p.Byte();
        if (header == 0x50)
        {
            p.Byte();
            int version = p.U16();
            if (negotiated || version is < 1 or > 3) throw new InvalidDataException("Invalid DVC capabilities.");
            if (version != 1) p.Take(8);
            p.End();
            negotiated = true;
            return [0x50, 0, 1, 0];
        }
        if (!negotiated) throw new InvalidDataException("DVC capabilities missing.");
        uint id = (header & 3) switch
        {
            0 => (uint)p.Byte(), 1 => (uint)p.U16(), 2 => p.U32(),
            _ => throw new InvalidDataException("Invalid DVC ID size.")
        };
        switch (header >> 4)
        {
            case 1: // CREATE
                bool accepted = channel is null &&
                    p.Take(p.Remaining).Span.SequenceEqual("Microsoft::Windows::RDS::DisplayControl\0"u8);
                if (accepted) channel = id;
                return RdpWire.Build(w => { Prefix(w, 1, id); w.Write(accepted ? 0u : 0xc0000001u); });
            case 3 when id == channel: // DATA: DISPLAYCONTROL_CAPS_PDU
                if (p.U32() != 5 || p.U32() != 20 || p.U32() == 0)
                    throw new InvalidDataException("Invalid display control capabilities.");
                ulong area = (ulong)p.U32() * p.U32();
                p.End();
                if (area == 0) throw new InvalidDataException("Empty monitor area.");
                maxPixels = area;
                events.Enqueue(new RdpDisplayControlReady(area));
                return null;
            case 4 when id == channel: // CLOSE
                p.End();
                channel = null;
                maxPixels = 0;
                events.Enqueue(new RdpDisplayControlClosed());
                return RdpWire.Build(w => Prefix(w, 4, id));
            default:
                throw new RdpUnsupportedException("Unexpected dynamic channel message.");
        }
    }

    internal byte[] Layout(int width, int height, int scale)
    {
        if (channel is not uint id || maxPixels == 0)
            throw new RdpException(RdpError.Unsupported, "Display control is not ready.");
        if (width is < 200 or > 4096 || (width & 1) != 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height is < 200 or > 2160 || (ulong)width * (uint)height > maxPixels)
            throw new ArgumentOutOfRangeException(nameof(height));
        if (scale is < 100 or > 500) throw new ArgumentOutOfRangeException(nameof(scale));
        uint Millimeters(int pixels) => (uint)Math.Round(pixels * 25.4 * 100 / (96 * scale));
        return RdpWire.Build(w =>
        {
            Prefix(w, 3, id);
            w.Write(2u); w.Write(56u); w.Write(40u); w.Write(1u);
            w.Write(1u); w.Write(0); w.Write(0); w.Write(width); w.Write(height);
            w.Write(Millimeters(width)); w.Write(Millimeters(height)); w.Write(0u);
            w.Write(scale); w.Write(100u);
        });
    }

    private static void Prefix(BinaryWriter w, int cmd, uint id)
    {
        if (id <= byte.MaxValue) { w.Write((byte)(cmd << 4)); w.Write((byte)id); }
        else if (id <= ushort.MaxValue) { w.Write((byte)((cmd << 4) | 1)); w.Write((ushort)id); }
        else { w.Write((byte)((cmd << 4) | 2)); w.Write(id); }
    }
}
