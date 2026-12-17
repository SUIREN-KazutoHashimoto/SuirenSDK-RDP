using SuirenSDK.RDP;
using System.Diagnostics;
using System.Diagnostics.Metrics;
internal static class Feature3200Tests
{
    internal static async Task Run()
    {
        using var listener = new MeterListener();
        var measurements = new List<string>();
        listener.InstrumentPublished = (i,l) => { if (i.Meter.Name==RdpDiagnostics.SourceName) l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((instrument,value,tags,state)=>measurements.Add(instrument.Name));
        listener.SetMeasurementEventCallback<double>((instrument,value,tags,state)=>measurements.Add(instrument.Name));
        listener.Start();
        string? stage = null;
        using var tracer = new ActivityListener {
            ShouldListenTo = s => s.Name==RdpDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> context) => ActivitySamplingResult.AllData,
            ActivityStopped = a => stage = a.GetTagItem("rdp.stage") as string
        };
        ActivitySource.AddActivityListener(tracer);
        var diagnostics = new RdpDiagnostics();
        diagnostics.Report(RdpStage.SessionActive);
        diagnostics.Report((RdpStage)123456);
        McsTests.Check(stage=="SessionActive" && measurements.SequenceEqual(["rdp.stages"]), "Diagnostics only emits enum stages");
        var id = new object();
        var before = new RdpSessionSample(id,0,default,default);
        var after = new RdpSessionSample(id,Stopwatch.Frequency,new(12,4,1,1,null,null),new(2,300,12,default));
        McsTests.Check(diagnostics.Observe(before)==null && diagnostics.Observe(after) is {PixelsPerSecond:300,ReceivedBytesPerSecond:12} &&
            diagnostics.Observe(new(new object(),Stopwatch.Frequency*2,default,default))==null && measurements.Count==4,
            "Separate session baselines and numeric rates only");
        var mock = new RdpMockSession(new(800,600,16),new RdpMockStep(TimeSpan.Zero,new RdpBitmap(3,4,1,1,new byte[]{1,2,3,4})),
            new(TimeSpan.Zero,new RdpSessionDeactivated()),new(TimeSpan.Zero,new RdpSessionReactivated(new(640,480,16))));
        List<RdpRegion> seen = [];
        await mock.PresentAsync((view,ct)=>{seen.Add(view.DirtyRegion);return ValueTask.FromResult(true);});
        McsTests.Check(seen.SequenceEqual([new RdpRegion(3,4,1,1),new(0,0,800,600),new(0,0,640,480)]),
            "Offline presenter delivers screen lifecycle in order");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { await mock.PresentAsync((_,_)=>throw new Exception(),cancel.Token); throw new Exception(); }
        catch (OperationCanceledException) { McsTests.Check(true,"Offline presenter honors cancellation before dispatch"); }
    }
}
