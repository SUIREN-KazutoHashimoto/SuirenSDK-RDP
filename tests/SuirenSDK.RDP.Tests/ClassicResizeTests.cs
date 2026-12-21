using System.Net;
using SuirenSDK.RDP;

internal static partial class SessionTests
{
    // Synthetic Display Control only. UDP option does not simulate a real UDP tunnel.
    private static async Task ClassicResizeAsync()
    {
        foreach (var (width, height) in new[] { (1172, 664), (1912, 936) })
        foreach (var udp in new[] { false, true })
        {
            var options = new RdpClientOptions
            {
                Width = 1920, Height = 1080, BitsPerPixel = 32, KeyboardLayout = 0x411,
                EnableDisplayControl = true, EnableReliableUdp = udp, Diagnostics = new() { Enabled = udp }
            };
            var caps = ChannelTests.Indication(1008, [0x31, 0x34, 0x12, .. RdpWire.Build(w =>
            {
                foreach (int field in new[] { 5, 20, 16, 8192, 8192 }) w.Write(field);
            })]);
            // Two different rejection paths with the same public error class and HRESULT.
            bool bulk = width == 1172;
            byte[] tail = bulk ? [0, 6, 0x81, 0x20, 0, 0] : [0, 5, 4, 0, 0];
            var stream = new ScriptedStream([
                .. Indication(License), .. Active(1920, 1080), .. Tile(1920, 1080, false),
                .. Indication(Data(38, [2, 0, 0, 0, .. new byte[576]])),
                .. ChannelTests.Indication(1008, [0x50, 0, 3, 0, .. new byte[8]]),
                .. ChannelTests.Indication(1008, [0x11, 0x34, 0x12, .. "Microsoft::Windows::RDS::DisplayControl\0"u8]),
                .. caps, .. Indication(Control(6, new byte[6])), .. Active(width, height),
                .. Tile(width, height, false), .. Tile(width, height, true), .. Tile(4, 1, true), .. tail
            ]);
            var wire = new McsConnection(stream, User, Io)
                { Channels = new Dictionary<string, int> { ["drdynvc"] = 1008 } };
            var observer = new ConnectionDiagnostics(null, options);
            var (share, reader) = await SessionActivation.OpenAsync(wire, options, IPAddress.Loopback, default, observer);
            await using var session = new RdpSession(share, reader, observer, options);
            if (await session.ReadEventAsync() is not RdpBitmap || await session.ReadEventAsync() is not RdpLogonNotification ||
                await session.ReadEventAsync() is not RdpDisplayControlReady { MaximumPixels: 1073741824, MaximumMonitors: 16 })
                throw new Exception("Missing initial desktop or capabilities.");
            await session.RequestDesktopResizeAsync(width, height);
            if (await session.ReadEventAsync() is not RdpSessionDeactivated ||
                await session.ReadEventAsync() is not RdpSessionReactivated ||
                session.Info.Width != width || session.Info.Height != height ||
                session.Info.BitsPerPixel != 32 || session.Info.Monitors.Count != 1)
                throw new Exception("Unexpected resumed dimensions.");
            for (int i = 0; i < 3; ++i)
            {
                var tile = (RdpBitmap)await session.ReadEventAsync();
                if (tile.X != (i == 2 ? 0 : width - 4) || tile.Y != (i == 2 ? 0 : height - 1) ||
                    !tile.Bgra32.Span[..4].SequenceEqual(new byte[] { 33, 22, 11, 255 }))
                    throw new Exception("Wrong tile after reactivation.");
            }
            int count = stream.Sent.Count;
            await session.SendKeyAsync(0x1e, true);
            await session.SendKeyAsync(0x1e, false);
            await session.SendPointerAsync(width - 1, height - 1, RdpPointerAction.Move);
            McsTests.Check(session.IsActive && stream.Sent.Count == count + 3 && session.FailureReport == null,
                $"Classic resume {width}x{height} UDP option={udp}, raw, planar and input");

            try { await session.ReadEventAsync(); throw new Exception("Expected unsupported data."); }
            catch (RdpException e) when (e.Error == RdpError.Unsupported)
            {
                try { await session.SendKeyAsync(0x1e, true); throw new Exception("Input after failure."); }
                catch (ObjectDisposedException) { }
                McsTests.Check(e.FailureReport is { ReactivationCount: 1, SinceReactivationMs: >= 0,
                    Receive: "FastPath", FirstBitmapDecoded: true, ActiveGraphics: RdpGraphicsMode.Classic,
                    ReliableUdpEstablished: null, DisconnectReason: RdpDisconnectReason.ProtocolError } report &&
                    report == session.FailureReport && report.Width == width && report.Height == height &&
                    report.MessageType == (bulk ? 1 : 4) && report.ReliableUdpRequested == udp &&
                    report.FailureCode == (bulk ? RdpFailureCode.BulkCompression : RdpFailureCode.FastPathUpdate) &&
                    report.History.Any(item => item.Kind == RdpDiagnosticKind.Reactivated) == udp,
                    $"Classic first cause {width}x{height} preserved with trace={udp}");
            }
        }
    }
}
