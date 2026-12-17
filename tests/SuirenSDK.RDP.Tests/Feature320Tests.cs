using SuirenSDK.RDP;

internal static class Feature320Tests
{
    internal static async Task Run()
    {
        await using var group = new RdpSessionManager(3);
        var events = new List<int>();
        Func<CancellationToken,Task<RdpSession>> Open(int n) => async token =>
        {
            events.Add(n);
            await Task.Yield();
            return ManagerTests.Session();
        };
        var ids = await group.OpenBatchAsync([Open(0),Open(1)],1);
        McsTests.Check(events.SequenceEqual(new[]{0,1}) && ids.Count==2 && group.Snapshot().Count==2,"Batch queues and transfers in order");
        try { await group.OpenBatchAsync([Open(2),Open(3)]); throw new Exception(); }
        catch(InvalidOperationException) { McsTests.Check(events.Count==2,"Capacity checked before opening"); }
        var left=group.Get(ids[0]);
        await left.SendKeyAsync(32,true);
        McsTests.Check(left.InputIdleTime <= left.Uptime,"Session idle time counts successful input");
        McsTests.Check(await group.RemoveBatchAsync([ids[0],ids[0]])==1 && left.IsClosed && group.Get(ids[1]).IsActive,"Batch removal scoped to distinct ids");
        var duration=left.Uptime;
        var extra=ManagerTests.Session();
        try { await group.OpenBatchAsync([_=>Task.FromResult(extra),_=>throw new IOException()],1); throw new Exception(); }
        catch(IOException) { McsTests.Check(extra.IsClosed && group.Snapshot().Count==1 && left.Uptime==duration,"Failed batch cleans up without affecting existing sessions"); }
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait=group.OpenBatchAsync([async ct=>{ ready.SetResult(); await Task.Delay(-1,ct); throw new Exception(); }]);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await group.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        try { await wait; throw new Exception(); } catch(OperationCanceledException) { McsTests.Check(true,"Shutdown drains pending batch"); }
        var queue=new RdpPaintQueue();
        using var desktop=new RdpDesktopBuffer(new(200,200,16));
        void Patch(int x,int y) => queue.Enqueue(new(new RdpBitmap(x,y,1,1,new byte[4]),desktop,new(x,y,1,1)));
        Patch(1,1);
        McsTests.Check(queue.TryTake(out var all) && all.Width==200,"First presentation invalidates full surface");
        queue.Paused=true;
        Patch(4,9); Patch(9,5);
        McsTests.Check(!queue.TryTake(out _),"Pause retains updates");
        queue.Paused=false;
        McsTests.Check(queue.TryTake(out var region) && region==new RdpRegion(4,5,6,5) && !queue.TryTake(out _),"Coalesced dirty rectangle on resume");
    }
}
