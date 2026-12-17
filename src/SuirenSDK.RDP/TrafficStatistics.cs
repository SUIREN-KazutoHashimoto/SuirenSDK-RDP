using System.Diagnostics;

namespace SuirenSDK.RDP;

/// <summary>MCS user-data and fast-path payload totals from channel establishment. Excludes TLS, TCP and frame headers.</summary>
public readonly record struct RdpTrafficStatistics(long ReceivedBytes, long SentBytes, long ReceivedPackets, long SentPackets,
    TimeSpan? SinceLastReceive, TimeSpan? SinceLastSend);

internal sealed class TrafficCounter
{
    private long received, sent, reads, writes, lastRead, lastWrite;

    internal void Receive(int length)
    {
        lock (this) { received += length; reads++; lastRead = Stopwatch.GetTimestamp(); }
    }

    internal void Send(int length)
    {
        lock (this) { sent += length; writes++; lastWrite = Stopwatch.GetTimestamp(); }
    }

    internal RdpTrafficStatistics Snapshot()
    {
        lock (this)
        {
            long now = Stopwatch.GetTimestamp();
            return new(received, sent, reads, writes, reads == 0 ? null : Stopwatch.GetElapsedTime(lastRead, now),
                writes == 0 ? null : Stopwatch.GetElapsedTime(lastWrite, now));
        }
    }
}

public sealed partial class RdpSession
{
    public RdpTrafficStatistics TrafficStatistics => share.Mcs.Traffic.Snapshot();
}
