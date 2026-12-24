using SuirenSDK.RDP;

internal static class GraphicsCacheTests
{
    private static byte[] Command(int kind, byte[] body) => RdpWire.Build(w =>
    {
        w.U16(kind); w.U16(0); w.Write(body.Length + 8); w.Write(body);
    });

    private static byte[] Save(int slot, int edge = 1) => Command(6, RdpWire.Build(w =>
    {
        w.U16(1); w.Write(0UL); w.U16(slot);
        w.U16(0); w.U16(0); w.U16(edge); w.U16(edge);
    }));

    private static void Reject(Action action)
    {
        try { action(); throw new Exception("Out-of-range graphics data accepted"); }
        catch (InvalidDataException) { }
    }

    // Exercise the actual DVC confirmation, copy, eviction, and draw paths.
    internal static void Confirm(uint version, uint flags, RdpGraphicsMode expected, int last)
    {
        var channel = new GraphicsChannel(RdpGraphicsMode.Avc444V2, () => true);
        var events = new Queue<RdpEvent>();
        var output = new List<RdpBitmap>();
        void Feed(byte[] data) => channel.Route(data, null, null, new(1920,1080,32), events,
            (images, _, _) => output.AddRange(images));
        void Send(byte[] commands) => Feed([0x30,1,0xe0,4,..commands]);
        try
        {
            Feed([0x10,1,.."Microsoft::Windows::RDS::Graphics\0"u8]);
            Send(Command(0x13, RdpWire.Build(w =>
            {
                w.Write(version); w.Write(version == 0xa0100 ? 16 : 4); w.Write(flags);
                if (version == 0xa0100) w.Write(new byte[12]);
            })));
            if (events.Dequeue() is not RdpGraphicsPipelineReady ready || ready.Mode != expected)
                throw new Exception("Unexpected confirmed mode");
            byte[] draw = Command(7, RdpWire.Build(w =>
            {
                w.U16(last); w.U16(1); w.U16(1); w.U16(1); w.U16(0);
            }));
            Send([..Command(9,[1,0,2,0,1,0,32]), ..Command(15,[1,0,..new byte[10]]),
                ..Command(11,new byte[8]), ..Command(4,[1,0,1,2,3,255,1,0,0,0,0,0,1,0,1,0]),
                ..Save(last), ..draw, ..Command(12,new byte[4])]);
            McsTests.Check(output.Single().Bgra32.Span.SequenceEqual(new byte[]{1,2,3,255,1,2,3,255}),
                $"Graphics {version:X}/{flags:X} selects {expected} and copies slot {last}");
            Send(Command(8, BitConverter.GetBytes((ushort)last)));
            Reject(() => Send(draw));
            Reject(() => Send(Save(0)));
            Reject(() => Send(Save(last + 1)));
        }
        finally { channel.Clear(); }
    }

    private static void CacheBudget(bool small)
    {
        var channel = new GraphicsChannel(RdpGraphicsMode.Avc420, () => true);
        var events = new Queue<RdpEvent>();
        void Feed(byte[] b) => channel.Route(b, null, null, new(1920,1080,32), events, (_,_,_)=>{});
        void Send(byte[] c) => Feed([0x30,1,0xe0,4,..c]);
        try
        {
            Feed([0x10,1,.."Microsoft::Windows::RDS::Graphics\0"u8]);
            Send([..Command(0x13,[5,1,8,0,4,0,0,0,(byte)(small ? 2 : 0),0,0,0]),
                ..Command(9,[1,0,0,4,0,4,32]), ..Command(11,new byte[8])]);
            // 4 MiB entries. Replacing an entry and evicting it both release its charge.
            for (int slot = 1; slot <= 4; slot++) Send(Save(slot,1024));
            Send(Save(4,1024));
            Send(Command(8,[1,0]));
            Send(Save(5,1024));
            int end = small ? 5 : 26;
            for (int slot = 6; slot <= end; slot++) Send(Save(slot,1024));
            Reject(() => Send(Save(end + 1)));
            McsTests.Check(true, $"Graphics cache accounts for replacement and eviction, small={small}");
        }
        finally { channel.Clear(); }
    }

    private static void Bars()
    {
        static byte[] Band(byte sequence, int rows, byte[] column, bool reset = false) => RdpWire.Build(w =>
        {
            w.Write((byte)(reset ? 4 : 0)); w.Write(sequence);
            w.Write(0); w.Write(11 + column.Length); w.Write(0);
            w.U16(0); w.U16(0); w.U16(0); w.U16(rows - 1);
            w.Write(new byte[]{1,2,3}); w.Write(column);
        });
        var clear = new ClearBitmap();
        var original = clear.Decode(new(Band(0,52,[0,1,9,8,7])),1,52);
        var shifted = clear.Decode(new(Band(1,2,[0,0x40,1])),1,2);
        var copied = clear.Decode(new(Band(2,2,[1,0x80])),1,2);
        McsTests.Check(original.Length == 208 && original[0] == 9 && original[204] == 1 &&
            shifted.AsSpan().SequenceEqual(new byte[]{1,2,3,255,9,8,7,255}) && copied.SequenceEqual(shifted),
            "ClearCodec short V-Bar can move between bands and populate a full-height slot");
        clear.Decode(new(Band(3,1,[0,1,6,5,4],true)),1,1);
        var after = clear.Decode(new(Band(4,2,[0,0x40,0])),1,2);
        McsTests.Check(after[0] == 6 && after[4] == 1, "ClearCodec cache reset restarts the short V-Bar cursor");
        var cached = clear.Decode(new(Band(5,1,[0,0x80])),1,1);
        McsTests.Check(cached[0] == 6, "ClearCodec cache reset restarts the full V-Bar cursor");
        Reject(() => clear.Decode(new(Band(6,2,[0,0x80])),1,2));
        Reject(() => new ClearBitmap().Decode(new(Band(0,53,[0,0])),1,53));
        McsTests.Check(true, "ClearCodec full V-Bar requires exact height and the band limit is 52");
        clear.Clear();
    }

    internal static void Run()
    {
        Confirm(0x80105, 0, RdpGraphicsMode.Progressive, 25600);
        Confirm(0x80105, 0x12, RdpGraphicsMode.Avc420, 4096);
        Confirm(0x80004, 1, RdpGraphicsMode.RemoteFx, 4096);
        Confirm(0x80004, 2, RdpGraphicsMode.Progressive, 4096);
        Confirm(0x80004, 0, RdpGraphicsMode.Progressive, 25600);
        Confirm(0xa0002, 0, RdpGraphicsMode.Avc444, 25600);
        Confirm(0xa0002, 0x22, RdpGraphicsMode.Progressive, 4096);
        Confirm(0xa0100, 0, RdpGraphicsMode.Avc444V2, 25600);
        foreach (var (v, flags) in new[] { (0x80004u, 0x10u), (0xa0002u, 1u), (0xa0100u, 2u) })
        {
            try { Confirm(v, flags, RdpGraphicsMode.Avc444V2, 25600); throw new Exception("Unknown flags accepted"); }
            catch (RdpUnsupportedException ex) when (ex.Message.StartsWith("Unexpected graphics capability selection.")) { }
        }
        McsTests.Check(true, "Graphics confirmation rejects unrecognized flags");
        CacheBudget(true);
        CacheBudget(false);
        Bars();
    }
}
