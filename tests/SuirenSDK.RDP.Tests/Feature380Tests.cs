using SuirenSDK.RDP;

internal static class Feature380Tests
{
    internal static async Task Run()
    {
        var position=new RdpPointerTracker();
        var desktop=new RdpSessionInfo(800,600,16);
        position.Move(.4,.4,desktop);
        McsTests.Check(position.Move(.4,.4,desktop)==new RdpPointerPosition(1,1) && position.Move(-90,888,desktop)==new RdpPointerPosition(0,599),"Relative pointer fractions and desktop edges");
        McsTests.Check(position.AccumulateScroll(-.7)==0 && position.AccumulateScroll(.8,true)==0 && position.AccumulateScroll(-.4)==-1 && position.AccumulateScroll(.5,true)==1,"Independent trackpad axes");
        var wire=new ScriptedStream([]);
        var mcs=new McsConnection(wire,1010,1007);
        await using var readOnly=new RdpSession(new(mcs,1,1002,desktop),new(mcs),options:new(){ViewOnly=true});
        foreach(Func<ValueTask> send in new Func<ValueTask>[] {()=>readOnly.SendKeyAsync(30,true),()=>readOnly.SendPointerAsync(1,1,RdpPointerAction.Move),()=>readOnly.SynchronizeKeyboardAsync(0),()=>readOnly.SendKeyChordAsync([new(27)])})
        {
            try { await send();throw new Exception(); } catch(InvalidOperationException){}
        }
        McsTests.Check(wire.Sent.Count==0 && readOnly.IsActive,"View-only refuses all input before sending");
        try { new RdpClientOptions{ViewOnly=true,EnableClipboardFiles=true}.Validate();throw new Exception(); } catch(ArgumentException){}
        var other=new McsConnection(new ScriptedStream([]),1010,1007);
        await using var keys=new RdpSession(new(other,1,1002,desktop),new(other),options:new(){BlockWindowsKeys=true});
        try { await keys.SendKeyChordAsync([new(29),new(0x5b,true)]);throw new Exception(); } catch(InvalidOperationException){}
        await keys.SendKeyAsync(30,true);
        McsTests.Check(keys.TrafficStatistics.SentPackets==1,"Blocked system chord cannot send partial modifiers");
    }
}
