using SuirenSDK.RDP;

internal static class AvcTests
{
    // One synthetic 64 x 64 black picture, constrained baseline, no B frames.
    private static readonly byte[] Black = Convert.FromHexString(
        "000000016742c00ad90426c0440000030004000003000a3c4899200000000168cb83cb2000000165888404bc98a00038a32727275d75d75d75d75d75d780");

    internal sealed class Fake(params byte[][] images) : IAvcDecoder
    {
        internal int Count;
        internal bool Closed;
        public byte[] Decode(ReadOnlyMemory<byte> picture)
        {
            if (Closed || !picture.Span.SequenceEqual(Black)) throw new Exception("Wrong coded picture.");
            return images[Count++];
        }
        public void Dispose() => Closed = true;
    }

    internal static byte[] View(params RdpRegion[] regions) => RdpWire.Build(w =>
    {
        w.Write(regions.Length);
        foreach (var r in regions)
        {
            w.U16(r.X); w.U16(r.Y); w.U16(r.X + r.Width); w.U16(r.Y + r.Height);
        }
        foreach (var _ in regions) w.U16(0x6430);
        w.Write(Black);
    });

    internal static byte[] Nv12(int w, int h, byte y)
    {
        var image = new byte[w * h * 3 / 2];
        image.AsSpan(0, w * h).Fill(y);
        image.AsSpan(w * h).Fill(128);
        return image;
    }

    private static void Invalid(Action action, string message)
    {
        try { action(); throw new Exception("Invalid AVC data accepted."); }
        catch (InvalidDataException) { McsTests.Check(true, message); }
    }

    // Locally generated solid black 1920 x 1080 IDR, 1920 x 1088 coded,
    // high profile, no B frames, no SEI. Contains no captured desktop.
    private static readonly byte[] FullHd = Convert.FromBase64String(
        "AAAAAWdkECisuA8ARPy4CIAAAAMAgAAAAwECAAAAAWjuDyyLAAABZYiEBL/+963fgU3DKzVrulc4tMurlDQ9UfaUpni2SAAAAwAAAwAAAwAAAwAAMumtDm1EcOH+g8AAAAMAAAMAH4AAAAZcAAADAioAAAMBCwAAAwDUAAADAMkAAAMA4gAAAwD+AAADATIAAAMCGgAABAQAAAYoAAAOwAAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAAwAAQEE=");

    internal static void Run()
    {
        AvcStream.Validate(FullHd,1920,1088,true);
        McsTests.Check(true,"H.264 admits 1080p inside 1088 coded lines");
        Invalid(() => AvcStream.Validate(FullHd,1920,1072,true),"H.264 cropping cannot override the coded dimensions");
        AvcStream.Validate(Black, 64, 64, true);
        McsTests.Check(true, "H.264 accepts a 64x64 constrained baseline SPS with emulation prevention");
        Invalid(() => AvcStream.Validate(Black, 32, 64, true), "H.264 rejects unexpected coded dimensions");
        Invalid(() => AvcStream.Validate(Black[..16], 64, 64, true), "H.264 requires a complete first access unit");
        Invalid(() => AvcStream.Validate(Black.AsSpan(36), 64, 64, true), "H.264 requires a sequence before any slice");
        Negotiation();
        Regions();
        Surfaces();
        if (!OperatingSystem.IsWindows())
        {
            McsTests.Check(!MediaFoundationAvc.Available(), "AVC disabled without Windows Media Foundation");
            return;
        }
        if (!System.Runtime.InteropServices.NativeLibrary.TryLoad("mfplat.dll", typeof(AvcTests).Assembly,
            System.Runtime.InteropServices.DllImportSearchPath.System32, out var platform))
        {
            Console.WriteLine("SKIP Windows AVC, Media Foundation platform not installed");
            return;
        }
        System.Runtime.InteropServices.NativeLibrary.Free(platform);
        using var registered = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\{62CE7E72-4C71-4D20-B15D-452831A87D9D}");
        if (registered is null)
        {
            Console.WriteLine("SKIP Windows AVC, H.264 transform not installed");
            return;
        }
        using (var fullDecoder = new MediaFoundationAvc(1920,1088,false))
        {
            var frame = fullDecoder.Decode(FullHd);
            McsTests.Check(frame.Length == 1920*1088*3/2 && frame[0]==16 && frame[1079*1920+1919]==16,
                "Media Foundation decodes the first and last visible lines of a 1080p IDR");
        }
        foreach (bool preferHardware in new[] { false, true })
        {
            using var decoder = new MediaFoundationAvc(64, 64, preferHardware);
            for (int n = 0; n < 2; n++)
            {
                var image = decoder.Decode(Black);
                McsTests.Check(image.SequenceEqual(Nv12(64, 64, 16)),
                    $"Media Foundation decodes H.264 to NV12 (preferHardware={preferHardware}, frame={n})");
            }
        }
    }

