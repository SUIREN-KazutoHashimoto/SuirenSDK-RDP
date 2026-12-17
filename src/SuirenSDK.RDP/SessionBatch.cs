using System.Diagnostics;

namespace SuirenSDK.RDP;

public sealed partial class RdpSessionManager
{
    private int reserved;
    private readonly CancellationTokenSource closing = new();
    private readonly HashSet<Task> batches = [];
    public int Capacity { get; }

    public RdpSessionManager() => Capacity = int.MaxValue;
    public RdpSessionManager(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
    }

    /// <summary>Each factory transfers a new session to this batch. Factories must observe cancellation.
    /// The caller owns the receive loops. IDs preserve input order.</summary>
    public async Task<IReadOnlyList<Guid>> OpenBatchAsync(
        IReadOnlyList<Func<CancellationToken, Task<RdpSession>>> factories,
        int maxConcurrent = 4, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factories);
        if (maxConcurrent is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(maxConcurrent));
        if (factories.Count is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(factories));
        var work = factories.ToArray();
        if (work.Any(f => f is null)) throw new ArgumentException("Null connection factory.");
        var opened = new RdpSession?[work.Length];
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposing != null, this);
            if (work.Length > Capacity - reserved - entries.Count) throw new InvalidOperationException("Session capacity exceeded.");
            reserved += work.Length;
            batches.Add(done.Task);
        }
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closing.Token);
            await Parallel.ForEachAsync(Enumerable.Range(0,work.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = maxConcurrent, CancellationToken = stop.Token
            }, async (index, token) =>
            {
                token.ThrowIfCancellationRequested();
                var session = await work[index](token).ConfigureAwait(false);
                if (session is null) throw new InvalidOperationException("Missing connection.");
                lock (gate)
                {
                    if (entries.Values.Any(e => ReferenceEquals(e.Session, session)) || opened.Contains(session))
                        throw new InvalidOperationException("Factory must supply a fresh session.");
                    opened[index] = session;
                }
            }).ConfigureAwait(false);

            lock (gate)
            {
                stop.Token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposing != null, this);
                if (opened.Any(s => s is null || s.IsClosed))
                    throw new InvalidOperationException("A batch member has closed.");
                var ids = new Guid[work.Length];
                for (int index = 0; index < ids.Length; ++index)
                {
                    ids[index] = Guid.NewGuid();
                    entries.Add(ids[index],new(opened[index]!));
                }
                reserved -= work.Length;
                return ids;
            }
        }
        catch
        {
            lock (gate) reserved -= work.Length;
            await Task.WhenAll(opened.OfType<RdpSession>().Select(s => s.DisposeAsync().AsTask())).ConfigureAwait(false);
            throw;
        }
        finally
        {
            lock (gate) batches.Remove(done.Task);
            done.TrySetResult();
        }
    }

    public async Task<int> RemoveBatchAsync(IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var removed = await Task.WhenAll(ids.Distinct().ToArray().Select(id => RemoveAsync(id).AsTask())).ConfigureAwait(false);
        return removed.Count(b => b);
    }
}

public sealed partial class RdpSession
{
    private readonly long startedAt = Stopwatch.GetTimestamp();
    private long lastInput, endedAt;
    public TimeSpan Uptime => Age(startedAt);
    /// <summary>Time since the last successfully sent input PDU, including keyboard synchronization.</summary>
    public TimeSpan InputIdleTime => Age(Math.Max(startedAt, Volatile.Read(ref lastInput)));
    private TimeSpan Age(long start)
    {
        var end = Volatile.Read(ref endedAt);
        return Stopwatch.GetElapsedTime(start, Math.Max(start,end == 0 ? Stopwatch.GetTimestamp() : end));
    }
}

/// <summary>Coalesce dirty regions while applying all received events to the caller's desktop.
/// Access pixels only on the desktop owner thread. This object stores no pixels.</summary>
public sealed partial class RdpPaintQueue
{
    private readonly object gate = new();
    private bool paused;
    private int width, height;
    private RdpRegion pending;
    public bool Paused { get { lock (gate) return paused; } set { lock (gate) paused = value; } }

    public void Enqueue(RdpPresentation frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (gate)
        {
            var r = frame.DirtyRegion;
            int w = frame.Desktop.Width, h = frame.Desktop.Height;
            if (width != w || height != h)
            {
                (width,height) = (w,h);
                pending = new(0,0,w,h);
            }
            else if (!r.IsEmpty)
            {
                if (r.Width < 0 || r.Height < 0 || r.X < 0 || r.Y < 0 || r.Width > w - r.X || r.Height > h - r.Y)
                    throw new ArgumentException("Invalid dirty region.");
                if (pending.IsEmpty) pending = r;
                else
                {
                    int x = Math.Min(r.X,pending.X), y = Math.Min(r.Y,pending.Y);
                    pending = new(x,y,Math.Max(r.X+r.Width,pending.X+pending.Width)-x,
                        Math.Max(r.Y+r.Height,pending.Y+pending.Height)-y);
                }
            }
        }
    }

    public bool TryTake(out RdpRegion region)
    {
        lock (gate)
        {
            region = default;
            if (paused || pending.IsEmpty) return false;
            region = pending;
            pending = default;
            return true;
        }
    }
}
