using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;

namespace SuirenSDK.RDP;

public sealed record RdpConnectionQuality(TimeSpan? TcpRoundTrip, long? UdpTransmissions, long? UdpRetransmissions)
{
    public double? UdpRetransmissionRatio => UdpTransmissions > 0 && UdpRetransmissions.HasValue
        ? (double)UdpRetransmissions.Value / UdpTransmissions.Value : null;

    public int RecommendedFramesPerSecond => (TcpRoundTrip?.TotalMilliseconds,UdpRetransmissionRatio) switch
    {
        (>= 250,_) or (_,>= 0.1) => 15,
        (>= 100,_) or (_,>= 0.03) or (null,_) => 30,
        _ => 60
    };
}

public sealed partial class RdpSession
{
    public RdpConnectionQuality ConnectionQuality
    {
        get
        {
            var mcs = share.Mcs;
            var counters = mcs.Tunnel?.Transport?.Counters;
            return new(RoundTrip(mcs.DirectSocket),counters?.Data,counters?.Retries);
        }
    }

    // Windows SIO_TCP_INFO, TCP_INFO_v0. Never open a second socket for telemetry.
    internal static TimeSpan? RoundTrip(Socket? socket)
    {
        if (!OperatingSystem.IsWindows() || socket == null) return null;
        try
        {
            var info = new byte[128];
            int length = socket.IOControl(unchecked((int)0xd8000027),new byte[4],info);
            return DecodeRoundTrip(info.AsSpan(0,length));
        }
        catch (Exception e) when(e is SocketException or ObjectDisposedException or NotSupportedException) { return null; }
    }

    internal static TimeSpan? DecodeRoundTrip(ReadOnlySpan<byte> info)
    {
        if (info.Length < 24) return null;
        uint us = BinaryPrimitives.ReadUInt32LittleEndian(info[20..]);
        return us is 0 or uint.MaxValue ? null : TimeSpan.FromTicks(us * 10L);
    }
}

public sealed partial class RdpPaintQueue
{
    private long lastPaint;

    /// <summary>Poll on a UI timer. If throttled the pending region remains queued for the next tick.</summary>
    public bool TryTakeAtRate(int framesPerSecond, out RdpRegion region)
    {
        if (framesPerSecond is < 1 or > 240) throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        lock (gate)
        {
            region = default;
            long now = Stopwatch.GetTimestamp();
            if (lastPaint != 0 && now - lastPaint < Stopwatch.Frequency / framesPerSecond) return false;
            if (!TryTake(out region)) return false;
            lastPaint = now;
            return true;
        }
    }
}

// Pace only the single downstream MCS reader. No delay for the first chunk or for input writes.
internal sealed class PacedStream(Stream inner, int rate) : Stream
{
    private long due;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (buffer.IsEmpty) return 0;
        var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(),due);
        if (wait >= TimeSpan.FromMilliseconds(2)) await Task.Delay(wait,token).ConfigureAwait(false);
        int n = await inner.ReadAsync(buffer[..Math.Min(buffer.Length,rate/10)],token).ConfigureAwait(false);
        due = Math.Max(Stopwatch.GetTimestamp(),due) + n * Stopwatch.Frequency / rate;
        return n;
    }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data,CancellationToken token=default) => inner.WriteAsync(data,token);
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    public override bool CanRead => inner.CanRead;
    public override bool CanWrite => inner.CanWrite;
    public override bool CanSeek => false;
    public override int Read(byte[] b,int o,int n) => throw new NotSupportedException();
    public override void Write(byte[] b,int o,int n) => throw new NotSupportedException();
    public override long Length => throw new NotSupportedException();
    public override long Position { get=>throw new NotSupportedException(); set=>throw new NotSupportedException(); }
    public override void SetLength(long n) => throw new NotSupportedException();
    public override long Seek(long n,SeekOrigin origin) => throw new NotSupportedException();
}
