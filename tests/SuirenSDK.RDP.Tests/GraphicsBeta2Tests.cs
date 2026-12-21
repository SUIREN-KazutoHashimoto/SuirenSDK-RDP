using SuirenSDK.RDP;
using static ChannelTests;

internal static class GraphicsBeta2Tests
{
    private static byte[] Wire(int codec, byte[] body, int width = 4, int height = 2) => RdpWire.Build(w =>
    {
        w.U16(1); w.U16(codec); w.Write((byte)32);
        w.U16(0); w.U16(0); w.U16(width); w.U16(height);
        w.Write(body.Length); w.Write(body);
    });

    internal static void Avc()
    {
        // Use different chroma samples at the same odd pixel in the two layouts.
        static byte[] Aux()
        {
            var aux = AvcTests.Nv12(16, 16, 128);
            aux[0] = 160;
            aux[256] = 144;
            return aux;
        }
        var view = AvcTests.View(new RdpRegion(0, 0, 4, 2));
        byte[] both = [.. BitConverter.GetBytes(view.Length), .. view, .. view];
        var decoder = new AvcTests.Fake(AvcTests.Nv12(16,16,70), Aux(), AvcTests.Nv12(16,16,70), Aux(),
            AvcTests.Nv12(16,16,70));
        int factories = 0, pixels = 0;
        var surface = new GraphicsSurfaces(RdpGraphicsMode.Avc444V2, (_,_) => { factories++; return decoder; });
        GraphicsSurfaces.Frame? Send(int id, byte[] body) =>
            surface.Process(id, new(body), new(1920,1080,32), ref pixels);
        try
        {
            Send(9, [1,0,16,0,16,0,32]);
            Send(15, [1,0,.. new byte[10]]);
            foreach (var (codec, expected) in new[] { (14,100), (15,129), (11,70) })
            {
                Send(11, new byte[8]);
                Send(1, Wire(codec, codec == 11 ? view : both));
                var painted = Send(12, new byte[4])!.Pixels.Single();
                McsTests.Check(painted is { Width:4, Height:2 } && painted.Bgra32.Span[4] == expected,
                    $"AVC444v2 uses the wire layout of codec {codec} on the same surface");
            }
            McsTests.Check(factories == 1 && decoder.Count == 5, "Mixed AVC updates preserve the decoder");
        }
        finally { surface.Clear(); }
        foreach (var (mode, codec) in new[] {
            (RdpGraphicsMode.Progressive, 11), (RdpGraphicsMode.Progressive, 14),
            (RdpGraphicsMode.Avc420, 14), (RdpGraphicsMode.Avc420, 15), (RdpGraphicsMode.Avc444, 15) })
        {
            var other = new GraphicsSurfaces(mode, (_,_) => throw new Exception("Unnegotiated decoder used"));
            try
            {
                other.Process(9, new(new byte[] {1,0,16,0,16,0,32}), new(800,600,32), ref pixels);
                other.Process(1, new(Wire(codec, codec == 11 ? view : both)), new(800,600,32), ref pixels);
                throw new Exception("Unnegotiated layout accepted");
            }
            catch (RdpUnsupportedException ex) when (ex.Message == "AVC codec not negotiated.") { }
            finally { other.Clear(); }
        }
        McsTests.Check(true, "Lower graphics modes still reject unnegotiated AVC layouts");
    }

    private static byte[] Composite(byte run) => RdpWire.Build(w =>
    {
        w.Write((byte)1); w.Write((byte)0); w.U16(7);
        w.Write(4); w.Write(15); w.Write(19);
        w.Write(new byte[] {1,2,3,run});
        // Cover two columns of the second row with the background of a band.
        w.U16(0); w.U16(1); w.U16(1); w.U16(1);
        w.Write(new byte[] {4,5,6}); w.U16(0); w.U16(0x8000);
        // Complete the second row with an uncompressed subcodec.
        w.U16(2); w.U16(1); w.U16(2); w.U16(1);
        w.Write(6); w.Write((byte)0); w.Write(new byte[] {7,8,9,10,11,12});
    });

    private static byte[] Command(int id, byte[] data) => RdpWire.Build(w =>
    {
        w.U16(id); w.U16(0); w.Write(data.Length + 8); w.Write(data);
    });

    private static byte[] Stream(byte run, bool avc = false)
    {
        byte[] Draw(byte[] clear) => [..Command(11,new byte[8]), ..Command(1,Wire(8,clear)), ..Command(12,new byte[4])];
        byte[] first = avc ? [..Command(11, new byte[8]), ..Command(1,Wire(14,[]))] : Draw(Composite(run));
        byte[] update = [0x30,1,0xe0,4, ..Command(9,[1,0,4,0,2,0,32]), ..Command(15,[1,0,.. new byte[10]]),
            ..first, ..Draw([3,1,7,0])];
        return [..Indication(1008,[0x50,0,1,0]),
            ..Indication(1008,[0x10,1,.."Microsoft::Windows::RDS::Graphics\0"u8]),
            ..Indication(1008,[0x30,1,0xe0,4,..Command(0x13,[4,0,8,0,4,0,0,0,2,0,0,0])]),
            ..Indication(1008,update)];
    }

