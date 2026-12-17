using System.Buffers.Binary;
using System.Text;
using SuirenSDK.RDP;


internal static class DeviceTests
{
    private static void Reject<T>(Action action, string text) where T : Exception
    {
        try { action(); }
        catch (T) { McsTests.Check(true, text); return; }
        throw new Exception("Missing rejection.");
    }

    internal static byte[] Core(int command, params uint[] values) => RdpWire.Build(w =>
    {
        w.U16(0x4472); w.U16(command); foreach (uint value in values) w.Write(value);
    });
    internal static byte[] Caps => [.. Core(0x5350,5),.. Convert.FromHexString("01002C0002000000"),
        .. new byte[20], 6,0,0,0, .. new byte[12],
        .. Convert.FromHexString("0200080001000000030008000100000004000800020000000500080001000000")];
    internal static byte[] Io(uint device, uint file, uint major, byte[] data, uint minor = 0, uint completion = 13) =>
        [.. Core(0x4952,device,file,completion,major,minor), .. data];
    private static uint Field(byte[] data, int pos = 12) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
    internal static byte[] Create(string name, uint access = 0x120089) => RdpWire.Build(w =>
    {
        w.Write(access); w.Write(new byte[16]); w.Write(1); w.Write(0);
        byte[] path = Encoding.Unicode.GetBytes(name + "\0"); w.Write(path.Length); w.Write(path);
    });

