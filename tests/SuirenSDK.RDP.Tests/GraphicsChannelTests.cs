using SuirenSDK.RDP;
using static ChannelTests;

internal static class GraphicsChannelTests
{
    private static byte[] Cmd(int type, string body)
    {
        var bytes = Convert.FromHexString(body);
        return RdpWire.Build(w => { w.U16(type); w.U16(0); w.Write(8 + bytes.Length); w.Write(bytes); });
    }

    private static byte[] Compressed(string value)
    {
        var data = new byte[(value.Length + 7) / 8 + 3];
        data[0] = 0xe0; data[1] = 0x24;
        for (int i = 0; i < value.Length; i++)
            if (value[i] == '1') data[2 + i / 8] |= (byte)(128 >> (i % 8));
        data[^1] = (byte)((8 - value.Length % 8) % 8);
        return data;
    }

    private static void Compression()
    {
        var d = new GraphicsCompression();
        // MS-RDPEGFX 3.1.9.1.2.5
        McsTests.Check(d.Decode(new(Convert.FromHexString("E024CE9B19621800"))).Span
            .SequenceEqual(Convert.FromHexString("0102FF6565656565")) &&
            d.Decode(new(Convert.FromHexString("E024209088711FB201"))).Span
            .SequenceEqual(System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("ABC", 20)))),
            "ZGFX compressed examples with and without final padding");
        var repeat = d.Decode(new(Compressed("0010010011000100001110001")));
        McsTests.Check(repeat.Span.SequenceEqual("IIIIIIIIII"u8), "ZGFX decodes an overlapping distance-one match");
        var literal = d.Decode(new(Compressed("1100011001110100110110")));
        McsTests.Check(literal.Span.SequenceEqual(new byte[] { 0,1,2,255 }), "ZGFX short Huffman literals");
        var continuation = d.Decode(new(Compressed("10001001000")));
        McsTests.Check(continuation.Span.SequenceEqual(new byte[] {0,1,2}), "ZGFX history survives segment boundaries");
        var multi = d.Decode(new(Convert.FromHexString("E10200040000000300000004414203000000044344")));
        McsTests.Check(multi.Span.SequenceEqual("ABCD"u8), "ZGFX multipart literal size and segment reassembly");
        var run = d.Decode(new(Compressed("1000100000" + "000000000000010" + "0000000" + "0100000101000010")));
        McsTests.Check(run.Span.SequenceEqual("AB"u8), "ZGFX aligns raw runs to the next byte");
        d.Clear();
        foreach (byte[] invalid in new byte[][] { [0xe0, 0x24, 0, 8], Compressed("10001000010"),
            Convert.FromHexString("E101000500000003000000044142") })
        {
            try { d.Decode(new(invalid)); throw new Exception("Invalid graphics data accepted."); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true, "ZGFX rejects missing history, invalid bit trailers and length mismatches");
    }

    private static void Codecs()
    {
        var clear = new ClearBitmap();
        byte[] pixels = clear.Decode(new(Convert.FromHexString("0100000004000000000000000000000011223304")), 2, 2);
        McsTests.Check(pixels.AsSpan(0,4).SequenceEqual(Convert.FromHexString("112233FF")) &&
            clear.Decode(new(new byte[] {3,1,0,0}),2,2).SequenceEqual(pixels), "ClearCodec residual and glyph reuse");
        byte[] bars = clear.Decode(new(Convert.FromHexString("0002000000001200000000000000000001000000000000000000011122330080")),2,1);
        McsTests.Check(bars.SequenceEqual(Convert.FromHexString("112233FF112233FF")), "ClearCodec V-Bar insertion and cache hit");
        byte[] palette = clear.Decode(new(Convert.FromHexString("000300000000000000001600000000000000030001000900000002020102030405060301")),3,1);
        McsTests.Check(palette.SequenceEqual(Convert.FromHexString("010203FF010203FF040506FF")), "ClearCodec RLEX run and suite");
        var tile = new byte[64 * 64 * 4];
        foreach (int mode in new[] { 1, 4 })
        {
            var set = Convert.FromHexString("C7CC370000000100C2CA00005150014001001C0000006666666666C3CA1C00000000000000000000030003000300000000000000000000");
            set[13] = mode == 4 ? (byte)0x50 : (byte)0x44;
            byte[] stream = [.. Convert.FromHexString("C4CC0E0000000100000000000100C6CC0F0000000100010000C1CA0100"),
                .. set, .. Convert.FromHexString("C5CC080000000100")];
            new RemoteFx().Decode(new(stream), tile, 64, new(0,0,64,64));
            McsTests.Check(tile.Chunk(4).All(pixel => pixel.SequenceEqual(new byte[] {128,128,128,255})),
                "RemoteFX neutral 64x64 tile with RLGR" + (mode == 1 ? "1" : "3"));
        }
    }

    private static byte[] Block(int kind, byte[] bytes) => RdpWire.Build(w =>
    {
        w.U16(kind); w.Write(bytes.Length + 6); w.Write(bytes);
    });

    private static byte[] ProgressiveWire(int kind, bool reduced = false, bool delta = false)
    {
        byte[] zeroTile = [0,0,0];
        int length = reduced ? 11 : 8;
        var part = Block(kind, RdpWire.Build(w =>
        {
            w.Write(new byte[7]); // quantizer indexes and tile origin
            if (kind != 0xccc7)
            {
                w.Write((byte)(delta ? 1 : 0));
                if (kind == 0xccc6) w.Write((byte)0);
                w.U16(3); w.U16(3); w.U16(3); w.U16(0);
                for (int i = 0; i < 3; i++) w.Write(zeroTile);
            }
            else
            {
                w.Write((byte)255);
                w.U16(0); w.U16(length); w.Write(new byte[8]);
                w.Write(Enumerable.Repeat((byte)255, length).ToArray());
            }
        }));
        var region = Block(0xccc4, RdpWire.Build(w =>
        {
            w.Write((byte)64); w.U16(1); w.Write((byte)1); w.Write((byte)1);
            w.Write((byte)(reduced ? 1 : 0)); w.U16(1); w.Write(part.Length);
            w.U16(2); w.U16(1); w.U16(60); w.U16(61);
            w.Write(Convert.FromHexString("6666666666"));
            w.Write((byte)50); w.Write((byte)1); w.Write(new byte[14]);
            w.Write(part);
        }));
        return [.. Block(0xccc1, [0,0,0,0,1,0]), .. region, .. Block(0xccc2, [])];
    }

    private static void Progressive()
    {
        foreach (bool reduced in new[] { false, true })
        {
            var input = new RemoteFx();
            var pixels = new byte[64 * 64 * 4];
            RdpRegion dirty = default;
            void Decode(int kind, bool delta = false) =>
                input.Progressive(new(ProgressiveWire(kind, reduced, delta)), 7, 9, pixels, 64, 64, r => dirty = r, _ => { });
            Decode(0xccc6);
            McsTests.Check(dirty == new RdpRegion(2,1,60,61) && pixels[0] == 0 && pixels[264] == 128,
                $"Progressive first pass clips tile to region (reduced={reduced})");
            Decode(0xccc7);
            McsTests.Check(pixels[264] == 129 && pixels[265] == 129 && pixels[266] == 129 && pixels[^4] == 0,
                $"Progressive raw LL3 upgrade refines existing tile (reduced={reduced})");
            Decode(0xccc5, true);
            McsTests.Check(pixels[264] == 129, "Progressive zero difference retains reference pixels");
            input.Forget(7,9);
            try { Decode(0xccc7); throw new Exception("Stale progressive context."); }
            catch (InvalidDataException) { McsTests.Check(true, "Deleted progressive context cannot be upgraded"); }
        }
    }

    private static byte[] Update(uint context, byte[] bytes, int surface = 1)
    {
        var body = RdpWire.Build(w =>
        {
            w.U16(surface); w.U16(9); w.Write(context); w.Write((byte)32);
            w.Write(bytes.Length); w.Write(bytes);
        });
        return Cmd(2, Convert.ToHexString(body));
    }

    private static async Task ProgressiveInteropAsync()
    {
        byte[] open = [
            .. Indication(1008,[0x50,0,1,0]),
            .. Indication(1008,[0x10,1,.."Microsoft::Windows::RDS::Graphics\0"u8]),
            .. Indication(1008,[0x30,1,0xe0,4,..Cmd(0x13,"040008000400000002000000"),
                ..Cmd(9,"01008007380420"),..Cmd(15,"010000000000000000000000")])];
        static byte[] Frame(params byte[] commands) =>
            Indication(1008,[0x30,1,0xe0,4,..Cmd(11,"0000000001000000"),..commands,..Cmd(12,"01000000")]);
        RdpSession Session(byte[] input)
        {
            var mcs = new McsConnection(new ScriptedStream([..open,..input]),1010,1007)
            {
                Channels=new Dictionary<string,int>{{"drdynvc",1008}}
            };
            var options = new RdpClientOptions { BitsPerPixel=32, GraphicsMode=RdpGraphicsMode.Progressive };
            return new RdpSession(new(mcs,1,1002,new(1920,1080,32)),new(mcs),options:options);
        }

        var first = ProgressiveWire(0xccc6,true);
        var upgrade = ProgressiveWire(0xccc7,true);
        var difference = ProgressiveWire(0xccc5,true,true);
        var delete = Cmd(3,"010009000000");
        var start = Frame(Update(9,first));
        var refine = Frame(Update(9,upgrade));
        // Deleting codec 9 invalidates upgrades, not the reference for sub-band differencing.
        await using (var session = Session([..start,..refine,..Frame([..delete,..Update(10,difference)])]))
        {
            _ = await session.ReadEventAsync();
            foreach (byte luma in new byte[] {128,129,129})
            {
                var image = (RdpBitmap)await session.ReadEventAsync();
                McsTests.Check(image is {Width:60,Height:61} && image.Bgra32.Span[0] == luma && session.IsActive,
                    $"Progressive 1080p retains reference across codec lifetime, luma {luma}");
            }
        }

        // MS-RDPEGFX 2.2.4.2.1.2–5. Late context, overstated region count,
        // a shared tile in another region, and a duplicate FRAME_END.
        var begin = Block(0xccc1,[1,0,0,0,3,0]);
        var context = Block(0xccc3,[0,64,0,1]);
        var shared = Block(0xccc4,[64,1,0,0,0,1,0,0,0,0,0,0, 62,0,1,0,2,0,61,0]);
        var end = Block(0xccc2,[]);
        byte[] combined = [..begin,..context,..first[12..^6],..shared,..end,..end];
        await using (var session = Session(Frame(Update(4,combined))))
        {
            _ = await session.ReadEventAsync();
            var image = (RdpBitmap)await session.ReadEventAsync();
            McsTests.Check(image is {Width:62,Height:61} && image.Bgra32.Span[^4] == 128,
                "Progressive shared region renders despite excess region count, late context and duplicate end");
        }

        var onlyShared = Update(9,[..first[..12],..shared,..end]);
        await using (var session = Session([..Frame([..Update(9,first),..onlyShared]),..Frame(onlyShared),..refine]))
        {
            _ = await session.ReadEventAsync();
            var combinedFrame = (RdpBitmap)await session.ReadEventAsync();
            var nextFrame = (RdpBitmap)await session.ReadEventAsync();
            McsTests.Check(combinedFrame.Width == 62 && combinedFrame.Bgra32.Span[^4] == 128 &&
                nextFrame.Width == 60 && nextFrame.Bgra32.Span[0] == 129,
                "Progressive shares tiles across commands only until END_FRAME");
        }

        async Task Invalid(byte[] input, string expected, bool afterStart = false)
        {
            await using var session = Session(afterStart ? [..start,..input] : input);
            _ = await session.ReadEventAsync();
            try
            {
                if (afterStart) _ = await session.ReadEventAsync();
                _ = await session.ReadEventAsync();
                throw new Exception("Accepted malformed progressive payload.");
            }
            catch (RdpException e) when (e.Error == RdpError.InvalidMessage)
            {
                McsTests.Check(e.Message.EndsWith($"Receive=Graphics Check=Progressive{expected} Command=2 Codec=9."),
                    $"Progressive rejects {expected} with a fixed diagnostic");
            }
        }
        // Input may be queued while the UI is still waiting for its receive
        // error. Completion must retain the original protocol failure.
        await using (var closing = Session([..start,..Frame([..delete,..Update(9,upgrade)])]))
        {
            _ = await closing.ReadEventAsync();
            _ = await closing.ReadEventAsync();
            try { _ = await closing.ReadEventAsync(); throw new Exception("Deleted context accepted."); }
            catch (RdpException e) when (e.Error == RdpError.InvalidMessage)
            {
                McsTests.Check(closing.IsClosed && !closing.IsActive && closing.Completion.IsCompletedSuccessfully &&
                    e.Message.Contains("Check=ProgressiveUpgradeContext") &&
                    e.FailureReport is { Receive: "Graphics", Check: "ProgressiveUpgradeContext", Command: 2, Codec: 9 } &&
                    e.FailureReport == closing.FailureReport,
                    "Progressive receive failure reports a closed session before further input");
            }
            try { await closing.SendKeyAsync(0x1e,true); throw new Exception("Input sent after shutdown."); }
            catch (ObjectDisposedException e) when (e.ObjectName == nameof(RdpSession))
            {
                McsTests.Check((await closing.Completion).Reason == RdpDisconnectReason.ProtocolError,
                    "Late input preserves the original graphics termination reason");
            }
        }
        await Invalid(Frame([..delete,..Update(9,upgrade)]),"UpgradeContext",true);
        await Invalid(Frame(Update(10,upgrade)),"UpgradeContext",true);
        await Invalid(Frame([..Cmd(10,"0100"),..Cmd(9,"01008007380420"),..Update(9,difference)]),"Difference",true);
        await Invalid(Frame([..Cmd(9,"02008007380420"),..Update(9,difference,2)]),"Difference",true);
        await Invalid(Frame(Update(10,difference)),"Difference");
        await Invalid(Frame(Update(9,first[..^1])),"Block");
        await Invalid(Frame(Update(9,first[..^6])),"Frame");
        var invalidLength = first.ToArray();
        invalidLength[26]--;
        await Invalid(Frame(Update(9,invalidLength)),"Region");
        var truncated = first.ToArray();
        truncated[74] = 1;
        await Invalid(Frame(Update(9,truncated)),"Rlgr");
        var brokenUpgrade = upgrade.ToArray();
        brokenUpgrade[75] = 1;
        await Invalid(Frame(Update(9,brokenUpgrade)),"Raw",true);
        var highBand = first.ToArray();
        highBand[44] = 0;
        highBand[47] = 0x10;
        await Invalid(Frame([..Update(9,highBand),..Update(9,upgrade)]),"Srl");
        var invalidQuant = first.ToArray();
        invalidQuant[44] = 9;
        await Invalid(Frame(Update(9,invalidQuant)),"Quantizer");
        var overflow = first.ToArray();
        overflow[30] = 0xff; overflow[31] = 0xff;
        await Invalid(Frame(Update(9,overflow)),"Rectangle");
        var damaged = first.ToArray();
        damaged[65] = 1;
        await Invalid(Frame(Update(9,damaged)),"Quantizer");
    }

    private static async Task LargeChannelAsync(RdpClientOptions options, byte[] confirm, byte[] start)
    {
        // Compare a full DATA_FIRST with a fragmented update with the
        // same image. Both are inside the negotiated static channel chunk.
        var bitmap = RdpWire.Build(w =>
        {
            w.U16(1); w.U16(0); w.Write((byte)0x20);
            w.U16(0); w.U16(0); w.U16(32); w.U16(16);
            w.Write(2048); w.Write(new byte[2048]);
        });
        byte[] message = [0xe0,4,..Cmd(9,"01002000100020"),..Cmd(15,"010000000000000000000000"),
            ..start,..Cmd(1,Convert.ToHexString(bitmap)),..Cmd(12,"2A000000")];
        byte[] header = [0x24,1,(byte)message.Length,(byte)(message.Length >> 8)];
        byte[] prefix = [..Indication(1008,[0x50,0,1,0]),
            ..Indication(1008,[0x10,1,.."Microsoft::Windows::RDS::Graphics\0"u8]),
            ..Indication(1008,[0x30,1,0xe0,4,..confirm]),0,5,3,0,0];
        async Task<RdpBitmap> Read(int limit, byte[] fragments)
        {
            var io = new ScriptedStream([..prefix,..fragments]);
            var link = new McsConnection(io,1010,1007) { Channels = new Dictionary<string,int>{{"drdynvc",1008}} };
            var active = new ActiveShare(link,1,1002,new(1920,1080,32)) { ChannelChunkSize=limit };
            await using var session = new RdpSession(active,new(link),options:options);
            _ = await session.ReadEventAsync();
            return (RdpBitmap)await session.ReadEventAsync();
        }
        // A message just over 1590 bytes can still fit in DATA_FIRST.
        byte[] edge = [0xe0,4,..Cmd(9,"01002F00080020"),..Cmd(15,"010000000000000000000000"),
            ..start,..Cmd(1,"0100000020000000002F000800E0050000"+new string('0',3008)),..Cmd(12,"2A000000")];
        var single = await Read(1600,Indication(1008,[0x24,1,(byte)edge.Length,(byte)(edge.Length >> 8),..edge]));
        McsTests.Check(edge.Length is >1590 and <=1596 && single is {Width:47,Height:8},
            "Single DATA_FIRST completes at the 1600-byte DVC boundary");
        byte[] full = Indication(1008,[..header,..message],0x93);
        var complete = await Read(4096,full);
        var fragmented = await Read(1600,[..Indication(1008,[..header,..message[..1590]]),
            ..Indication(1008,[0x30,1,..message[1590..]])]);
        McsTests.Check(complete is {Width:32,Height:16} && complete.Bgra32.Span.SequenceEqual(fragmented.Bgra32.Span),
            "Negotiated large static chunk and split graphics update display identical pixels");
        try { await Read(1600,full); throw new Exception("Oversize static channel fragment accepted."); }
        catch (RdpException e) when (e.Error==RdpError.InvalidMessage)
        {
            McsTests.Check(e.Message.Contains("Receive=VirtualChannel Check=ChunkSize") && e.Message.Contains("Limit=1600"),
                "Unnegotiated large chunk reports size without pixels");
        }
        try { await Read(1600,Indication(1008,[0x20,1,1,0xe0,4])); throw new Exception("Invalid DATA_FIRST accepted."); }
        catch (RdpException e) when (e.Error==RdpError.InvalidMessage)
        {
            McsTests.Check(e.Message.Contains("Receive=VirtualChannel Check=GraphicsLength"),
                "DVC message length cannot be smaller than the first fragment");
        }
    }

    internal static async Task RunAsync()
    {
        Compression();
        Codecs();
        Progressive();
        await ProgressiveInteropAsync();
        var options = new RdpClientOptions { BitsPerPixel = 32, GraphicsMode = RdpGraphicsMode.RemoteFx, EnableAudioInput = true };
        McsTests.Check(!new RdpClientOptions().EnableGraphicsPipeline && options.ChannelNames.SequenceEqual(["drdynvc"]),
            "Graphics pipeline requires opt-in and shares one dynamic channel");
        try { McsConnection.ConnectInitial(options with { BitsPerPixel = 16 }); throw new Exception(); }
        catch (ArgumentException) { McsTests.Check(true, "Reject ambiguous graphics pipeline depth"); }
        var confirm = Cmd(0x13, "040008000400000001000000");
        var start = Cmd(0x0b, "000000002A000000");
        await LargeChannelAsync(options,confirm,start);
        var broken = new ScriptedStream([
            .. Indication(1008,[0x50,0,1,0]),
            .. Indication(1008,[0x10,1,.."Microsoft::Windows::RDS::Graphics\0"u8]),
            .. Indication(1008,[0x30,1,0xe0,4,..confirm]),
            0,5,3,0,0, // fast-path synchronize precedes a malformed graphics command
            .. Indication(1008,[0x30,1,0xe0,4,..Cmd(1,"01000f0020")])]);
        var source = new McsConnection(broken,1010,1007) { Channels=new Dictionary<string,int>{{"drdynvc",1008}} };
        await using (var bad = new RdpSession(new(source,1,1002,new(1920,1080,32)),new(source),options:options))
        {
            _ = await bad.ReadEventAsync();
            try { await bad.ReadEventAsync(); throw new Exception("Bad surface accepted."); }
            catch(RdpException e) when(e.Error == RdpError.InvalidMessage)
            {
                McsTests.Check(e.Message.EndsWith("Receive=Graphics Check=Surface Command=1 Codec=15."),
                    "Graphics error is distinguished from an earlier fast-path packet");
            }
        }
        byte[] message = [0xe0,4, .. Cmd(9,"01000300020020"), .. Cmd(15,"010000000A00000014000000"),
            .. start, .. Cmd(4, "01001122330001000000000003000200"),
            .. Cmd(1, "010000002000000000010001000400000044556600"),
            .. Cmd(6, "0100000000000000000001000000000001000100"),
            .. Cmd(7, "01000100010002000100"), .. Cmd(8, "0100"),
            .. Cmd(5, "010001000000000002000100010001000000"), .. Cmd(12, "2A000000")];
        var wire = new ScriptedStream([
            .. Indication(1008, [0x50,0,1,0]),
            .. Indication(1008, [0x11,0x34,0x12, .. "Microsoft::Windows::RDS::Graphics\0"u8]),
            .. Indication(1008, [0x31,0x34,0x12,0xe0,4, .. confirm]),
            .. Indication(1008, [0x25,0x34,0x12,(byte)message.Length,(byte)(message.Length >> 8), .. message[..6]]),
            .. Indication(1008, [0x31,0x34,0x12, .. message[6..]]),
            .. Indication(1008, [0x41,0x34,0x12])
        ]);
        var mcs = new McsConnection(wire, 1010, 1007) { Channels = new Dictionary<string,int> { ["drdynvc"] = 1008 } };
        await using var session = new RdpSession(new(mcs, 1, 1002, new(800,600,32)), new(mcs), options: options);
        McsTests.Check(await session.ReadEventAsync() is RdpGraphicsPipelineReady { Version: 0x80004 } && wire.Sent.Count == 3 &&
            wire.Sent[^1].AsSpan()[^25..].SequenceEqual(Convert.FromHexString("31341212000000160000000100040008000400000001000000")),
            "Graphics DVC v8 thin-client negotiation and audio coexistence");
        var bitmap = (RdpBitmap)await session.ReadEventAsync();
        McsTests.Check(bitmap is { X:10, Y:20, Width:3, Height:2 } &&
            bitmap.Bgra32.Span.SequenceEqual(Convert.FromHexString("445566FF445566FF112233FF112233FF112233FF445566FF")),
            "Fragmented frame applies fills, raw pixels, overlapping copies and cache before display");
        McsTests.Check(wire.Sent.Count == 4 && wire.Sent[^1].AsSpan()[^23..].SequenceEqual(
            Convert.FromHexString("3134120D00000014000000000000002A00000001000000")) &&
            session.GraphicsStatistics.Rectangles == 1, "Exactly one uncompressed acknowledgement after frame assembly");
        McsTests.Check(await session.ReadEventAsync() is RdpGraphicsPipelineClosed && session.IsActive,
            "Graphics close releases surfaces without disconnecting");
        byte[] legacy = Convert.FromHexString("008021011B000100010000000000C700C700C800C800100001040500F3409C00F8");
        var original = new McsConnection(new ScriptedStream(legacy), 1010, 1007);
        await using var fallback = new RdpSession(new(original, 1, 1002, new(200,200,16)), new(original), options: options);
        McsTests.Check(await fallback.ReadEventAsync() is RdpBitmap { Width:200, Height:200 } &&
            fallback.TrafficStatistics.SentPackets == 0, "Classic graphics remain usable when the server does not open GFX");
        var surface = new GraphicsSurfaces();
        int copied = 0;
        void Process(int kind, byte[] body) => surface.Process(kind, new(body), session.Info, ref copied);
        Process(9,[1,0,2,0,2,0,0x20]);
        Process(15,[1,0,..new byte[10]]);
        Process(11,new byte[8]);
        Process(1,Convert.FromHexString("01000A002000000000020002000D00000020102030405060708090A0B0C0"));
        Process(1,Convert.FromHexString("01000C00200000000002000200060000004C4101000304"));
        var frame = surface.Process(12, new(new byte[4]), session.Info, ref copied);
        McsTests.Check(frame?.Pixels.Single().Bgra32.Span.SequenceEqual(
            Convert.FromHexString("B07030FFC08040FF905010FFA06020FF")) == true,
            "GFX planar decode and alpha-only stream preserve the desktop color channels");
        var padded = new byte[332];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(padded, 800);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(padded.AsSpan(4), 600);
        Process(14,padded);
        Process(10,[1,0]);
        try { Process(15,[1,0,..new byte[10]]); throw new Exception(); }
        catch (InvalidDataException) { McsTests.Check(true,"Removed graphics surfaces cannot be remapped"); }
        surface.Clear();
        int count = 0;
        surface.Process(11, new(start.AsMemory(8)), session.Info, ref count);
        try { surface.Process(12, new(new byte[4]), session.Info, ref count); throw new Exception("Wrong frame acknowledged."); }
        catch (InvalidDataException) { McsTests.Check(true, "Mismatched END_FRAME never yields an acknowledgement"); }
    }
}
