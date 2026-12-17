using SuirenSDK.RDP;
using System.Buffers.Binary;
using System.Security.Authentication;
using static ChannelTests;

internal static class PipelineInteropTests
{
    private static byte[] NS(byte[] y, byte[] co, byte[] cg, byte[] alpha, byte loss=1, byte sub=0)
        => RdpWire.Build(w =>
    {
        foreach (var plane in new[] { y, co, cg, alpha }) w.Write(plane.Length);
        w.Write(loss); w.Write(sub); w.U16(0);
        w.Write(y); w.Write(co); w.Write(cg); w.Write(alpha);
    });

    private static byte[] Clear(int width, int height, byte[] data) => RdpWire.Build(w =>
    {
        w.U16(0); w.Write(0); w.Write(0); w.Write(data.Length+13);
        w.U16(0); w.U16(0); w.U16(width); w.U16(height);
        w.Write(data.Length); w.Write((byte)1); w.Write(data);
    });

    private static byte[] Msg(params byte[] data) => McsTests.Frame(RdpWire.Build(w =>
    {
        w.Write(new byte[]{0x68,0,1,3,0xf1,0x70}); w.PerLength(data.Length); w.Write(data);
    }));

    private static byte[] Command(int type, byte[] data) => RdpWire.Build(w =>
    {
        w.U16(type); w.U16(0); w.Write(8+data.Length); w.Write(data);
    });

    private static byte[] Solid(byte value, int count) =>
        [value,value,(byte)(count-6),value,value,value,value];

    private static void Colors()
    {
        var plane = NS([255,1],[32,255],[0,255],[4,5],2);
        var colors = new List<uint>();
        NsBitmap.Decode(new(plane),2,1,colors.Add);
        McsTests.Check(colors.SequenceEqual(new uint[]{0x04ffffbf,0x05010005}),
            "NSCodec raw alpha, signed chroma recovery and saturation");
        colors.Clear();
        byte[] run = [50,50,255,0,1,0,0,51,52,53,54];
        byte[] zero = [0,0,255,0,1,0,0,0,0,0,0];
        NsBitmap.Decode(new(NS(run,zero,zero,[])),26,10,colors.Add);
        McsTests.Check(colors.Count==260 && colors[255]==0xff323232 && colors[^1]==0xff363636,
            "NSCodec extended run protects four trailing literals");

        var y = Enumerable.Range(0,80).Select(n=>(byte)(n+30)).ToArray();
        var co = new byte[24]; co[20]=9;
        var padded = NS(y,co,Solid(0,24),[],1,1);
        var pixels = new ClearBitmap().Decode(new(Clear(9,5,padded)),9,5);
        McsTests.Check(pixels.Length==180 && pixels[0]==30 && pixels[36]==46 &&
            pixels.AsSpan()[^4..].SequenceEqual(new byte[]{93,102,111,255}),
            "ClearCodec NSCodec odd dimensions discard row padding and sample chroma in 2x2 blocks");

        foreach (byte[] broken in new byte[][]
        {
            NS([],zero,zero,[]), NS([2,2,255,255,255,255,255,0,0,0,0],zero,zero,[]),
            NS(run,zero,zero,[],0), NS(run,zero,zero,[],1,2), NS(run,zero,zero,[])[..^1],
            NS([2,2,5,0,0,0,0],zero,zero,[])
        })
        {
            try { NsBitmap.Decode(new(broken),26,10,_=>{}); throw new Exception("Invalid NSCodec stream accepted."); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true,"NSCodec enforces plane sizes, control fields and exact run bounds");
    }

    internal static async Task RunAsync()
    {
        Colors();
        byte[] ns = NS(Solid(95,64),Solid(3,64),Solid(1,64),[]);
        byte[] clear = Clear(8,8,ns);
        byte[] wire = RdpWire.Build(w =>
        {
            w.U16(1); w.U16(8); w.Write((byte)0x20); w.U16(0); w.U16(0); w.U16(8); w.U16(8);
            w.Write(clear.Length); w.Write(clear);
        });
        byte[] gfx = [0x30,1,0xe0,4,
            ..Command(9,[1,0,8,0,8,0,0x20]),..Command(15,[1,0,..new byte[10]]),
            ..Command(11,new byte[8]),..Command(1,wire),..Command(12,new byte[4])];
        byte[] init = [..Indication(1008,[0x50,0,1,0]),
            ..Indication(1008,[0x10,1,.."Microsoft::Windows::RDS::Graphics\0"u8]),
            ..Indication(1008,[0x30,1,0xe0,4,..Command(0x13,[4,0,8,0,4,0,0,0,2,0,0,0])])];
        foreach (bool udp in new[] {false,true})
        {
            var stream = new ScriptedStream([..init,
                ..(udp ? Msg(0,16,0,0,6,0,0x7f,0x42,1,0) : Array.Empty<byte>()),
                ..(udp ? Msg(0,16,0,0,6,0,1,0,20,0) : Array.Empty<byte>()),
                0,5,3,0,0,
                ..(udp ? Msg(0,16,0,0,6,0,2,0,41,4) : Array.Empty<byte>()),
                ..(udp ? Msg(0,64,0,0,0,5,1,3) : Array.Empty<byte>()),
                ..Indication(1008,gfx)]);
            int attempts=0;
            using var tunnel = new ReliableTunnel(_ => { attempts++; throw new AuthenticationException(); });
            if (udp) _ = await tunnel.InitiateAsync((byte[])[2,0,0,0,7,0,0,0,1,0,0,0,..new byte[16]],true,true,default);
            var mcs = new McsConnection(stream,1010,1007)
            {
                Channels=new Dictionary<string,int>{{"drdynvc",1008}}, MessageChannel=udp ? 1009 : 0,
                Tunnel=udp ? tunnel : null
            };
            var opts = new RdpClientOptions {GraphicsMode=RdpGraphicsMode.Progressive,BitsPerPixel=32,EnableReliableUdp=udp};
            await using var session = new RdpSession(new(mcs,1,1002,new(1920,1080,32)),new(mcs),options:opts);
            if(await session.ReadEventAsync() is not RdpGraphicsPipelineReady) throw new Exception();
            var frame = (RdpBitmap)await session.ReadEventAsync();
            McsTests.Check(frame is {Width:8,Height:8} && frame.Bgra32.Span[..4].SequenceEqual(new byte[]{91,96,97,255}) &&
                session.IsActive && attempts==(udp?1:0), $"Progressive pipeline delivers ClearCodec NS pixels, UDP requested={udp}");
            if (udp)
            {
                var bw=stream.Sent[^2];
                McsTests.Check(stream.Sent.Count==6 &&
                    stream.Sent[^3].AsSpan().EndsWith(Convert.FromHexString("0020000006017F420000")) &&
                    bw.AsSpan()[^18..^8].SequenceEqual(Convert.FromHexString("002000000E0102000B00")) &&
                    BinaryPrimitives.ReadUInt32LittleEndian(bw.AsSpan()[^4..])==3,
                    "After UDP refusal the main MCS channel replies to RTT and counts the intervening fast-path update");
            }
        }
        foreach (string invalid in new[]{"00100000060101000100","00100000060001002904","0010000006000100010000","0040000001FFFFFF"})
        {
            try { new NetworkMeasurement().Process(Convert.FromHexString(invalid)); throw new Exception("Invalid message accepted."); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true,"MCS measurement framing, start/stop order and heartbeat checks");
    }
}
