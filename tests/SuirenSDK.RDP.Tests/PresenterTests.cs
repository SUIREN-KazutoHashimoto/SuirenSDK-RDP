using SuirenSDK.RDP;

internal static class PresenterTests
{
    private sealed class Dispatcher : SynchronizationContext
    {
        public int Posts;
        internal TaskCompletionSource<Action> Next { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Post(SendOrPostCallback d, object? state) { Posts++; Next.SetResult(() => d(state)); }
    }

    internal static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var info = new RdpSessionInfo(200, 200, 16);
        var view = new RdpViewport(info, 400, 300);
        McsTests.Check(view.Bounds == new RdpRegion(50, 0, 300, 300) &&
            !view.TryMapPointer(49, 150, out _, out _) && !view.TryMapPointer(350, 150, out _, out _) &&
            view.TryMapPointer(349, 299, out int x, out int y) && x == 199 && y == 199 &&
            !view.TryMapPointer(int.MinValue, int.MaxValue, out _, out _), "Aspect-fit mapping excludes margins and preserves the last pixel");
        using var desktop = new RdpDesktopBuffer(info);
        desktop.Apply(new RdpBitmap(10, 20, 1, 2, new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 }));
        byte[] dest = new byte[12];
        Array.Fill(dest, (byte)123);
        desktop.CopyRegionTo(new(10, 20, 1, 2), dest, 8);
        McsTests.Check(dest.AsSpan().SequenceEqual(new byte[] { 1, 2, 3, 255, 123, 123, 123, 123, 4, 5, 6, 255 }),
            "Partial desktop copy respects pitch and preserves destination padding");
        try { desktop.CopyRegionTo(new(0, 0, 1, 2), dest, int.MaxValue); throw new Exception(); }
        catch (ArgumentException) { McsTests.Check(true, "Reject overflowing image strides"); }
        var borrowed = desktop.Bgra32;
        desktop.Dispose();
        McsTests.Check(!borrowed.Span.ContainsAnyExcept((byte)0), "Released surface clears outstanding pixel views");
        byte[] tile = Convert.FromHexString("008021011B000100010000000000C700C700C800C800100001040500F3409C00F8");
        var wire = new ScriptedStream([.. tile, .. tile, .. tile, .. tile]);
        var mcs = new McsConnection(wire, 1010, 1007);
        await using var session = new RdpSession(new(mcs, 1, 1002, info), new(mcs));
        var ui = new Dispatcher();
        RdpDesktopBuffer? observed = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = session.PresentAsync(async (current, token) =>
        {
            observed = current.Desktop;
            if (current.DirtyRegion != new RdpRegion(0, 0, 200, 200) || observed.Bgra32.Span[2] != 255)
                throw new Exception("Incorrect UI update.");
            await release.Task.WaitAsync(token);
            return false;
        }, ui, timeout.Token);
        (await ui.Next.Task.WaitAsync(timeout.Token))();
        McsTests.Check(!loop.IsCompleted && wire.Position == tile.Length && observed is not null && ui.Posts == 1,
            "Pending UI callback prevents further reads");
        release.TrySetResult();
        await loop.WaitAsync(timeout.Token);
        try { _ = observed!.Bgra32; throw new Exception(); }
        catch (ObjectDisposedException) { McsTests.Check(!session.IsClosed, "Stopping the presenter frees pixels and leaves the session open"); }
        var failed = new Dispatcher();
        var error = session.PresentAsync((_, _) => throw new InvalidOperationException("application"), failed, timeout.Token);
        (await failed.Next.Task.WaitAsync(timeout.Token))();
        try { await error; throw new Exception("UI exception lost."); }
        catch (InvalidOperationException ex) when (ex.Message == "application")
        { McsTests.Check(!session.IsClosed, "UI errors reach the presenter caller without aborting the transport"); }
        var blocked = new Dispatcher();
        using var cancel = new CancellationTokenSource();
        bool late = false;
        var wait = session.PresentAsync((_, _) => { late = true; return ValueTask.FromResult(false); }, blocked, cancel.Token);
        var callback = await blocked.Next.Task.WaitAsync(timeout.Token);
        cancel.Cancel();
        try { await wait.WaitAsync(timeout.Token); throw new Exception(); }
        catch (OperationCanceledException) { }
        callback();
        McsTests.Check(!late && !session.IsClosed && await session.ReadEventAsync() is RdpBitmap,
            "Cancellation removes queued UI work without advancing the stream");

        var next = new McsConnection(new ScriptedStream(tile), 1010, 1007);
        await using var closing = new RdpSession(new(next, 1, 1002, info), new(next));
        var abandoned = new Dispatcher();
        var pending = closing.PresentAsync((_, _) => { late = true; return ValueTask.FromResult(true); }, abandoned);
        var posted = await abandoned.Next.Task.WaitAsync(timeout.Token);
        await closing.DisconnectAsync();
        await pending.WaitAsync(timeout.Token);
        posted();
        McsTests.Check(!late && pending.IsCompletedSuccessfully && (await closing.Completion).Reason == RdpDisconnectReason.LocalClose,
            "Closing the session releases a stalled UI queue without a viewer cancellation token");

        var last = new McsConnection(new ScriptedStream(tile), 1010, 1007);
        await using var drawing = new RdpSession(new(last, 1, 1002, info), new(last));
        var active = new Dispatcher();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReadOnlyMemory<byte> retained = default;
        var paint = drawing.PresentAsync(async (frame, _) =>
        {
            retained = frame.Desktop.Bgra32;
            await resume.Task.WaitAsync(timeout.Token);
            if (retained.Span[2] != 255) throw new Exception("Borrowed pixels cleared too early.");
            return true;
        }, active);
        (await active.Next.Task.WaitAsync(timeout.Token))();
        await drawing.DisconnectAsync();
        McsTests.Check(!paint.IsCompleted && retained.Span[2] == 255,
            "An active callback retains its pixels through session shutdown");
        resume.SetResult();
        await paint.WaitAsync(timeout.Token);
        McsTests.Check(!retained.Span.ContainsAnyExcept((byte)0), "The last callback releases its pixels on completion");
    }
}
