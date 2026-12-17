using SuirenSDK.RDP;

internal static class Feature390Tests
{
    internal static void Run()
    {
        var touch=new TouchInput();
        var queue=new Queue<RdpEvent>();
        byte[][] Receive(byte[] data)=>touch.Route(data,queue,null,null,null)!;
        Receive([0x10,5,.. "Microsoft::Windows::RDS::Input\0"u8]);
        var answer=Receive([0x30,5,1,0,10,0,0,0,0,0,2,0]);
        McsTests.Check(queue.Dequeue() is RdpTouchReady{SupportsPen:true} && answer[0].SequenceEqual(Convert.FromHexString("300502001000000002000000000002000A00")),"RDPEI ready and timestamp mode");
        var info=new RdpSessionInfo(800,600,16);
        var a=new RdpContact(0,30,50,RdpContactPhase.Down);
        var b=new RdpContact(1,799,599,RdpContactPhase.Down,1024);
        var packet=touch.Frame([a,b],false,info);
        McsTests.Check(packet.AsSpan(8,4).SequenceEqual(new byte[]{0,1,2,0}) && packet.AsSpan().EndsWith(new byte[]{1,4,0x43,31,0x42,87,25,0x44,0}),"Two contacts and variable signed coordinates");
        try {touch.Frame([a with {Phase=RdpContactPhase.Up}],false,info);throw new Exception();}catch(ArgumentException){}
        touch.Frame([a with {Phase=RdpContactPhase.Up},b with {Phase=RdpContactPhase.Cancel}],false,info);
        McsTests.Check(touch.Frame([a with {Pressure=512}],true,info).AsSpan().EndsWith(new byte[]{0,2,30,0x40,50,25,0x42,0}),"Pen pressure encoded independently");
        var pen=a with {Phase=RdpContactPhase.Update,Buttons=RdpPenButtons.Eraser|RdpPenButtons.Inverted,
            Rotation=359,TiltX=-90,TiltY=63,Pressure=64};
        try {touch.Frame([pen with {TiltY=91}],true,info);throw new Exception();}catch(ArgumentOutOfRangeException){}
        McsTests.Check(touch.Frame([pen],true,info).AsSpan().EndsWith(new byte[]{0,31,30,0x40,50,26,6,0x40,64,0x81,103,0xc0,90,63}),
            "Pen rotation, negative tilt, inversion and eraser share an atomic update");
        try {touch.Frame([a with {TiltX=1}],false,info); throw new Exception();}
        catch(ArgumentOutOfRangeException){McsTests.Check(true,"Pen-only attributes rejected for touch");}
        Receive([0x30,5,4,0,6,0,0,0]);
        try { touch.Frame([a],false,info); throw new Exception(); } catch(InvalidOperationException) {}
        Receive([0x30,5,5,0,6,0,0,0]);
        McsTests.Check(touch.Frame([a],false,info).Length>10,"Resume releases old contacts");
        var ime=new RdpImeComposition(); ime.Begin(); ime.Cancel();
        McsTests.Check(!ime.IsComposing,"Cancelled local IME holds no composition");
    }
}