    private static async Task GlyphAsync()
    {
        static void Reject(int slot, int width, int height, string check)
        {
            var hit = RdpWire.Build(w => { w.U16(3); w.U16(slot); });
            try { new ClearBitmap().Decode(new(hit), width, height); throw new Exception("Unexpected glyph hit"); }
            catch (InvalidDataException e)
            {
                McsTests.Check(ClearBitmap.Diagnostic(e) == check, $"ClearCodec separates {check}");
            }
        }
        Reject(4000, 2, 8, "ClearCodecGlyphIndex");
        Reject(3999, 33, 32, "ClearCodecGlyphArea");
        Reject(3999, 32, 32, "ClearCodecGlyphMiss");

        // MS-RDPEGFX Example 5. The same sixteen pixels may be requested
        // with any of these destination shapes. Use distinct colors to check order.
        var expected = Enumerable.Range(1,16).SelectMany(i => new byte[]{(byte)i,2,3,255}).ToArray();
        byte[] insert = RdpWire.Build(w =>
        {
            w.Write((byte)1); w.Write((byte)0); w.U16(4);
            w.Write(16 * 4); w.Write(0); w.Write(0);
            for (byte i = 1; i <= 16; i++) w.Write(new byte[]{i,2,3,1});
        });
        byte[] Draw(int width, int height, byte[] data) => Indication(1008, [0x30,1,0xe0,4,
            ..Command(11,new byte[8]), ..Command(1,Wire(8,data,width,height)), ..Command(12,new byte[4])]);
        byte[] stream = [..Indication(1008,[0x50,0,1,0]),
            ..Indication(1008,[0x10,1,.."Microsoft::Windows::RDS::Graphics\0"u8]),
            ..Indication(1008,[0x30,1,0xe0,4,..Command(0x13,[4,0,8,0,4,0,0,0,2,0,0,0]),
                ..Command(9,[1,0,8,0,8,0,32]), ..Command(15,[1,0,.. new byte[10]])]),
            ..Draw(2,8,insert), ..Draw(4,4,[3,1,4,0]), ..Draw(8,2,[3,2,4,0]), ..Draw(2,8,[3,3,4,0]),
            ..Draw(4,3,[3,4,4,0])];
        var mcs = new McsConnection(new ScriptedStream(stream),1010,1007)
            { Channels = new Dictionary<string,int> {{"drdynvc",1008}} };
        var opts = new RdpClientOptions { GraphicsMode = RdpGraphicsMode.Progressive, BitsPerPixel = 32 };
        await using var session = new RdpSession(new(mcs,1,1002,new(1920,1080,32)),new(mcs),options:opts);
        if (await session.ReadEventAsync() is not RdpGraphicsPipelineReady) throw new Exception();
        foreach (var (width, height) in new[] { (2,8), (4,4), (8,2), (2,8) })
        {
            var frame = (RdpBitmap)await session.ReadEventAsync();
            McsTests.Check(frame.Width == width && frame.Height == height && frame.Bgra32.Span.SequenceEqual(expected)
                && session.IsActive && session.FailureReport == null,
                $"ClearCodec linear glyph preserves all pixels at {width}x{height}");
        }
        try { await session.ReadEventAsync(); throw new Exception("Incorrect glyph area accepted"); }
        catch (RdpException e) when (e.Error == RdpError.InvalidMessage)
        {
            McsTests.Check(e.FailureReport is { Receive:"Graphics", Command:1, Codec:8, Check:"ClearCodecGlyphSize" },
                "ClearCodec rejects a mismatched pixel count on cache hit");
        }
    }

    internal static async Task ClearAsync()
    {
        await GlyphAsync();
        var expected = Convert.FromHexString("010203FF010203FF010203FF010203FF040506FF040506FF070809FF0A0B0CFF");
        var overlap = Composite(4);
        overlap[^19] = 1; // Draw one pixel twice and leave the last one untouched.
        try { new ClearBitmap().Decode(new(overlap),4,2); throw new Exception("Overlapping layers hide a gap"); }
        catch (InvalidDataException e)
        {
            McsTests.Check(ClearBitmap.Diagnostic(e) == "ClearCodecResidual", "ClearCodec counts distinct pixels");
        }
        foreach (var (run, avc) in new[] { (4,false), (5,false), (8,false), (3,false), (9,false), (0,false), (0,true) })
        {
            var mcs = new McsConnection(new ScriptedStream(Stream((byte)run, avc)),1010,1007)
                { Channels = new Dictionary<string,int> {{"drdynvc",1008}} };
            var opts = new RdpClientOptions { GraphicsMode = RdpGraphicsMode.Progressive, BitsPerPixel = 32 };
            await using var session = new RdpSession(new(mcs,1,1002,new(1920,1080,32)),new(mcs),options:opts);
            if (await session.ReadEventAsync() is not RdpGraphicsPipelineReady) throw new Exception();
            if (avc)
            {
                try { await session.ReadEventAsync(); throw new Exception("Unexpected AVC in Progressive mode"); }
                catch (RdpException e) when (e.Error == RdpError.Unsupported)
                {
                    McsTests.Check(e.FailureReport is { FailureCode:RdpFailureCode.GraphicsCodec, Receive:"Graphics",
                        Command:1, Codec:14, Check:"AvcNegotiation" }, "AVC rejection reports wire ID without content");
                }
            }
            else if (run is 4 or 5 or 8)
            {
                var original = (RdpBitmap)await session.ReadEventAsync();
                var hit = (RdpBitmap)await session.ReadEventAsync();
                McsTests.Check(original.Bgra32.Span.SequenceEqual(expected) && hit.Bgra32.Span.SequenceEqual(expected)
                    && session.IsActive && session.FailureReport == null,
                    $"ClearCodec layered residual {run}/8, overpaint and glyph hit over RdpSession");
            }
            else
            {
                try { await session.ReadEventAsync(); throw new Exception("Incomplete or oversized residual accepted"); }
                catch (RdpException e) when (e.Error == RdpError.InvalidMessage)
                {
                    McsTests.Check(e.FailureReport is { Receive:"Graphics", Command:1, Codec:8, Check:"ClearCodecResidual" },
                        $"ClearCodec rejects residual {run}/8 with a fixed diagnostic");
                }
            }
        }
    }
}
