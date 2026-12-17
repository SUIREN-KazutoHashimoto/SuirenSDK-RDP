using SuirenSDK.RDP;

internal static class Feature3130Tests
{
    internal static async Task Run()
    {
        var channel=new DeviceChannel(new(){EnableParallelPort=true},"SDK");
        var events=new Queue<RdpEvent>();
        List<byte[]> Send(byte[] d)=>channel.Process(d,events);
        Send(DeviceTests.Core(0x496e,0xc0001,123)); Send(DeviceTests.Caps); Send(DeviceTests.Core(0x4343,0xc0001,123));
        var list=Send(DeviceTests.Core(0x554c)).Single();
        McsTests.Check(list.AsSpan().IndexOf("LPT1"u8)>=0 && list.AsSpan().IndexOf("COM1"u8)<0 && BitConverter.ToUInt32(list,8)==2,"LPT announced without serial access");
        Send(DeviceTests.Core(0x6472,5,0)); events.Clear();
        Send(DeviceTests.Io(5,0,0,new byte[32]));
        Send(DeviceTests.Io(5,1,4,[1,..new byte[31],77]));
        var req=(RdpDeviceRequest)events.Dequeue();
        var dispatcher=new RdpDeviceDispatcher();
        McsTests.Check(channel.Owns(req) && req.Operation==RdpDeviceOperation.ParallelWrite && await dispatcher.InvokeAsync(req,default)==null,"Parallel writes require explicit handler");
        dispatcher.Register(req.Operation,(r,t)=>ValueTask.FromResult<ReadOnlyMemory<byte>?>(ReadOnlyMemory<byte>.Empty));
        McsTests.Check((await dispatcher.InvokeAsync(req,default)).HasValue && dispatcher.Remove(req.Operation),"Device handler dispatch and removal");
        channel.Reply(req,false,default);
        McsTests.Check(!channel.Owns(req),"Completed device request expires");
    }
}
