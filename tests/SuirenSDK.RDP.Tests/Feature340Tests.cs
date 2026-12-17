using SuirenSDK.RDP;

internal static class Feature340Tests
{
    internal static async Task Run()
    {
        await using var session = ManagerTests.Session();
        McsTests.Check(session.ConnectionQuality is { TcpRoundTrip:null, UdpRetransmissionRatio:null },"Unavailable link metrics remain unknown");
        var info=new byte[24];
        info[21]=125;
        McsTests.Check(RdpSession.DecodeRoundTrip(info)==TimeSpan.FromMilliseconds(32) && RdpSession.DecodeRoundTrip(info[..23])==null,"TCP_INFO microseconds and incomplete response");
        var fast=new RdpConnectionQuality(TimeSpan.FromMilliseconds(20),100,1);
        McsTests.Check(fast.RecommendedFramesPerSecond==60 && (fast with { UdpRetransmissions=12 }).RecommendedFramesPerSecond==15,"Adaptive presentation target");
        var queue=new RdpPaintQueue();
        using var buffer=new RdpDesktopBuffer(new(200,200,16));
        var f=new RdpPresentation(new RdpSessionDeactivated(),buffer,new(1,1,10,10));
        queue.Enqueue(f);
        McsTests.Check(queue.TryTakeAtRate(1,out _),"First render immediate");
        queue.Enqueue(f);
        McsTests.Check(!queue.TryTakeAtRate(1,out _) && queue.TryTake(out var r) && r==f.DirtyRegion,"Frame throttling preserves dirty regions");
        using var stream=new PacedStream(new MemoryStream(new byte[32768]),16384);
        var data=new byte[4000];
        McsTests.Check(await stream.ReadAsync(data)==1638,"Downstream burst bounded");
        try { _ = await stream.ReadAsync(data,new CancellationToken(true)); throw new Exception(); } catch(OperationCanceledException) {}
        try { new RdpClientOptions{ReceiveBytesPerSecond=65536,EnableReliableUdp=true}.Validate(); throw new Exception(); }
        catch(ArgumentException){McsTests.Check(true,"No unmetered secondary transport under rate limit");}
    }
}