    private static void Negotiation()
    {
        static byte[] Command(uint version, uint flags) => RdpWire.Build(w =>
        {
            w.Write(new byte[] { 0x30, 1, 0xe0, 4 });
            w.U16(0x13); w.U16(0); w.Write(20); w.Write(version); w.Write(4); w.Write(flags);
        });
        static RdpGraphicsMode Confirm81(uint flags, bool canDecode = true)
        {
            var channel = new GraphicsChannel(RdpGraphicsMode.Avc420, () => canDecode);
            var events = new Queue<RdpEvent>();
            void Feed(byte[] p) => channel.Route(p, null, null, new(1920,1080,32), events, (_, _, _) => { });
            try
            {
                Feed([0x10,1,.. "Microsoft::Windows::RDS::Graphics\0"u8]);
                Feed(Command(0x80105,flags));
                return ((RdpGraphicsPipelineReady)events.Dequeue()).Mode;
            }
            finally { channel.Clear(); }
        }
        McsTests.Check(Confirm81(2) == RdpGraphicsMode.Progressive && Confirm81(1) == RdpGraphicsMode.RemoteFx &&
            Confirm81(0) == RdpGraphicsMode.Progressive, "8.1 without AVC reports the confirmed graphics mode");
        McsTests.Check(Confirm81(0x10) == RdpGraphicsMode.Avc420 && Confirm81(0x13) == RdpGraphicsMode.Avc420,
            "8.1 accepts AVC420 confirmations with different cache or thin-client flags");
        foreach (var item in new[] { (Flags: 0x20u, Available: true), (Flags: 0x12u, Available: false) })
        {
            try { Confirm81(item.Flags, item.Available); throw new Exception("Invalid 8.1 selection accepted."); }
            catch (RdpUnsupportedException e)
            {
                McsTests.Check(e.Message.EndsWith($"Receive=Graphics Check=Capabilities Version=0x00080105 Flags=0x{item.Flags:X8}."),
                    "Unsupported capability reports protocol identifiers without enabling an unoffered codec");
            }
        }
        foreach (var mode in new[] { RdpGraphicsMode.Avc420, RdpGraphicsMode.Avc444 })
        {
            foreach (bool available in new[] { false, true })
            {
                var channel = new GraphicsChannel(mode, () => available);
                var events = new Queue<RdpEvent>();
                List<byte[]> Route(byte[] data) =>
                    channel.Route(data, null, null, new(1024, 768, 32), events, (_, _, _) => { })!;
                var advert = Route([0x10, 1, .. "Microsoft::Windows::RDS::Graphics\0"u8])[1];
                bool full = mode == RdpGraphicsMode.Avc444;
                McsTests.Check(advert[10] == (!available ? 1 : full ? 3 : 2),
                    $"AVC advertised only with a decoder ({mode}, available={available})");
                if (!available || !full)
                {
                    try { Route(Command(0xa0002, 2)); throw new Exception("Unadvertised codec accepted."); }
                    catch (RdpUnsupportedException) { McsTests.Check(true, "AVC444 requires explicit negotiation"); }
                }
                Route(!available ? Command(0x80004, 2) : full ? Command(0xa0002, 2) : Command(0x80105, 0x12));
                McsTests.Check(events.Dequeue() is RdpGraphicsPipelineReady ready &&
                    ready.Mode == (available ? mode : RdpGraphicsMode.Progressive),
                    $"AVC selected mode matches server confirmation ({mode}, available={available})");
                channel.Clear();
            }
        }
    }

