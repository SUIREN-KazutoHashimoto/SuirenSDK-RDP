using SuirenSDK.RDP;

internal static class Feature400beta1Tests
{
    internal static void Run()
    {
        var assembly = typeof(RdpClientOptions).Assembly;
        assembly.ManifestModule.GetPEKind(out var flags,out _);
        McsTests.Check((flags & System.Reflection.PortableExecutableKinds.Required32Bit)==0 &&
            (flags & System.Reflection.PortableExecutableKinds.ILOnly)!=0,"Common SDK IL does not require x86");
        McsTests.Check(typeof(RdpSession).Assembly==typeof(RdpFramePlayback).Assembly &&
            typeof(RdpDiagnostics).Assembly==typeof(RdpGraphicsMode).Assembly, "SDK integration shares type identity");
    }
}
