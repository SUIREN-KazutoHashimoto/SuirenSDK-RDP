using SuirenSDK.RDP;

internal static class Feature400beta2Tests
{
    internal static void Run()
    {
        using var desktop = new RdpDesktopBuffer(new(1920,1080,32));
        var queue = new RdpPaintQueue();
        var image = new RdpBitmap(0,0,1,1,new byte[]{10,20,30,255});
        try { queue.Enqueue(new(image,desktop,new(1920,0,1,1))); throw new Exception(); }
        catch(ArgumentException) { McsTests.Check(!queue.TryTake(out _),"Bad first dirty region leaves no pending paint"); }
        var a = new RdpPresentation(image,desktop,new(16,20,8,8));
        var b = a with {DirtyRegion=new(1024,768,4,4)};
        queue.Enqueue(a);
        McsTests.Check(queue.TryTake(out var first) && first==new RdpRegion(0,0,1920,1080),"Initial valid paint covers the desktop");
        queue.Paused = true;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<10000;i++) { queue.Enqueue(a); queue.Enqueue(b); }
        long allocated = GC.GetAllocatedBytesForCurrentThread()-start;
        McsTests.Check(allocated < 65536 && !queue.TryTake(out _),"Paused paint coalesces 20,000 updates without growing a message queue");
        queue.Paused=false;
        McsTests.Check(queue.TryTake(out var resumed) && resumed==new RdpRegion(16,20,1012,752) && !queue.TryTake(out _),
            "Resuming consumes one aggregate region");
        using var source = new MemoryStream();
        var writer = new RdpFrameRecorder(source,true);
        for(int n=0;n<1000;n++) writer.Write(TimeSpan.FromMilliseconds(n),image);
        source.Position=0;
        for(int n=0;n<1000;n++)
        {
            var frame = RdpFramePlayback.Read(source);
            if(frame?.Elapsed!=TimeSpan.FromMilliseconds(n) || !frame.Image.Bgra32.Span.SequenceEqual(image.Bgra32.Span))
                throw new InvalidDataException();
        }
        McsTests.Check(RdpFramePlayback.Read(source)==null,"1,000 timestamped frames roundtrip and stop at EOF");
    }
}
