namespace SuirenSDK.RDP;

/// <summary>Cumulative decoded graphics, excluding transport headers, cursors, application paint and network waits.</summary>
public readonly record struct RdpGraphicsStatistics(long Rectangles, long Pixels, long EncodedBodyBytes, TimeSpan DecodeTime);

public sealed partial class RdpSession
{
    private readonly object statisticsLock = new();
    private long totalRectangles, totalPixels, totalBytes;
    private TimeSpan totalDecodeTime;
    private DrawingOrders? orders;
    private FastPathFragments? fragments;
    private readonly Action<PacketReader, int> readOrders;

    public RdpGraphicsStatistics GraphicsStatistics
    {
        get
        {
            lock (statisticsLock) return new(totalRectangles, totalPixels, totalBytes, totalDecodeTime);
        }
    }

    private void ResetGraphics(RdpSessionInfo? info)
    {
        fragments = info?.MaxFastPathUpdateBytes > 0 ? new() : null;
        orders = info is not null && (info.DrawingOrdersEnabled || remoteProgram is not null)
            ? new(info, remoteProgram is null ? null : pending) : null;
    }

    private void ReadOrders(PacketReader body, int count)
    {
        if (count == 0) { body.End(); return; }
        if (orders is null) throw new RdpUnsupportedException("Drawing orders were not negotiated.");
        int bytes = body.Remaining;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        var rectangles = orders.Decode(body, count);
        EmitRectangles(rectangles, bytes, start);
    }
}
