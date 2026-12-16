namespace SuirenSDK.RDP;

/// <summary>Rectangle in desktop pixels. A zero-sized rectangle denotes a non-display event.</summary>
public readonly record struct RdpRegion(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width == 0 || Height == 0;
}

/// <summary>A centered, aspect-preserving viewport in host client pixels.</summary>
public sealed class RdpViewport
{
    public RdpRegion Bounds { get; }
    private readonly int width, height;

    public RdpViewport(RdpSessionInfo desktop, int clientWidth, int clientHeight)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        width = desktop.Width;
        height = desktop.Height;
        if (clientWidth <= 0 || clientHeight <= 0 || !MonitorLayout.Fits(width, height))
            throw new ArgumentOutOfRangeException(nameof(clientWidth));
        long w = Math.Min(clientWidth, (long)clientHeight * width / height);
        long h = Math.Min(clientHeight, (long)clientWidth * height / width);
        int cx = (int)Math.Max(1, w), cy = (int)Math.Max(1, h);
        Bounds = new((clientWidth - cx) / 2, (clientHeight - cy) / 2, cx, cy);
    }

    /// <summary>Reject clicks in margins. Match both edges when scaling between displays.</summary>
    public bool TryMapPointer(int clientX, int clientY, out int desktopX, out int desktopY)
    {
        desktopX = desktopY = 0;
        long x = (long)clientX - Bounds.X, y = (long)clientY - Bounds.Y;
        if (x < 0 || x >= Bounds.Width || y < 0 || y >= Bounds.Height) return false;
        desktopX = (int)(x * (width - 1) / Math.Max(1, Bounds.Width - 1));
        desktopY = (int)(y * (height - 1) / Math.Max(1, Bounds.Height - 1));
        return true;
    }
}

/// <summary>The desktop is valid only during the awaited callback. Never persist clipboard or audio events to a log.</summary>
public sealed record RdpPresentation(RdpEvent Update, RdpDesktopBuffer Desktop, RdpRegion DirtyRegion)
{
    public override string ToString() => nameof(RdpPresentation);
}

public sealed partial class RdpSession
{
    /// <summary>
    /// Run one event loop. Dispatch one callback at a time, with optional UI synchronization.
    /// Return false to stop without closing this session. Do not run a second reader.
    /// </summary>
    public async Task PresentAsync(Func<RdpPresentation, CancellationToken, ValueTask<bool>> present,
        SynchronizationContext? context = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(present);
        using var buffer = new RdpDesktopBuffer(Info);
        await foreach (var update in ReadEventsAsync(token).ConfigureAwait(false))
        {
            var dirty = default(RdpRegion);
            if (buffer.Apply(update))
                dirty = update is RdpBitmap r ? new(r.X, r.Y, r.Width, r.Height) : new(0, 0, buffer.Width, buffer.Height);
            var frame = new RdpPresentation(update, buffer, dirty);
            token.ThrowIfCancellationRequested();
            if (context is null || ReferenceEquals(context, SynchronizationContext.Current))
            {
                if (!await present(frame, token).ConfigureAwait(false)) return;
                continue;
            }
            if (!await DispatchAsync(context, present, frame, token).ConfigureAwait(false)) return;
        }
    }

    private static async Task<bool> DispatchAsync(SynchronizationContext context,
        Func<RdpPresentation, CancellationToken, ValueTask<bool>> present, RdpPresentation frame, CancellationToken token)
    {
        int claimed = 0;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A UI can stop pumping before a queued callback runs. An already running callback
        // retains its borrowed pixels until it finishes, including during cancellation.
        using var registration = token.Register(() =>
        {
            if (Interlocked.Exchange(ref claimed, 1) == 0) done.TrySetCanceled(token);
        });
        context.Post(async _ =>
        {
            if (Interlocked.Exchange(ref claimed, 1) != 0) return;
            try { done.TrySetResult(await present(frame, token)); }
            catch (OperationCanceledException ex) { done.TrySetCanceled(ex.CancellationToken); }
            catch (Exception ex) { done.TrySetException(ex); }
        }, null);
        return await done.Task.ConfigureAwait(false);
    }
}
