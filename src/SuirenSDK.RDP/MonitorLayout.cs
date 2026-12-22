namespace SuirenSDK.RDP;

/// <summary>Logical position relative to the primary monitor. Scale values are percentages. Angle is in degrees.</summary>
public sealed record RdpMonitor(int Left, int Top, int Width, int Height, bool Primary = false,
    int DesktopScalePercent = 100, int DeviceScalePercent = 100, int Orientation = 0);

/// <summary>Server-confirmed monitor bounds. The server layout PDU does not carry scaling information.</summary>
public sealed record RdpMonitorBounds(int Left, int Top, int Width, int Height, bool Primary);

public sealed record RdpMonitorLayoutChanged(IReadOnlyList<RdpMonitorBounds> Monitors) : RdpEvent;

public sealed partial class RdpSession
{
    /// <summary>Send a layout after RdpDisplayControlReady. Use server activation to confirm the new size.</summary>
    public ValueTask RequestMonitorLayoutAsync(IReadOnlyList<RdpMonitor> monitors, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (monitors.Count is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(monitors));
        var snapshot = monitors.ToArray();
        return SendChannelMessageAsync("drdynvc", () =>
        {
            var data = display.Layout(snapshot);
            if (diagnostics.Tracing)
            {
                var size = MonitorLayout.Validate(snapshot, true);
                diagnostics.Note(RdpDiagnosticKind.ResizeRequested, width: size.Width, height: size.Height);
            }
            return data;
        }, token);
    }
}

internal static class MonitorLayout
{
    internal const int MaxPixels = DecodeLimits.MaxPixels;
    internal static bool Fits(int width, int height) =>
        width is >= 200 and <= 8192 && height is >= 200 and <= 8192 && (long)width * height <= MaxPixels;

    internal static (int Width, int Height) Validate(RdpMonitor[] monitors, bool request)
    {
        if (monitors.Length is < 1 or > 16 || monitors.Any(m => m is null) || monitors.Count(m => m.Primary) != 1)
            throw new ArgumentException("A layout requires one primary monitor.");
        int start = Array.FindIndex(monitors, m => m.Primary);
        foreach (var m in monitors)
        {
            if (!Fits(m.Width, m.Height) || (request && (m.Width & 1) != 0) ||
                m.Left is < -8192 or > 8192 || m.Top is < -8192 or > 8192 ||
                (m.Primary && (m.Left != 0 || m.Top != 0)) ||
                m.Orientation is not (0 or 90 or 180 or 270) || m.DesktopScalePercent is < 100 or > 500 ||
                m.DeviceScalePercent is not (100 or 140 or 180))
                throw new ArgumentOutOfRangeException(nameof(monitors));
        }
        int width = monitors.Max(m => m.Left + m.Width) - monitors.Min(m => m.Left);
        int height = monitors.Max(m => m.Top + m.Height) - monitors.Min(m => m.Top);
        if (!Fits(width, height)) throw new ArgumentOutOfRangeException(nameof(monitors));
        var connected = new HashSet<int> { start };
        var pending = new Queue<int>();
        pending.Enqueue(start);
        while (pending.TryDequeue(out int i))
        {
            var a = monitors[i];
            for (int j = 0; j < monitors.Length; j++)
            {
                if (i == j) continue;
                var b = monitors[j];
                int dx = Math.Min(a.Left + a.Width, b.Left + b.Width) - Math.Max(a.Left, b.Left);
                int dy = Math.Min(a.Top + a.Height, b.Top + b.Height) - Math.Max(a.Top, b.Top);
                if (dx > 0 && dy > 0) throw new ArgumentException("Monitors overlap.");
                // MS-RDPEDISP 3.1.5.2 allows adjacency at just one point.
                if (dx >= 0 && dy >= 0 && connected.Add(j)) pending.Enqueue(j);
            }
        }
        if (connected.Count != monitors.Length) throw new ArgumentException("Disconnected monitor group.");
        return (width, height);
    }

    internal static IReadOnlyList<RdpMonitorBounds> Parse(PacketReader p, RdpSessionInfo info)
    {
        uint count = p.U32();
        if (count is < 1 or > 16 || count * 20 != p.Remaining) throw new InvalidDataException("Invalid monitor count.");
        var layout = new RdpMonitor[count];
        for (int i = 0; i < count; i++)
        {
            int x = (int)p.U32(), y = (int)p.U32();
            long width = (long)(int)p.U32() - x + 1, height = (long)(int)p.U32() - y + 1;
            uint flags = p.U32();
            if (flags > 1 || width is < 1 or > 8192 || height is < 1 or > 8192)
                throw new InvalidDataException("Invalid monitor bounds.");
            layout[i] = new(x, y, (int)width, (int)height, flags == 1);
        }
        try
        {
            if (Validate(layout, false) != (info.Width, info.Height)) throw new InvalidDataException("Monitor and bitmap bounds differ.");
        }
        catch (ArgumentException) { throw new InvalidDataException("Invalid monitor geometry."); }
        return Array.AsReadOnly(layout.Select(m => new RdpMonitorBounds(m.Left, m.Top, m.Width, m.Height, m.Primary)).ToArray());
    }
}
