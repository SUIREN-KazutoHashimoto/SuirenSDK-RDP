using System.Net;
using SuirenSDK.RDP;

internal static partial class SessionTests
{
    // Exercise both independent failure modes through the receive loop, without a live peer.
    internal static async Task ResizeBitmapAsync(bool stale, bool fragmented = false)
    {
        const int width = 1172, height = 664;
        var options = new RdpClientOptions
        {
            Width = 1920, Height = 1080, BitsPerPixel = 32, KeyboardLayout = 0x411,
            EnableDisplayControl = true, EnableReliableUdp = true, EnableMultifragmentUpdates = fragmented
        };
        var observer = new ConnectionDiagnostics(null, options);
        observer.Report(RdpStage.ReliableUdpUnavailable);
        byte[] pause = Indication(Control(6, new byte[6]));
        byte[] init = ChannelTests.Indication(1008, DvcCapabilities(3, 3));
        byte[] open = ChannelTests.Indication(1008, [0x10,7,.."Microsoft::Windows::RDS::DisplayControl\0"u8]);
        byte[] limits = ChannelTests.Indication(1008, [0x3c,7,..RdpWire.Build(w =>
        {
            foreach (int value in new[] {5,20,16,8192,8192}) w.Write(value);
        })]);
        byte[] late = stale ? [..Tile(1912,936,true), ..Indication(Notice(0)), ..Tile(64,64,false)] : [];
        byte[] early = stale ? Tile(width,height,true) : [];
        byte[] repaint = stale ? [] : RepaintBatch(fragmented);
        var stream = new ScriptedStream([..Indication(License), ..Active(1920,1080), ..Tile(1920,1080,false),
            ..init, ..open, ..limits, ..pause, ..Active(1912,936), ..Tile(1912,936,true),
            ..pause, ..late, ..ChannelTests.Indication(1008,[0x40,7]),
            ..Active(width,height,fragmented,early), ..repaint, ..Indication(Data(38,[2,0,0,0,..new byte[576]]))]);
        var mcs = new McsConnection(stream, User, Io)
            { Channels = new Dictionary<string,int> { ["drdynvc"]=1008 } };
        var (share, reader) = await SessionActivation.OpenAsync(mcs, options, IPAddress.Loopback, default, observer);
        await using var session = new RdpSession(share, reader, observer, options);
        if (await session.ReadEventAsync() is not RdpBitmap || await session.ReadEventAsync() is not RdpDisplayControlReady)
            throw new Exception("Missing desktop or display channel.");
        foreach (var (w,h) in new[] { (1912,936), (width,height) })
        {
            await session.RequestDesktopResizeAsync(w,h);
            if (await session.ReadEventAsync() is not RdpSessionDeactivated ||
                await session.ReadEventAsync() is not RdpSessionReactivated || (session.Info.Width,session.Info.Height) != (w,h))
                throw new Exception("Lost desktop transition.");
            if (w == 1912 && await session.ReadEventAsync() is not RdpBitmap { X:1908, Y:935 })
                throw new Exception("Lost first resize.");
        }
        int count = stale ? 1 : fragmented ? 777 : 586;
        // A pending display control close must survive the inactive interval, in wire order.
        if (await session.ReadEventAsync() is not RdpDisplayControlClosed) throw new Exception("Lost channel close.");
        int pixels = 0;
        for (int i = 0; i < count; i++)
        {
            var b = (RdpBitmap)await session.ReadEventAsync();
            int x = stale ? width-4 : fragmented ? i%37*32 : i%293*4;
            int y = stale ? height-1 : fragmented ? i/37*32 : i/293;
            if ((b.X,b.Y) != (x,y) || b.X+b.Width > width || b.Y+b.Height > height ||
                !b.Bgra32.Span[..4].SequenceEqual(fragmented ? new byte[] {0,0,0,255} : new byte[] {33,22,11,255}))
                throw new Exception("Unexpected or stale pixels.");
            pixels += b.Width*b.Height;
        }
        McsTests.Check(pixels == (stale ? 4 : fragmented ? width*height : width*2) &&
            await session.ReadEventAsync() is RdpLogonNotification && session.IsActive && session.FailureReport is null,
            $"Classic shrink 1912x936 to 1172x664, stale={stale}, rectangles={count}, fragmented={fragmented}");
    }

    private static byte[] RepaintBatch(bool fragmented)
    {
        byte[] body = RdpWire.Build(w =>
        {
            w.U16(1);
            w.U16(fragmented ? 777 : 586);
            if (!fragmented)
            {
                for (int y = 1; y <= 2; ++y)
                for (int x = 4; x <= 1172; x += 4)
                    w.Write(Tile(x,y,false).AsSpan(9));
                return;
            }
            // A complete opaque 32-bpp RLE repaint in 32x32 tiles, including both partial edges.
            for (int y = 0; y < 664; y += 32)
            for (int x = 0; x < 1172; x += 32)
            {
                int width = Math.Min(32,1172-x), height = Math.Min(32,664-y);
                foreach (int value in new[] {x,y,x+width-1,y+height-1,width,height,32,0x401,1+3*height}) w.U16(value);
                w.Write((byte)0x30);
                for (int n = 0; n < 3*height; ++n) w.Write((byte)(width == 32 ? 0x02 : 0x41));
            }
        });
        return RdpWire.Build(w =>
        {
            for (int offset = 0; offset < body.Length;)
            {
                int length = Math.Min(body.Length-offset, 24001);
                int part = !fragmented ? 0 : offset == 0 ? 2 : offset+length == body.Length ? 1 : 3;
                w.Write((byte)0);
                w.Big16(0x8000 | (length+6));
                w.Write((byte)(1 | part << 4));
                w.U16(length);
                w.Write(body.AsSpan(offset,length));
                offset += length;
            }
        });
    }

