using SuirenSDK.RDP;
using static ChannelTests;

internal static class MonitorTests
{
    internal static async Task RunAsync()
    {
        var options = new RdpClientOptions { EnableDisplayControl = true };
        var request = McsConnection.ConnectInitial(options);
        int offset = request.AsSpan().IndexOf(new byte[] { 1, 192, 216, 0 });
        McsTests.Check(offset > 0 && (request[offset + 144] & 0x40) != 0, "Advertise server monitor layout updates");
        byte[] caps = RdpWire.Build(w =>
        {
            w.Write((byte)0x30); w.Write((byte)1);
            w.Write(5u); w.Write(20u); w.Write(2u); w.Write(3840u); w.Write(2160u);
        });
        var stream = new ScriptedStream([.. Indication(1008, [0x50, 0, 1, 0]),
            .. Indication(1008, [0x10, 1, .. "Microsoft::Windows::RDS::DisplayControl\0"u8]),
            .. Indication(1008, caps)]);
        var mcs = new McsConnection(stream, 1010, 1007) { Channels = new Dictionary<string, int> { ["drdynvc"] = 1008 } };
        await using var session = new RdpSession(new(mcs, 1, 1002, new(800, 600, 16)), new(mcs), options: options);
        McsTests.Check(await session.ReadEventAsync() is RdpDisplayControlReady { MaximumMonitors: 2, MaximumPixels: 16588800 },
            "Server area accounts for number of monitors");
        var main = new RdpMonitor(0, 0, 3840, 2160, true, 150);
        var left = new RdpMonitor(-3840, 0, 3840, 2160, false, 125, 140, 180);
        await session.RequestMonitorLayoutAsync([main, left]);
        var raw = new PacketReader(stream.Sent[^1].AsMemory()[^98..]);
        raw.Expect([0x30, 1]);
        foreach (int field in new[] { 2, 96, 40, 2, 1, 0, 0, 3840, 2160 })
            if (raw.U32() != field) throw new Exception("Unexpected layout field.");
        raw.Take(12);
        if (raw.U32() != 150 || raw.U32() != 100 || raw.U32() != 0 || (int)raw.U32() != -3840) throw new Exception();
        raw.Take(20);
        McsTests.Check(raw.U32() == 180 && raw.U32() == 125 && raw.U32() == 140 && session.Info.Width == 800,
            "Dual 4K request carries negative coordinates, independent orientation and scale, no speculative resize");
        raw.End();
        int before = stream.Sent.Count;
        foreach (RdpMonitor[] bad in new RdpMonitor[][] { [], [left], [main, main],
            [main, left with { Left = 3842 }], [main, left with { Left = 3800 }],
            [main with { Orientation = 42 }], [main with { Width = 201 }], [main with { DeviceScalePercent = 125 }],
            [main with { Width = 8192, Height = 8192 }], [main, left, left] })
        {
            try { await session.RequestMonitorLayoutAsync(bad); throw new Exception("Invalid layout accepted."); }
            catch (ArgumentException) { }
        }
        McsTests.Check(stream.Sent.Count == before && !session.IsClosed, "Invalid monitor groups fail locally without writes");
        byte[] layout = RdpWire.Build(w =>
        {
            w.Write(2);
            foreach (int n in new[] { 0, 0, 3839, 2159, 1, -3840, 0, -1, 2159, 0 }) w.Write(n);
        });
        var bounds = MonitorLayout.Parse(new(layout), new(7680, 2160, 24));
        McsTests.Check(bounds[0].Primary && bounds[1] is { Left: -3840, Width: 3840 }, "Read inclusive signed monitor coordinates");
        try { MonitorLayout.Parse(new(layout), new(7680, 2200, 24)); throw new Exception(); }
        catch (InvalidDataException) { McsTests.Check(true, "Reject inconsistent server layout and desktop extent"); }
        McsTests.Check(DesktopWindow.MapPixel(-1, 900, 1920) == 0 && DesktopWindow.MapPixel(899, 900, 1920) == 1919 &&
            DesktopWindow.MapPixel(0, 1, 1920) == 0 && DesktopWindow.MapPixel(600, 1000, 1000) == 600,
            "Fitted viewport maps both edges and clamps captured mouse input");
    }
}
