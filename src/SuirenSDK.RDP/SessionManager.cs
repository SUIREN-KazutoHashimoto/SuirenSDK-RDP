using System.Net;

namespace SuirenSDK.RDP;

public sealed record RdpSessionStatus(Guid Id, bool IsActive, RdpTermination? Termination,
    RdpTrafficStatistics Traffic, RdpGraphicsStatistics Graphics)
{
    public bool IsReconnecting { get; init; }
}

/// <summary>Owns independent sessions. Identifiers are local and remain stable across explicit reconnection.</summary>
public sealed class RdpSessionManager : IAsyncDisposable
{
    private sealed class Entry(RdpSession session)
    {
        internal RdpSession Session = session;
        internal bool Reconnecting;
        internal CancellationTokenSource Stop = new();
        internal TaskCompletionSource? ReconnectDone;
    }

    private readonly object gate = new();
    private readonly Dictionary<Guid, Entry> entries = [];
    private Task? disposing;

    /// <summary>Transfer ownership to the manager. Keep reading each session independently.</summary>
    public Guid Add(RdpSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposing is not null, this);
            if (session.IsClosed || entries.Values.Any(e => ReferenceEquals(e.Session, session)))
                throw new InvalidOperationException("A live unmanaged session is required.");
            var id = Guid.NewGuid();
            entries.Add(id, new(session));
            return id;
        }
    }

    public RdpSession Get(Guid id)
    {
        lock (gate) return Find(id).Session;
    }

    /// <summary>Local aggregate data only. No endpoint, clipboard, audio, credentials or input contents.</summary>
    public IReadOnlyList<RdpSessionStatus> Snapshot()
    {
        lock (gate)
        {
            return entries.Select(pair =>
            {
                var session = pair.Value.Session;
                var end = session.Completion;
                return new RdpSessionStatus(pair.Key, session.IsActive, end.IsCompletedSuccessfully ? end.Result : null,
                    session.TrafficStatistics, session.GraphicsStatistics) { IsReconnecting = pair.Value.Reconnecting };
            }).ToArray();
        }
    }

    /// <summary>One fresh TLS and NLA handshake. Only transport loss or timeout is eligible.</summary>
    public Task<RdpSession> ReconnectAsync(Guid id, NetworkCredential credential, RdpClientOptions options,
        IProgress<RdpStage>? progress = null, CancellationToken cancellationToken = default) =>
        ReplaceAsync(id, (session, token) => session.ReconnectAsync(credential, options, progress, token), cancellationToken);

    internal async Task<RdpSession> ReplaceAsync(Guid id, Func<RdpSession, CancellationToken, Task<RdpSession>> open,
        CancellationToken token)
    {
        Entry entry;
        TaskCompletionSource done;
        lock (gate)
        {
            entry = Find(id);
            if (entry.Reconnecting || !entry.Session.Completion.IsCompletedSuccessfully ||
                entry.Session.Completion.Result.Reason is not (RdpDisconnectReason.TransportLost or RdpDisconnectReason.Timeout))
                throw new InvalidOperationException("Session is ineligible for recovery.");
            entry.Reconnecting = true;
            done = entry.ReconnectDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(entry.Stop.Token, token);
            stop.Token.ThrowIfCancellationRequested();
            var next = await open(entry.Session, stop.Token).ConfigureAwait(false);
            lock (gate)
            {
                if (!stop.IsCancellationRequested && entries.TryGetValue(id, out var current) && current == entry)
                {
                    entry.Session = next;
                    return next;
                }
            }
            await next.DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException("Session removed during recovery.", stop.Token);
        }
        finally
        {
            lock (gate)
            {
                entry.Reconnecting = false;
                done.TrySetResult();
            }
        }
    }

    public async ValueTask<bool> RemoveAsync(Guid id)
    {
        Entry? entry;
        lock (gate)
        {
            if (!entries.Remove(id, out entry)) return false;
        }
        await StopAsync(entry).ConfigureAwait(false);
        return true;
    }

    private Entry Find(Guid id)
    {
        ObjectDisposedException.ThrowIf(disposing is not null, this);
        return entries.TryGetValue(id, out var entry) ? entry : throw new KeyNotFoundException("Unknown session.");
    }

    private static async Task StopAsync(Entry entry)
    {
        try
        {
            await entry.Stop.CancelAsync().ConfigureAwait(false);
            if (entry.ReconnectDone is { } done) await done.Task.ConfigureAwait(false);
        }
        finally
        {
            entry.Stop.Dispose();
            await entry.Session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource done;
        Entry[] snapshot;
        lock (gate)
        {
            if (disposing is not null) return new(disposing);
            done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            disposing = done.Task;
            snapshot = entries.Values.ToArray();
            entries.Clear();
        }
        return new(CloseAsync(snapshot, done));
    }

    private static async Task CloseAsync(Entry[] snapshot, TaskCompletionSource done)
    {
        try
        {
            await Task.WhenAll(snapshot.Select(StopAsync)).ConfigureAwait(false);
            done.TrySetResult();
        }
        catch (Exception ex) { done.TrySetException(ex); }
        await done.Task.ConfigureAwait(false);
    }
}