    internal static async Task RunAsync()
    {
        byte[] data = "abcde"u8.ToArray();
        var options = new RdpDeviceOptions
        {
            Drive = new RdpReadOnlyDrive(new Dictionary<string,byte[]> { ["file.txt"] = data }),
            EnableSmartCardRequests = true, EnableSerialPort = true, ReceivePrintJobs = true,
            EnableWebAuthnRequests = true, EnableVirtualCamera = true
        };
        data[2] = 0;
        McsTests.Check(new RdpClientOptions().Devices is null &&
            new RdpClientOptions { Devices = options }.ChannelNames.SequenceEqual(["drdynvc","rdpdr"]),
            "Device channels require explicit configuration");
        Reject<ArgumentException>(() => new RdpClientOptions { Devices = options, OnSelfSignedCertificate = (_,_)=> default }.Validate(),
            "Device sharing enforces strict TLS");
        Reject<ArgumentException>(() => new RdpReadOnlyDrive(new Dictionary<string,byte[]> { ["..\\outside"] = [] }),
            "Drive refuses local paths");
        Reject<ArgumentException>(() => new RdpReadOnlyDrive(new Dictionary<string,byte[]> { ["A"] = [], ["a"] = [] }),
            "Drive rejects ambiguous duplicate names");
        var channel = new DeviceChannel(options,"SDK-TEST");
        var events = new Queue<RdpEvent>();
        List<byte[]> Send(byte[] bytes) => channel.Process(bytes, events);
        byte[] Single(byte[] bytes) => Send(bytes).Single();
        var announce = Send(Core(0x496e,0xc0001,123));
        McsTests.Check(announce.Count == 2 && announce[0].SequenceEqual(Core(0x4343,0xc0001,123)) &&
            announce[1].AsSpan(16).SequenceEqual(Encoding.Unicode.GetBytes("SDK-TEST\0")), "RDPDR echoes client ID and selected name");
        McsTests.Check(Single(Caps).Length == 84 && Send(Core(0x4343,0xc0001,123)).Count == 0, "RDPDR waits for server logon before sharing");
        var list = Single(Core(0x554c));
        McsTests.Check(Field(list,4) == 4 && list.AsSpan().IndexOf("SCARD\0"u8) >= 0 && list.AsSpan().IndexOf("SHARE\0"u8) >= 0 &&
            list.AsSpan().IndexOf("PRN1\0"u8) >= 0 && list.AsSpan().IndexOf("COM1\0"u8) >= 0, "RDPDR announces only selected devices");
        Reject<InvalidDataException>(() => Send(Io(1,0,0,Create("file.txt"))),"Drive cannot open before announcement confirmation");
        for (uint i = 1; i <= 4; i++) Send(Core(0x6472,i,0));
        McsTests.Check(events.Count == 4 && events.All(e => e is RdpDeviceStatus { Status:0 }), "Device acknowledgement surfaced");
        events.Clear();
        McsTests.Check(Field(Single(Io(1,0,0,Create("..\\file.txt")))) == DeviceChannel.Denied &&
            Field(Single(Io(1,0,0,Create("file.txt",0x40000000)))) == DeviceChannel.Denied, "Drive denies traversal and write access");
        uint handle = Field(Single(Io(1,0,0,Create("\\File.TXT"))),16);
        var read = Single(Io(1,handle,3,[10,0,0,0,2,..new byte[27]]));
        McsTests.Check(read.Length == 23 && read.AsSpan(20).SequenceEqual("cde"u8) && Field(read,8) == 13,
            "Drive reads a snapshot by offset and clamps at EOF");
        McsTests.Check(Field(Single(Io(1,handle,5,[5,..new byte[31]])),16) == 22 &&
            Field(Single(Io(1,handle,10,[3,..new byte[31]])),16) == 24, "Drive standard information and volume dimensions");
        McsTests.Check(Field(Single(Io(1,handle,4,[]))) == DeviceChannel.Denied, "Drive refuses writes on read handles");
        Single(Io(1,handle,2,new byte[32]));
        McsTests.Check(Field(Single(Io(1,handle,3,[]))) == DeviceChannel.InvalidHandle, "Drive closed handles expire");
        uint root = Field(Single(Io(1,0,0,Create("\\"))),16);
        byte[] pattern = Encoding.Unicode.GetBytes("\\*.txt\0");
        var directory = Single(Io(1,root,12,[3,0,0,0,1,(byte)pattern.Length,..new byte[26],..pattern],1));
        McsTests.Check(directory.AsSpan(113).SequenceEqual(Encoding.Unicode.GetBytes("file.txt")) &&
            Field(Single(Io(1,root,12,[3,..new byte[31]],1))) == 0x80000006, "Drive directory wildcard and exhaustion");
        Single(Io(2,0,0,new byte[32]));
        Single(Io(2,1,4,[3,..new byte[31],65,66,67]));
        McsTests.Check(events.Count == 0, "Print bytes are withheld until close");
        Single(Io(2,1,2,new byte[32]));
        McsTests.Check(events.Dequeue() is RdpPrintJob job && job.Data.Span.SequenceEqual("ABC"u8) && !job.ToString().Contains("ABC"),
            "Print capture requires no OS printer and does not log content");
        Single(Io(3,0,0,new byte[32]));
        Send(Io(3,1,3,[3,..new byte[31]]));
        var port = (RdpDeviceRequest)events.Dequeue();
        Reject<ArgumentException>(() => channel.Reply(port with {},true,default), "Serial request copy cannot be used");
        McsTests.Check(port.MaximumResponseBytes == 3 && channel.Reply(port,true,new byte[] {9,8,7}).AsSpan(20).SequenceEqual(new byte[]{9,8,7}),
            "Serial reads use explicit session replies");
        Reject<ArgumentException>(() => channel.Reply(port,true,default), "Serial request cannot be answered twice");
        Send(Io(4,0,14,[32,0,0,0,1,0,0,0,20,0,9,0,..new byte[20],0]));
        var card = (RdpDeviceRequest)events.Dequeue();
        McsTests.Check(card.Operation == RdpDeviceOperation.SmartCardControl && Field(channel.Reply(card,false,default)) == DeviceChannel.Denied,
            "Smart card control is refused without approval");
        await StaticChannels(options);
        Camera(options);
        await Integrated(options);
    }

    private static async Task StaticChannels(RdpDeviceOptions options)
    {
        // MS-RDPEFS 4.8. Deliver the capabilities in two static-channel fragments.
        byte[] caps = Convert.FromHexString(
            "724450530500000001002C0002000000020000000000000001000C00FFFF0000" +
            "0000000007000000000000000000000002000000020008000100000003000800" +
            "0100000004000800020000000500080001000000");
        var stream = new ScriptedStream([
            ..ChannelTests.Indication(1008,Core(0x496e,0xc0001,1)),
            ..ChannelTests.Indication(1008,Core(0x4343,0xc0001,1)),
            ..ChannelTests.Indication(1008,caps[..22],1,caps.Length),
            ..ChannelTests.Indication(1008,caps[22..],2,caps.Length),
            ..ChannelTests.Indication(1008,Core(0x554c)),
            ..ChannelTests.Indication(1008,Core(0x6472,1,0)),
            ..ChannelTests.Indication(1008,Io(1,0,0,Create("file.txt"))),
            ..ChannelTests.Indication(1008,Io(1,1,3,[5,..new byte[31]])),
            ..ChannelTests.Indication(1008,Core(0x6472,2,0xc0000022))]);
        var mcs = new McsConnection(stream,1010,1007){ Channels = new Dictionary<string,int> { ["rdpdr"] = 1008 } };
        await using var session = new RdpSession(new(mcs,1,1002,new(800,600,16)),new(mcs),
            options:new() { Devices = options, ClientName = "SDK-TEST" });
        McsTests.Check(await session.ReadEventAsync() is RdpDeviceStatus { Status:0, Device:"SHARE" } &&
            await session.ReadEventAsync() is RdpDeviceStatus { Status:0xc0000022, Device:"PRN1" } &&
            stream.Sent.Count == 6 && stream.Sent.Last().AsSpan().EndsWith("abcde"u8),
            "RDPDR MS-RDPEFS 4.8 fragmented over MCS through public session API");
    }

