using System.Diagnostics;

namespace SuirenSDK.RDP;

/// <summary>Payload and decoded rectangle rates. These are neither link speed nor displayed FPS.</summary>
public readonly record struct RdpSessionRates(TimeSpan Interval, double ReceivedBytesPerSecond,
    double SentBytesPerSecond, double RectanglesPerSecond, double PixelsPerSecond, TimeSpan DecodeTime);

/// <summary>Local counters only. Holds no session, user, endpoint or content references.</summary>
public sealed class RdpSessionSample
{
    private readonly object source;
    private readonly long timestamp;
    public RdpTrafficStatistics Traffic { get; }
    public RdpGraphicsStatistics Graphics { get; }

    internal RdpSessionSample(object source, long timestamp, RdpTrafficStatistics traffic, RdpGraphicsStatistics graphics)
        => (this.source, this.timestamp, Traffic, Graphics) = (source, timestamp, traffic, graphics);

    /// <summary>Returns false for coincident, reversed or different session samples, including reconnects.</summary>
    public bool TryMeasureSince(RdpSessionSample previous, out RdpSessionRates rates)
    {
        ArgumentNullException.ThrowIfNull(previous);
        rates = default;
        if (!ReferenceEquals(source, previous.source) || timestamp <= previous.timestamp) return false;
        TimeSpan interval = Stopwatch.GetElapsedTime(previous.timestamp,timestamp);
        if (interval <= TimeSpan.Zero) return false;
        double seconds = interval.TotalSeconds;
        rates = new(interval, (Traffic.ReceivedBytes - previous.Traffic.ReceivedBytes) / seconds,
            (Traffic.SentBytes - previous.Traffic.SentBytes) / seconds,
            (Graphics.Rectangles - previous.Graphics.Rectangles) / seconds,
            (Graphics.Pixels - previous.Graphics.Pixels) / seconds,
            Graphics.DecodeTime - previous.Graphics.DecodeTime);
        return true;
    }
}

public sealed partial class RdpSession
{
    private readonly object sampleSource = new();

    /// <summary>Sample cumulative counters with a monotonic clock. No background task or network operation.</summary>
    public RdpSessionSample Sample()
    {
        lock (sampleSource)
        {
            var traffic = TrafficStatistics;
            var graphics = GraphicsStatistics;
            return new(sampleSource, Stopwatch.GetTimestamp(), traffic, graphics);
        }
    }
}
