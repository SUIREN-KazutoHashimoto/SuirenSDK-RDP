using SuirenSDK.RDP;

internal static class ManagerTests
{
    private static RdpSession Session(byte[]? bytes = null)
    {
        var mcs = new McsConnection(new ScriptedStream(bytes ?? []), 1010, 1007);
        return new RdpSession(new(mcs, 1, 1002, new(200, 200, 16)), new(mcs));
    }

    private static async Task LoseAsync(RdpSession session)
    {
        try { await session.ReadEventAsync(); throw new Exception(); }
        catch (RdpException ex) when (ex.Error == RdpError.Disconnected) { }
    }

    internal static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var owner = new RdpSessionManager();
        var left = Session(Convert.FromHexString("008021011B000100010000000000C700C700C800C800100001040500F3409C00F8"));
        var right = Session();
        var a = owner.Add(left);
        var b = owner.Add(right);
        try { owner.Add(left); throw new Exception("Duplicate ownership."); } catch (InvalidOperationException) { }
        await left.ReadEventAsync();
        await right.SendKeyAsync(0x1d, true);
        var snapshot = owner.Snapshot();
        McsTests.Check(a != b && snapshot.Count == 2 && snapshot.Single(s => s.Id == a) is
            { Graphics.Pixels: 40000, Traffic.ReceivedPackets: 1, Traffic.ReceivedBytes: 30, Traffic.SentBytes: 0 } &&
            snapshot.Single(s => s.Id == b) is { Graphics.Pixels: 0, Traffic.SentPackets: 1, Traffic.ReceivedPackets: 0 } &&
            right.TrafficStatistics.SinceLastSend.HasValue, "Independent session traffic and graphics statistics");
        await LoseAsync(left);
        McsTests.Check(owner.Snapshot().Single(s => s.Id == a).Termination?.Reason == RdpDisconnectReason.TransportLost &&
            owner.Get(b).IsActive, "Transport loss does not close another session");
        var next = Session();
        var recovered = await owner.ReplaceAsync(a, (previous, token) =>
        {
            if (previous != left || !previous.IsClosed) throw new Exception();
            return Task.FromResult(next);
        }, deadline.Token);
        McsTests.Check(recovered == next && owner.Get(a) == next && next.TrafficStatistics.SentBytes == 0,
            "Recovery replaces the session without replaying input");
        await right.DisconnectAsync();
        try { await owner.ReplaceAsync(b, (_, _) => throw new Exception(), default); throw new Exception(); }
        catch (InvalidOperationException) { McsTests.Check(true, "Local close cannot trigger transport recovery"); }
        await LoseAsync(next);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = owner.ReplaceAsync(a, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new Exception("No cancellation.");
        }, deadline.Token);
        await entered.Task.WaitAsync(deadline.Token);
        McsTests.Check(owner.Snapshot().Single(s => s.Id == a).IsReconnecting, "Recovery progress is visible without exposing credentials");
        try { await owner.ReplaceAsync(a, (_, _) => throw new Exception(), default); throw new Exception(); }
        catch (InvalidOperationException) { McsTests.Check(true, "No overlapping recovery attempts"); }
        if (!await owner.RemoveAsync(a)) throw new Exception();
        try { await opening; throw new Exception(); }
        catch (OperationCanceledException)
        {
            McsTests.Check(!deadline.IsCancellationRequested && !await owner.RemoveAsync(a),
                "Removing a session cancels pending recovery and is idempotent");
        }

        var stale = Session();
        var staleId = owner.Add(stale);
        await LoseAsync(stale);
        var late = new TaskCompletionSource<RdpSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = owner.ReplaceAsync(staleId, (_, _) => late.Task, deadline.Token);
        var remove = owner.RemoveAsync(staleId).AsTask();
        var extra = Session();
        late.SetResult(extra);
        await remove.WaitAsync(deadline.Token);
        try { await old; throw new Exception(); }
        catch (OperationCanceledException) { McsTests.Check(extra.IsClosed, "Late connection discarded after removal"); }

        var live = Session();
        owner.Add(live);
        await Task.WhenAll(owner.DisposeAsync().AsTask(), owner.DisposeAsync().AsTask()).WaitAsync(deadline.Token);
        McsTests.Check(live.IsClosed && owner.Snapshot().Count == 0, "Manager disposal closes its remaining sessions");
    }
}
