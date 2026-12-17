using SuirenSDK.RDP;

internal static class Feature3190Tests
{
    internal static async Task Run()
    {
        using var screen = new RdpDesktopBuffer(new(800,600,32));
        screen.Apply(new RdpBitmap(4,4,4,2,Enumerable.Range(1,32).Select(n=>(byte)n).ToArray()));
        var small = RdpScreenCapture.Copy(screen,new(4,4,4,2),2);
        var full = RdpScreenCapture.Copy(screen,new(4,4,4,2));
        screen.Dispose();
        McsTests.Check(small is {Width:2, Height:1} && small.Bgra32.Span[4]==9 && full.Bgra32.Span[^1]==32,
            "Cropped and scaled snapshots survive the desktop");
        using var output = new MemoryStream();
        try { _ = new RdpFrameRecorder(output,false); throw new Exception(); }
        catch(InvalidOperationException) { McsTests.Check(output.Length==0,"Consent precedes recording"); }
        var writer = new RdpFrameRecorder(output,true,152);
        writer.Write(TimeSpan.Zero,small);
        writer.Write(TimeSpan.FromSeconds(1),full);
        try { writer.Write(TimeSpan.FromSeconds(2),small); throw new Exception(); }
        catch(InvalidOperationException) { McsTests.Check(output.Length==152,"Frame limit never writes a partial record"); }
        int count=0;
        await RdpFramePlayback.PlayAsync(output,(image,t)=>{count+=image.Image.Width; return ValueTask.CompletedTask;},TimeSpan.FromSeconds(1),2);
        McsTests.Check(count==4,"Playback starts at requested time and tolerates image resize");
        output.Position=0; output.GetBuffer()[24]^=1;
        try { RdpFramePlayback.Read(output); throw new Exception(); }
        catch(InvalidDataException) { McsTests.Check(true,"Corrupt recording fails before display"); }
        output.Position=0; output.SetLength(49);
        try { RdpFramePlayback.Read(output); throw new Exception(); }
        catch(EndOfStreamException) { McsTests.Check(true,"Truncated recording rejected"); }
    }
}
