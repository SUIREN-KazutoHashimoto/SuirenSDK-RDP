using SuirenSDK.RDP;

internal static class Feature3170Tests
{
    internal static void Run()
    {
        var rail = new RemoteProgram("editor");
        var first = new RdpRemoteWindow(11, true, false) { Title = "private", X = 12, Width = 400 };
        rail.Observe(first);
        McsTests.Check(rail.Snapshot().Length == 0, "RAIL hides unconfirmed windows");
        rail.Observe(new RdpRemoteAppResult(0, 0));
        rail.Observe(new RdpRemoteWindow(11, false, false) { X = -12 });
        var current = rail.Snapshot().Single();
        McsTests.Check(current is { X: -12, Width:400, Title:"private" } && !current.ToString().Contains("private"),
            "partial window update merges without exposing titles in logs");
        McsTests.Check(rail.Control(current, RdpWindowCommand.Activate).SequenceEqual(new byte[]{2,0,9,0,11,0,0,0,1}) &&
            rail.Control(current, RdpWindowCommand.Restore).SequenceEqual(new byte[]{4,0,10,0,11,0,0,0,32,241}) &&
            rail.Move(current,-2,1,42,10).SequenceEqual(new byte[]{8,0,16,0,11,0,0,0,254,255,1,0,40,0,11,0}),
            "RAIL activation, restore and signed move orders");
        bool Stale(RdpRemoteWindow w)
        {
            try { rail.Control(w,RdpWindowCommand.Maximize); return false; }
            catch (InvalidOperationException) { return true; }
        }
        bool invalid = false;
        try { rail.Move(current, 1, 1, int.MaxValue, 10); } catch (ArgumentOutOfRangeException) { invalid = true; }
        rail.Observe(new RdpRemoteWindow(11,false,true));
        rail.Observe(new RdpRemoteWindow(11,true,false));
        McsTests.Check(invalid && Stale(first) && Stale(current) && Stale(rail.Snapshot().Single() with {}),
            "RAIL rejects invalid coordinates, foreign references and recycled identifiers");
    }
}
