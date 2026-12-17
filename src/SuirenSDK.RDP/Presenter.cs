namespace SuirenSDK.RDP;

/// <summary>A centered, aspect-preserving viewport in host client pixels.</summary>
public sealed class RdpViewport
{
    public RdpRegion Bounds { get; }
    private readonly int width, height;

    public RdpViewport(RdpSessionInfo desktop, int clientWidth, int clientHeight)
        : this(desktop,clientWidth,clientHeight,true) { }

    public RdpViewport(RdpSessionInfo desktop, int clientWidth, int clientHeight, bool maintainAspectRatio)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        width = desktop.Width;
        height = desktop.Height;
        if (clientWidth <= 0 || clientHeight <= 0 || !MonitorLayout.Fits(width, height))
            throw new ArgumentOutOfRangeException(nameof(clientWidth));
        if (!maintainAspectRatio) { Bounds = new(0,0,clientWidth,clientHeight); return; }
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
    /// Closing a session skips queued callbacks and waits for a running callback in this loop.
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

    private async Task<bool> DispatchAsync(SynchronizationContext context,
        Func<RdpPresentation, CancellationToken, ValueTask<bool>> present, RdpPresentation frame, CancellationToken token)
    {
        // A stopped UI loop may hold on to the posted state indefinitely. Clear the
        // delegate on cancellation or session close, releasing the frame and the app.
        var work = new PresentationWork(async () =>
        {
            token.ThrowIfCancellationRequested();
            return !IsClosed && await present(frame, token);
        });
        using var registration = token.UnsafeRegister(static (state, ct) => ((PresentationWork)state!).Cancel(ct), work);
        context.Post(static state => ((PresentationWork)state!).Run(), work);
        if (await Task.WhenAny(work.Result, Completion).ConfigureAwait(false) == Completion)
            work.Stop();
        // A running callback owns the borrowed pixels until its await completes.
        return await work.Result.ConfigureAwait(false);
    }

    private sealed class PresentationWork(Func<ValueTask<bool>> invoke)
    {
        private Func<ValueTask<bool>>? callback = invoke;
        private readonly TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<bool> Result => done.Task;
        internal void Cancel(CancellationToken token)
        {
            if (Interlocked.Exchange(ref callback, null) is not null) done.TrySetCanceled(token);
        }
        internal void Stop()
        {
            if (Interlocked.Exchange(ref callback, null) is not null) done.TrySetResult(false);
        }
        internal async void Run()
        {
            var run = Interlocked.Exchange(ref callback, null);
            if (run is null) return;
            try { done.TrySetResult(await run()); }
            catch (OperationCanceledException ex) { done.TrySetCanceled(ex.CancellationToken); }
            catch (Exception ex) { done.TrySetException(ex); }
        }
    }
}