    private static void Camera(RdpDeviceOptions options)
    {
        var dvc = new DeviceDynamic(options);
        var events = new Queue<RdpEvent>();
        List<byte[]> Send(byte[] frame) => dvc.Route(frame, events)!;
        var opened = Send([16,1,.."RDCamera_Device_Enumerator\0"u8]);
        McsTests.Check(opened.Count == 2 && opened[1].AsSpan(2).SequenceEqual(new byte[]{2,3}),"Camera v2 negotiation");
        Reject<InvalidDataException>(() => dvc.CheckCreate([16,1,1]), "Device DVC IDs cannot be reassigned");
        McsTests.Check(Send([48,1,2,4])[0].AsSpan().EndsWith("RDCamera_Device_0\0"u8), "Camera has an application-only channel name");
        Send([16,2,.."RDCamera_Device_0\0"u8]);
        McsTests.Check(Send([48,2,2,17,0])[0][3] == 19 && events.Count == 0,"Camera requests before start rejected");
        Send([48,2,2,7]);
        var format = Send([48,2,2,11,0])[0][4..];
        McsTests.Check(Convert.ToHexString(format) == "0180020000E00100001E00000001000000010000000100000001",
            "Camera 640 by 480 format matches MS-RDPECAM sample");
        Send([48,2,2,15,0,..format]); Send([48,2,2,17,0]);
        var sample = (RdpDeviceRequest)events.Dequeue();
        var frames = dvc.Reply(sample,true,new byte[1600]);
        McsTests.Check(frames.Length == 2 && frames[0][0] == 0x28 && Field(frames[0],2) == 1603 && frames[1].Length == 105,
            "Camera packetization includes sample header and total DVC length");
        Send([48,2,2,17,0]); Send([48,2,2,16]);
        Reject<ArgumentException>(()=>dvc.Reply((RdpDeviceRequest)events.Dequeue(),false,default), "Camera stop expires pending request");
    }

    private static async Task Integrated(RdpDeviceOptions options)
    {
        var stream = new ScriptedStream([
            ..ChannelTests.Indication(1008,[0x50,0,1,0]),
            ..ChannelTests.Indication(1008,[16,7,.."WebAuthN_Channel\0"u8]),
            ..ChannelTests.Indication(1008,[32,7,3,0xa1,1]),
            ..ChannelTests.Indication(1008,[48,7,1])]);
        var mcs = new McsConnection(stream,1010,1007){ Channels = new Dictionary<string,int> { ["drdynvc"] = 1008 } };
        await using var session = new RdpSession(new(mcs,1,1002,new(800,600,16)),new(mcs),
            options:new() { Devices = options });
        var request = (RdpDeviceRequest)await session.ReadEventAsync();
        McsTests.Check(stream.Sent.Count == 2 && request.Operation == RdpDeviceOperation.WebAuthn &&
            request.Data.Span.SequenceEqual(new byte[] {0xa1,1,1}),"WebAuthn request reassembled without automatic consent");
        try { await session.RespondToDeviceAsync(request,true,new byte[65537]); throw new Exception(); }
        catch (ArgumentException) { McsTests.Check(true, "WebAuthn oversized reply rejected before send"); }
        await session.RespondToDeviceAsync(request);
        McsTests.Check(stream.Sent.Count == 3 && stream.Sent.Last().AsSpan().EndsWith(new byte[] {48,7,5,0,7,128}),
            "WebAuthn default reply is access denied");
        try { await session.RespondToDeviceAsync(request); throw new Exception(); }
        catch (ArgumentException) { McsTests.Check(!session.IsClosed, "WebAuthn duplicate reply rejected locally"); }
    }
}
