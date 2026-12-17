using SuirenSDK.RDP;

internal static class Feature370Tests
{
    internal static void Run()
    {
        var a=new RdpLocalMonitor("a",new(-200,0,200,200,false,125,140,90));
        var b=new RdpLocalMonitor("b",new(0,0,200,200,true));
        var layout=RdpDisplays.Select(a,b);
        McsTests.Check(layout[0] is {Primary:true,Left:0,Orientation:90,DesktopScalePercent:125} && layout[1].Left==200,"Selected monitors rebase and retain orientation and DPI");
        try { RdpDisplays.Select(a,a); throw new Exception(); } catch(ArgumentException){McsTests.Check(true,"Duplicate monitor rejected");}
        using var desktop=new RdpDesktopBuffer(new(400,200,16));
        desktop.Apply(new RdpBitmap(200,0,1,1,new byte[]{11,22,33,255}));
        var pixels=new byte[200*200*4];
        RdpDisplays.CopyMonitor(desktop,[new(-200,0,200,200,false),new(0,0,200,200,true)],1,pixels,800);
        McsTests.Check(pixels[0]==11,"Copy one monitor across negative origins");
        McsTests.Check(new RdpViewport(new(1024,768,16),1920,1080,false).TryMapPointer(1919,1079,out int x,out int y)&&x==1023&&y==767,"Stretched mapping preserves last pixel");
        if(OperatingSystem.IsWindows()) McsTests.Check(RdpDisplays.Enumerate().All(m=>m.Layout.Width>0),"Windows enumerates monitor geometry");
        else { try { RdpDisplays.Enumerate(); throw new Exception(); } catch(PlatformNotSupportedException){} }
        var rejection=new CertificateValidation("private",3389,(_,_)=>throw new Exception("sensitive"),default);
        var acceptedChoice=rejection.Confirm(new("host",3389,"issuer",default,new string('0',64)));
        var diagnostic=new RdpTlsException(System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors,
            System.Security.Cryptography.X509Certificates.X509ChainStatusFlags.UntrustedRoot,false,rejection.PromptStatus);
        McsTests.Check(!acceptedChoice && diagnostic.Message.Contains("CertificatePrompt=HandlerFailed") &&
            !diagnostic.Message.Contains("sensitive"),"Failed UI is distinguished from strict TLS without user data");
    }
}