    internal static async Task ResizeBitmapChecksAsync()
    {
        static async Task Reject(byte[] data, string label, bool slow = false)
        {
            var options = new RdpClientOptions { BitsPerPixel = 32, EnableDisplayControl = true,
                EnableMultifragmentUpdates = true };
            byte[] packet = slow ? Indication(Data(2, data[5..])) : data;
            var stream = new ScriptedStream([..Tile(1912,936,true), ..Indication(Control(6,new byte[6])),
                ..Active(1172,664,true), ..packet]);
            var mcs = new McsConnection(stream,User,Io);
            var observer = new ConnectionDiagnostics(null,options);
            await using var session = new RdpSession(new(mcs,ShareId,Server,new(1912,936,32)),new(mcs),observer,options);
            if (await session.ReadEventAsync() is not RdpBitmap ||
                await session.ReadEventAsync() is not RdpSessionDeactivated ||
                await session.ReadEventAsync() is not RdpSessionReactivated)
                throw new Exception("Missing shrink.");
            try { await session.ReadEventAsync(); throw new Exception("Accepted invalid bitmap."); }
            catch (RdpException e) when (e.Error == RdpError.InvalidMessage)
            {
                var report = e.FailureReport!;
                string path = slow ? "SlowPath" : "FastPath";
                int type = slow ? 2 : 1;
                McsTests.Check(report == session.FailureReport && report is
                    { FirstBitmapDecoded:false, ReactivationCount:1, LastStage:RdpStage.FontMapReceived,
                      DisconnectReason:RdpDisconnectReason.ProtocolError, History.Count:0 } &&
                    report.Check == label && report.Receive == path && report.MessageType == type &&
                    report.ToJson().Contains("\"check\":\"" + label + "\"") &&
                    e.Message.EndsWith($"Receive={path} Check={label} Type={type}.") &&
                    !report.ToJson().Contains("private-data") && !e.Message.Contains("private-data"),
                    $"Classic shrink validates {path} {label} with trace off");
            }
        }

        await Reject([0,5,1,8,0], "FastPathLength");
        await Reject([0,6,0x11,1,0,0], "FastPathFragment");
        await Reject([0,7,1,2,0,3,0], "FastPathBitmapType");
        await Reject([0,9,1,4,0,1,0,1,0], "BitmapCount");
        await Reject(Tile(1912,936,false), "BitmapBounds");
        await Reject(Tile(1912,936,true), "BitmapBounds", slow:true);
        byte[] bad = Tile(1172,664,false);
        bad[17] = 3;
        await Reject(bad, "BitmapExtent");
        bad = Tile(1172,664,true);
        ++bad[25];
        await Reject(bad, "BitmapLength");
        bad = Tile(1172,664,true);
        bad[28] = 0x1f;
        await Reject(bad, "BitmapPlanar");
        bad[23] = 1;
        bad[24] = 0;
        await Reject(bad, "BitmapCompressionHeader");
        bad = Tile(1172,664,false);
        "private-data"u8.CopyTo(bad.AsSpan(27));
        --bad[25];
        await Reject(bad, "BitmapRaw");
        bad = Tile(1172,664,false);
        ++bad[1]; ++bad[3];
        await Reject([..bad,0], "BitmapUpdateTrailing");

        // An intervening notice must not reset the per-activation frame budget.
        byte[] tile = Tile(1912,936,false);
        byte[] sixteen = Enumerable.Range(0,16).SelectMany(_ => tile).ToArray();
        var wire = new ScriptedStream([..sixteen, ..Indication(Notice(0)), ..sixteen, ..tile, ..Active(1172,664)]);
        var reader = new ShareReader(new(wire, User, Io));
        await reader.NextActivationAsync(default, awaitingDemand:true);
        try { await reader.NextActivationAsync(default, awaitingDemand:true); throw new Exception("Lost frame bound."); }
        catch (InvalidDataException e) when (e.Message == "Too many updates during activation.") { }

        BitmapCheck? check = null;
        try
        {
            BitmapUpdate.Decode(new(new byte[] {1,16}.Concat(new byte[4097*18]).ToArray()), new(1172,664,32), ref check);
            throw new Exception("Lost rectangle bound.");
        }
        catch (InvalidDataException) when (check == BitmapCheck.BitmapCount) { }
        byte[] large = Tile(4,1,false)[7..];
        BitConverter.GetBytes((ushort)4096).CopyTo(large,10);
        BitConverter.GetBytes((ushort)1100).CopyTo(large,12);
        try
        {
            BitmapUpdate.Decode(new(large),new(4096,1100,32),ref check);
            throw new Exception("Lost pixel bound.");
        }
        catch (InvalidDataException) when (check == BitmapCheck.BitmapBudget) { }
        McsTests.Check(true,"Classic resize keeps frame, rectangle and decoded pixel limits");
    }
}