    private static void Regions()
    {
        byte[] first = Nv12(16, 32, 70), second = Nv12(16, 32, 112), aux = Nv12(16, 32, 128);
        aux[16 * 16 + 1] = 170;
        aux[24 * 16] = 160;
        aux[32 * 16 + 8 * 16] = 160;
        var fake = new Fake(first, second, aux);
        using var avc = new AvcBitmap(13, 20, (w, h) => w == 16 && h == 32 ? fake : throw new Exception());
        var target = new byte[13 * 20 * 4];
        var dirty = new List<RdpRegion>();
        void Apply(byte[] data, bool full) => avc.Apply(new(data), full, new(0,0,13,20), target, dirty.Add, _ => { });
        var left = new RdpRegion(0,16,2,2);
        var right = new RdpRegion(8,0,1,1);
        Apply(View(left, right), false);
        McsTests.Check(dirty.SequenceEqual([left,right]) && target[32] == 70 && target[36] == 0 &&
            target[16 * 13 * 4] == 70, "AVC420 crops padding and preserves gaps between masks");
        var luma = View(right);
        Apply([.. BitConverter.GetBytes(0x40000000 | luma.Length), .. luma], true);
        McsTests.Check(target[32] == 112 && target[16 * 13 * 4] == 70, "AVC444 luma-only mask preserves the previous region");
        Apply([0,0,0,128, .. View(left)], true);
        int offset = 16 * 13 * 4;
        McsTests.Check(target[offset] == 0 && target[offset + 4] == 129 && target[offset + 13 * 4 + 2] == 120 &&
            target[offset + 14 * 4] == 148 && target[32] == 112,
            "AVC444 delayed refinement interleaves B4-B7 and uses the corresponding main samples");
        McsTests.Check(fake.Count == 3 && first.All(x => x == 0) && aux.All(x => x == 0),
            "AVC pictures use one decoder and temporary NV12 is cleared");
        Invalid(() => Apply([0,0,0,192], true), "AVC444 reserved LC rejected");
        Invalid(() => Apply([1,0,0,128,0], true), "AVC444 chroma cannot claim luma bytes");
        Invalid(() => Apply([.. BitConverter.GetBytes(luma.Length), .. luma, 0], true),
            "AVC444 both metadata blocks validated before decoding");
        Invalid(() => Apply(View(new RdpRegion(11,0,3,1)), false), "AVC masks cannot write beyond the surface");
        Invalid(() => Apply([255,255,255,255], false), "AVC rectangle count is bounded");
        using var blank = new AvcBitmap(13,20, (_,_) => new Fake());
        Invalid(() => blank.Apply(new(new byte[] {0,0,0,128}.Concat(View(left)).ToArray()), true,
            new(0,0,13,20), target, _ => {}, _ => {}), "AVC444 refinement requires prior luma");
    }

    private static void Surfaces()
    {
        var fake = new Fake(Nv12(16,16,85), Nv12(16,16,128));
        var surface = new GraphicsSurfaces(RdpGraphicsMode.Avc444, (_,_) => fake);
        int pixels = 0;
        GraphicsSurfaces.Frame? Send(int command, byte[] data) =>
            surface.Process(command, new(data), new(800,600,32), ref pixels);
        Send(9, [1,0,16,0,16,0,32]);
        Send(15, [1,0, .. new byte[10]]);
        Send(11, new byte[8]);
        byte[] view = View(new RdpRegion(1,2,3,4));
        byte[] both = [.. BitConverter.GetBytes(view.Length), .. view, .. view];
        var pending = Send(1, [1,0,14,0,32,1,0,2,0,4,0,6,0, .. BitConverter.GetBytes(both.Length), .. both]);
        var bitmap = Send(12, new byte[4])!.Pixels.Single();
        McsTests.Check(pending is null && bitmap is { X:1, Y:2, Width:3, Height:4 } &&
            bitmap.Bgra32.Span[..4].SequenceEqual(new byte[] {85,85,85,255}) && fake.Count == 2,
            "AVC444 two-view update is published only at frame end");
        Send(10, [1,0]);
        McsTests.Check(fake.Closed, "AVC decoder lifetime ends with the surface");
        surface.Clear();
    }
}
