using SuirenSDK.RDP;

internal static class Feature3120Tests
{
    internal static async Task Run()
    {
        using var input=new MemoryStream(new byte[]{1,2,3});
        var drive=await RdpReadOnlyDrive.FromStreamsAsync(new Dictionary<string,Stream>{{"demo.txt",input}});
        var mutable=new DriveHandles(drive,true);
        var q=new Queue<RdpEvent>();
        byte[] Call(uint f,uint major,byte[] raw)=>mutable.Process(new(raw),f,42,major,0,q);
        var open=Call(0,0,DeviceTests.Create("demo.txt",0x40000000));
        var id=BitConverter.ToUInt32(open,16);
        McsTests.Check(id!=0 && input.CanRead,"Selected stream mirrored with independent ownership");
        var tooLong=Call(id,4,[2,0,0,0,2,..new byte[27],1,2]);
        McsTests.Check(BitConverter.ToUInt32(tooLong,12)!=0,"Snapshot writes cannot grow the file");
        Call(id,4,[1,0,0,0,1,..new byte[27],9]);
        Call(id,2,new byte[32]);
        McsTests.Check(q.Dequeue() is RdpDriveEdit change && change.Content.Span[1]==9 && drive.Files["demo.txt"][1]==2 && input.ToArray()[1]==2,"Writable snapshot cannot mutate local or shared bytes");
        try {new RdpClientOptions{Devices=new(){MaximumPrintJobBytes=0}}.Validate();throw new Exception();}catch(ArgumentException){McsTests.Check(true,"Printer size limit validated");}
    }
}
