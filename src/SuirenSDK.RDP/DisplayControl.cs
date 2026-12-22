namespace SuirenSDK.RDP;

public sealed record RdpDisplayControlReady(ulong MaximumPixels) : RdpEvent
{
    public int MaximumMonitors { get; init; } = 1;
}
public sealed record RdpDisplayControlClosed : RdpEvent;

public sealed partial class RdpSession
{
    /// <summary>Request one monitor. Only reactivation confirms new pixel bounds. Scale is a percentage, not DPI.</summary>
    public ValueTask RequestDesktopResizeAsync(int width, int height, int desktopScalePercent = 100,
        CancellationToken token = default) =>
        SendChannelMessageAsync("drdynvc", () =>
        {
            var data = display.Layout(width, height, desktopScalePercent);
            diagnostics.Note(RdpDiagnosticKind.ResizeRequested, width: width, height: height);
            return data;
        }, token);
}

// MS-RDPEDYC 2.2.1.1, Appendix A notes 2, 4 and 6. Windows may leave
// Sp uninitialized for capability requests. Only Cmd and cbId identify
// this header. Do not mask Sp in DATA_FIRST, where it encodes a length.
internal static class DvcCapabilities
{
    internal static bool IsHeader(int value) => (value & 0xf3) == 0x50;

    private static readonly object metadataKey = new();
    internal static (int Type, string Check)? Metadata(Exception error) =>
        error.Data[metadataKey] as (int, string)?;

    internal static InvalidDataException Invalid(int header, string check)
    {
        var error = new InvalidDataException("Invalid DVC capabilities.");
        error.Data[metadataKey] = (header >> 4, check);
        return error;
    }
}

// MS-RDPEDYC version 1 and MS-RDPEDISP. Only the display control endpoint is accepted.
internal sealed class DisplayControl(bool enabled = true)
{
    private bool negotiated;
    internal bool Negotiated => negotiated;
    internal uint? Channel => channel;
    private uint? channel;
    private ulong maxPixels;
    private int maxMonitors;

    internal byte[]? Process(byte[] data, Queue<RdpEvent> events)
    {
        var p = new PacketReader(data);
        int header = p.Byte();
        if (header >> 4 == 5)
        {
            if (!DvcCapabilities.IsHeader(header)) throw DvcCapabilities.Invalid(header, "DvcCapsHeader");
            if (negotiated) throw DvcCapabilities.Invalid(header, "DvcCapsDuplicate");
            if (p.Remaining < 3) throw DvcCapabilities.Invalid(header, "DvcCapsLength");
            p.Byte(); // pad
            int version = p.U16();
            if (version is < 1 or > 3) throw DvcCapabilities.Invalid(header, "DvcCapsVersion");
            if (p.Remaining != (version == 1 ? 0 : 8)) throw DvcCapabilities.Invalid(header, "DvcCapsLength");
            // Only v1 is selected, so the v2/v3 priority charges are unused.
            negotiated = true;
            return [0x50, 0, 1, 0];
        }
        if (!negotiated) throw DvcCapabilities.Invalid(header, "DvcCapsMissing");
        uint id = (header & 3) switch
        {
            0 => (uint)p.Byte(), 1 => (uint)p.U16(), 2 => p.U32(),
            _ => throw new InvalidDataException("Invalid DVC ID size.")
        };
        switch (header >> 4)
        {
            case 1: // CREATE
                bool accepted = enabled && channel is null &&
                    p.Take(p.Remaining).Span.SequenceEqual("Microsoft::Windows::RDS::DisplayControl\0"u8);
                if (accepted) channel = id;
                return RdpWire.Build(w => { Prefix(w, 1, id); w.Write(accepted ? 0u : 0xc0000001u); });
            case 3 when id == channel: // DATA: DISPLAYCONTROL_CAPS_PDU
                if (p.U32() != 5 || p.U32() != 20)
                    throw new InvalidDataException("Invalid display control capabilities.");
                uint count = p.U32();
                ulong factor = (ulong)p.U32() * p.U32();
                if (count == 0 || factor > ulong.MaxValue / count) throw new InvalidDataException("Invalid display limits.");
                maxMonitors = (int)Math.Min(count, 16u);
                ulong area = count * factor;
                p.End();
                if (area == 0) throw new InvalidDataException("Empty monitor area.");
                maxPixels = area;
                events.Enqueue(new RdpDisplayControlReady(area) { MaximumMonitors = maxMonitors });
                return null;
            case 4:
                p.End();
                // Last DVC handler. MS-RDPEDYC 3.2.5.2 requires ignoring an
                // inactive ID, including CLOSE after a rejected CREATE (note 12).
                if (id != channel) return null;
                channel = null;
                maxPixels = 0;
                events.Enqueue(new RdpDisplayControlClosed());
                return RdpWire.Build(w => Prefix(w, 4, id));
            default:
                throw new RdpUnsupportedException("Unexpected dynamic channel message.");
        }
    }

    internal byte[] Layout(int width, int height, int scale) =>
        Layout([new RdpMonitor(0, 0, width, height, true, scale)]);

    internal byte[] Layout(RdpMonitor[] monitors)
    {
        if (channel is not uint id || maxPixels == 0)
            throw new RdpException(RdpError.Unsupported, "Display control is not ready.");
        if (monitors.Length > maxMonitors) throw new ArgumentOutOfRangeException(nameof(monitors));
        var (width, height) = MonitorLayout.Validate(monitors, true);
        if ((ulong)width * (uint)height > maxPixels) throw new ArgumentOutOfRangeException(nameof(monitors));
        return RdpWire.Build(w =>
        {
            Prefix(w, 3, id);
            w.Write(2u); w.Write(16 + 40 * monitors.Length); w.Write(40u); w.Write(monitors.Length);
            foreach (var m in monitors)
            {
                int Mm(int pixels) => Math.Clamp((int)Math.Round(pixels * 25.4 * 100 / (96 * m.DesktopScalePercent)), 10, 10000);
                w.Write(m.Primary ? 1u : 0u); w.Write(m.Left); w.Write(m.Top); w.Write(m.Width); w.Write(m.Height);
                w.Write(Mm(m.Width)); w.Write(Mm(m.Height)); w.Write(m.Orientation);
                w.Write(m.DesktopScalePercent); w.Write(m.DeviceScalePercent);
            }
        });
    }

    internal static void Prefix(BinaryWriter w, int cmd, uint id, int extra = 0)
    {
        if (id <= byte.MaxValue) { w.Write((byte)((cmd << 4) | extra)); w.Write((byte)id); }
        else if (id <= ushort.MaxValue) { w.Write((byte)(((cmd << 4) | extra) | 1)); w.Write((ushort)id); }
        else { w.Write((byte)(((cmd << 4) | extra) | 2)); w.Write(id); }
    }
}
