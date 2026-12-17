using SuirenSDK.RDP;

internal static class Feature350Tests
{
    internal static void Run()
    {
        using var gpu=RdpGpuSurface.Create(true);
        using var pixels=new RdpDesktopBuffer(new(200,200,16));
        pixels.Apply(new RdpBitmap(1,1,1,1,new byte[]{1,2,3,255}));
        try { gpu.TryPresent(pixels,new(-1,0,1,1),(_,_)=>{}); throw new Exception(); }
        catch(ArgumentException){McsTests.Check(true,"Invalid GPU update rejected before upload");}
        int calls=0;
        bool Present() => gpu.TryPresent(pixels,new(1,1,1,1),(device,texture)=>
        {
            if (device==0 || texture==0) throw new Exception();
            try { gpu.Dispose(); throw new Exception(); } catch(InvalidOperationException) {}
            calls++;
        });
        if (OperatingSystem.IsWindows())
            McsTests.Check(gpu.Backend==RdpGpuBackend.Warp && Present() && Present() && calls==2,"WARP full and incremental D3D11 upload");
        else McsTests.Check(!Present() && calls==0 && pixels.HasImage,"Unavailable GPU keeps CPU surface");
        gpu.Dispose();
        try { Present(); throw new Exception(); } catch(ObjectDisposedException){McsTests.Check(true,"GPU lifetime bound to owner");}
    }
}
