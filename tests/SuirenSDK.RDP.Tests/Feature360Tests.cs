using SuirenSDK.RDP;

internal static class Feature360Tests
{
    internal static void Run()
    {
        var aux=AvcTests.Nv12(16,16,128);
        aux[0]=160; aux[8]=200; aux[256]=160; aux[256+8+1]=200;
        var fake=new AvcTests.Fake(AvcTests.Nv12(16,16,70),aux);
        using var decoder=new AvcBitmap(16,16,(_,_)=>fake);
        var target=new byte[1024];
        var rect=new RdpRegion(0,0,4,2);
        var view=AvcTests.View(rect);
        var both=BitConverter.GetBytes(view.Length).Concat(view).Concat(view).ToArray();
        decoder.Apply(new(both),true,rect,target,_=>{},_=>{},true);
        McsTests.Check(target[4]==129 && target[6]==183 && target[64]==129 && target[74]==183 && target[0]==0,
            "AVC444v2 odd columns, interleaved UV and inverse filter");
        var channel=new GraphicsChannel(RdpGraphicsMode.Avc444V2,()=>true);
        var events=new Queue<RdpEvent>();
        List<byte[]> Receive(byte[] b)=>channel.Route(b,null,null,new(800,600,32),events,(_,_,_)=>{})!;
        var offer=Receive([0x10,1,.. "Microsoft::Windows::RDS::Graphics\0"u8])[1];
        McsTests.Check(offer[10]==4 && offer[^24..].SequenceEqual((byte[])[0,1,10,0,16,0,0,0,..new byte[16]]),"RDPEGFX 10.1 advertises reserved bytes");
        Receive([0x30,1,0xe0,4,0x13,0,0,0,32,0,0,0,..offer[^24..]]);
        McsTests.Check(events.Single() is RdpGraphicsPipelineReady { Mode: RdpGraphicsMode.Avc444V2 },"RDPEGFX 10.1 confirmed");
        channel.Clear();
    }
}
