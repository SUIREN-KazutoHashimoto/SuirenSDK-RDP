using System.Net;
using SuirenSDK.RDP;

internal static partial class SessionTests
{
    private const int User = 1010, Server = 1002, Io = 1007;
    private const uint ShareId = 0x000103ea;
    private static readonly byte[] License = Convert.FromHexString("80000000FF031000070000000200000004000000");

    internal static async Task RunAsync()
    {
        await ClassicResizeAsync();
        var options = new RdpClientOptions { Width = 1024, Height = 768 };
        // Server negotiates a different fixed desktop size; no client setting is echoed as fact.
        byte[] general = Convert.FromHexString("010018000100030000020000000000000000000000000000");
        byte[] bitmap = Convert.FromHexString("02001C00100001000100010020035802000000000100000001000000");
        byte[] input = [13, 0, 88, 0, 1, 0, .. new byte[82]];
        byte[] capabilities = [3, 0, 0, 0, .. general, .. bitmap, .. input];
        byte[] demand = Control(1, RdpWire.Build(w =>
        {
            w.Write(ShareId); w.U16(0); w.U16(capabilities.Length); w.Write(capabilities); w.Write(0u);
        }));
        byte[] sync = Data(31, [1, 0, 0, 0]);
        byte[] cooperate = Data(20, [4, 0, 0, 0, 0, 0, 0, 0]);
        byte[] grant = Data(20, [2, 0, 0xf2, 3, 0xea, 3, 0, 0]);
        byte[] font = Data(40, [0, 0, 0, 0, 3, 0, 4, 0]);
        byte[] plainLogon = Data(38, [2, 0, 0, 0, .. new byte[576]]);
        byte[] rectangle = Convert.FromHexString("03000400040005000200020010000000080000F8E0071F00FFFF");
        byte[] graphics = Data(2, [1, 0, 1, 0, .. rectangle]);
        byte[] sequence = [.. Indication(License), .. Indication(demand), .. Indication([.. sync, .. cooperate, .. grant, .. font, .. plainLogon, .. graphics])];
        var stream = new ScriptedStream(sequence);
        var mcs = new McsConnection(stream, User, Io);
        using var diagnostics = new StringWriter();
        var stages = new StageOutput(TextWriter.Null, diagnostics);
        var (share, reader) = await SessionActivation.OpenAsync(mcs, options, IPAddress.Loopback, default, stages);
        await using var session = new RdpSession(share, reader);
        McsTests.Check(session.Info is { Width: 800, Height: 600, BitsPerPixel: 16 } && stream.Sent.Count == 6,
            "Read negotiated desktop and wait for four server activation confirmations");
        VerifyConfirm(stream.Sent[1]);
        McsTests.Check(share.ChannelChunkSize == 1600,"Legacy SVC chunk size without VCChunkSize");
        async Task<ActiveShare> NegotiateChunk(uint limit)
        {
            byte[] vc = [4,0,0,0,..general,..bitmap,..input,20,0,12,0,0,0,0,0,..BitConverter.GetBytes(limit)];
            byte[] requested = Control(1, RdpWire.Build(w =>
            {
                w.Write(ShareId); w.U16(0); w.U16(vc.Length); w.Write(vc); w.Write(0u);
            }));
            var vcStream = new ScriptedStream([..Indication(License),..Indication(requested),
                ..Indication([..sync,..cooperate,..grant,..font])]);
            var (active,_) = await SessionActivation.OpenAsync(new(vcStream,User,Io),options,IPAddress.Loopback,default);
            if (limit > 1600 && vcStream.Sent[1].AsSpan().IndexOf(vc.AsSpan()[^12..]) < 0)
                throw new Exception("Missing client VCChunkSize.");
            return active;
        }
        McsTests.Check((await NegotiateChunk(16256)).ChannelChunkSize == 16256 &&
            (await NegotiateChunk(4096)).ChannelChunkSize == 4096,"Confirm Active includes the negotiated SVC limit");
        foreach (var badLimit in new uint[] { 0, 1599, 16257, uint.MaxValue })
        {
            try { await NegotiateChunk(badLimit); throw new Exception("Invalid SVC limit accepted."); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true,"Virtual channel chunk bounds remain enforced");
        var remoteOptions = options with { RemoteAppAlias = "editor" };
        byte[] railCaps = [5,0,0,0,..general,..bitmap,..input,23,0,8,0,1,0,0,0,24,0,11,0,1,0,0,0,0,0,0];
        byte[] railDemand = Control(1, RdpWire.Build(w =>
        {
            w.Write(ShareId); w.U16(0); w.U16(railCaps.Length); w.Write(railCaps); w.Write(0u);
        }));
        var railStream = new ScriptedStream([..Indication(License),..Indication(railDemand),
            ..Indication([..sync,..cooperate,..grant,..font])]);
        await SessionActivation.OpenAsync(new(railStream,User,Io), remoteOptions, IPAddress.Loopback,default);
        McsTests.Check(railStream.Sent[0].AsSpan().IndexOf(Convert.FromHexString("51810000")) >= 0 &&
            railStream.Sent[1].AsSpan().EndsWith(railCaps.AsSpan()[^19..]),
            "RemoteApp requests INFO_RAIL and confirms RAIL and window capabilities");
        try
        {
            await SessionActivation.OpenAsync(new(new ScriptedStream(sequence),User,Io),remoteOptions,IPAddress.Loopback,default);
            throw new Exception("RemoteApp activated without capabilities.");
        }
        catch (RdpUnsupportedException) { McsTests.Check(true,"RemoteApp cannot silently activate a desktop session"); }
        byte[] richBitmap = (byte[])bitmap.Clone();
        richBitmap[4] = 24;
        byte[] richCaps = [5, 0, 0, 0, .. general, .. richBitmap, .. input,
            3, 0, 88, 0, .. new byte[84], 26, 0, 8, 0, 0, 0, 32, 0];
        byte[] richDemand = Control(1, RdpWire.Build(w =>
        {
            w.Write(ShareId); w.U16(0); w.U16(richCaps.Length); w.Write(richCaps); w.Write(0u);
        }));
        byte[] slowOrder = Data(2, [0, 0, 0, 0, 1, 0, 0, 0, .. GraphicsTests.Red]);
        var richStream = new ScriptedStream([.. Indication(License), .. Indication(richDemand),
            .. Indication([.. sync, .. cooperate, .. grant, .. font, .. slowOrder])]);
        var richMcs = new McsConnection(richStream, User, Io);
        var (rich, richReader) = await SessionActivation.OpenAsync(richMcs,
            options with { EnableMultifragmentUpdates = true, EnableDrawingOrders = true, BitsPerPixel = 24 },
            IPAddress.Loopback, default);
        await using (var richSession = new RdpSession(rich, richReader))
        {
            var fill = (RdpBitmap)await richSession.ReadEventAsync();
            McsTests.Check(rich.Info is { DrawingOrdersEnabled: true, MaxFastPathUpdateBytes: FastPathFragments.Limit } &&
                richStream.Sent[1].AsSpan().IndexOf(new byte[] { 26, 0, 8, 0, 0, 0, 64, 0 }) >= 0 &&
                fill.Bgra32.Span[2] == 255, "Graphics capability negotiation and slow-path drawing");
        }
        byte[] monitorPdu = Data(55, RdpWire.Build(w =>
        {
            foreach (int field in new[] { 2, 0, 0, 399, 599, 1, -400, 0, -1, 599, 0 }) w.Write(field);
        }));
        var monitorStream = new ScriptedStream([.. Indication(License), .. Indication(demand),
            .. Indication([.. sync, .. monitorPdu, .. cooperate, .. grant, .. font, .. monitorPdu])]);
        var monitorOptions = options with { EnableDisplayControl = true };
        var (monitored, monitorReader) = await SessionActivation.OpenAsync(new(monitorStream, User, Io),
            monitorOptions, IPAddress.Loopback, default);
        await using (var monitorSession = new RdpSession(monitored, monitorReader, options: monitorOptions))
        {
            McsTests.Check(monitorSession.Info.Monitors.Count == 2 &&
                await monitorSession.ReadEventAsync() is RdpMonitorLayoutChanged { Monitors.Count: 2 },
                "Server monitor layout is accepted during and after activation");
        }
        static byte[] ZeroSource(byte[] pdu)
        {
            var copy = pdu.ToArray();
            copy[4] = copy[5] = 0;
            return copy;
        }
        var layoutFromWindows = ZeroSource(monitorPdu);
        byte[] grantVariant = Data(20,[2,0,0,0,0,0,0,0]);
        byte[] fontVariant = Data(40,[1,0,2,0,0,0,0,0]);
        var automatic = new ScriptedStream([..Indication(License),..Indication([..demand,..layoutFromWindows]),
            ..Indication([..sync,..cooperate,..grantVariant,..fontVariant,..layoutFromWindows,..graphics])]);
        using var activationLog = new StringWriter();
        var (autoShare, autoReader) = await SessionActivation.OpenAsync(new(automatic,User,Io),monitorOptions,
            IPAddress.Loopback,default,new StageOutput(TextWriter.Null,activationLog));
        await using (var automaticSession = new RdpSession(autoShare,autoReader,options:monitorOptions))
        {
            McsTests.Check(automaticSession.Info.Monitors.Count==2 &&
                activationLog.ToString().Contains("MonitorLayoutReceived") && activationLog.ToString().Contains("FontMapReceived") &&
                await automaticSession.ReadEventAsync() is RdpMonitorLayoutChanged && await automaticSession.ReadEventAsync() is RdpBitmap,
                "Zero-source layout after Demand Active, ignored control fields and first Classic bitmap");
        }
        async Task RejectActivation(byte[] pdus, string detail)
        {
            var invalid = new ScriptedStream([..Indication(License),..Indication(demand),..Indication(pdus)]);
            try
            {
                await SessionActivation.OpenAsync(new(invalid,User,Io),monitorOptions,IPAddress.Loopback,default);
                throw new Exception("Expected invalid activation.");
            }
            catch (InvalidDataException error)
            {
                McsTests.Check(RdpClient.Classify(error)==RdpError.InvalidMessage &&
                    RdpClient.SafeDetail(error)==detail, "Safe activation diagnostics " + detail);
            }
        }
        var foreign = layoutFromWindows.ToArray();
        foreign[6]^=1;
        await RejectActivation(foreign,"Activation=Synchronize Check=ShareHeader PduType=55.");
        await RejectActivation(ZeroSource(sync),"Activation=Synchronize Check=ShareHeader PduType=31.");
        await RejectActivation([..sync,..cooperate,..cooperate],"Activation=GrantedControl Check=GrantedControl PduType=20.");
        await RejectActivation([..sync,..cooperate,..grant,..Data(40,new byte[7])],"Activation=FontMap Check=FontMap PduType=40.");
        await RejectActivation(ZeroSource(Data(55,[1,0,0,0])),"Activation=Synchronize Check=MonitorLayout PduType=55.");
        await RejectActivation([..layoutFromWindows,..layoutFromWindows],"Activation=Synchronize Check=Sequence PduType=55.");
        try { share.ReadData(ZeroSource(Data(47,[3,0,0,0]))); throw new Exception("Missing disconnect."); }
        catch(RdpException e) { McsTests.Check(e.ServerErrorInfo==3 && e.Error==RdpError.Disconnected,
            "Zero-source server error preserves disconnect reason"); }
        McsTests.Check(RdpClient.SafeDetail(new InvalidDataException("private"))==null,
            "No arbitrary exception messages in activation diagnostics");
        byte[] off = Control(6, [0, 0, 0, 0, 0, 0]);
        byte[] resumedDemand = (byte[])demand.Clone();
        resumedDemand[resumedDemand.AsSpan().IndexOf(bitmap) + 12] = 0x40;
        var resumeStream = new ScriptedStream([.. Indication([.. off, .. resumedDemand, .. sync, .. cooperate,
            .. grant, .. font, .. graphics, .. Data(47, [3, 0, 0, 0])])]);
        var resumedWire = new McsConnection(resumeStream, User, Io);
        await using (var re = new RdpSession(share with { Mcs = resumedWire }, new(resumedWire)))
        {
            await re.SendKeyAsync(0x1e, true);
            McsTests.Check(await re.ReadEventAsync() is RdpSessionDeactivated && !re.IsActive && !re.IsClosed,
                "Deactivate All pauses the desktop without closing TLS");
            try { await re.SendKeyAsync(0x1e, true); throw new Exception("Inactive input."); }
            catch (InvalidOperationException) { McsTests.Check(resumeStream.Sent.Count == 1, "No input while inactive"); }
            McsTests.Check(await re.ReadEventAsync() is RdpSessionReactivated { Info.Width: 832 } &&
                re.IsActive && resumeStream.Sent.Count == 6 && await re.ReadEventAsync() is RdpBitmap,
                "Resume with Confirm Active, no repeat Client Info, and new desktop bounds");
            await re.SendKeyAsync(0x1e, true);
            McsTests.Check(resumeStream.Sent[^1].AsSpan()[^6..].SequenceEqual(Convert.FromHexString("00001E000000")),
                "Pressed key state cleared at reactivation");
            try { await re.ReadEventAsync(); throw new Exception("Unexpected session continuation."); }
            catch (RdpException e) when (e.Error == RdpError.Disconnected && e.ServerErrorInfo == 3)
            { McsTests.Check(re.IsClosed && !re.IsActive && await re.Completion == new RdpTermination(RdpDisconnectReason.IdleTimeout, 3),
                "Disconnect preserves numeric server error and idle reason"); }
        }
        await ClipboardStreamTests.ReactivationAsync(Indication([.. off, .. resumedDemand, .. sync, .. cooperate,
            .. grant, .. font, .. graphics])).WaitAsync(TimeSpan.FromSeconds(15));
        var loss = new McsConnection(new ScriptedStream(Indication(off)), User, Io);
        await using (var re = new RdpSession(share with { Mcs = loss }, new(loss), host: "example.invalid"))
        {
            var cancelled = new CancellationToken(canceled: true);
            var placeholder = new NetworkCredential("synthetic", "");
            try { await re.ReconnectAsync(placeholder, options, cancellationToken: cancelled); throw new Exception("Duplicate connection."); }
            catch (InvalidOperationException) { McsTests.Check(true, "Reconnect rejects an open session"); }
            await re.ReadEventAsync();
            try { await re.ReadEventAsync(); throw new Exception("Truncated activation accepted."); }
            catch (RdpException e) when (e.Error == RdpError.Disconnected)
            { McsTests.Check(re.IsClosed && e.ServerErrorInfo is null && (await re.Completion).Reason == RdpDisconnectReason.TransportLost, "Transport loss during activation has no server status"); }
            try { await re.ReconnectAsync(placeholder, options, cancellationToken: cancelled); throw new Exception("Retry started."); }
            catch (OperationCanceledException) { McsTests.Check(true, "Cancelled reconnect exits before TCP"); }
        }
        try { await session.SendWheelAsync(0, 0, 120, true); throw new Exception("Unexpected horizontal wheel."); }
        catch (RdpException e) when (e.Error == RdpError.Unsupported) { }
        try { await session.SendTextAsync("A"); throw new Exception("Unexpected Unicode."); }
        catch (RdpException e) when (e.Error == RdpError.Unsupported)
        { McsTests.Check(stream.Sent.Count == 6, "Unsupported input stays local"); }
        var withInput = (byte[])demand.Clone();
        int inputOffset = withInput.AsSpan().IndexOf(input);
        withInput[inputOffset + 4] = 0x15;
        withInput[inputOffset + 5] = 1;
        var keys = new ScriptedStream([.. Indication(License), .. Indication(withInput),
            .. Indication([.. sync, .. cooperate, .. grant, .. font])]);
        var (keyboard, keyReader) = await SessionActivation.OpenAsync(new(keys, User, Io),
            options with { KeyboardLayout = 0x0411 }, IPAddress.Loopback, default);
        await using (var target = new RdpSession(keyboard, keyReader))
        {
            McsTests.Check(target.Info is { SupportsUnicodeInput: true, SupportsHorizontalWheel: true, SupportsExtendedMouse: true } &&
                keys.Sent[1].AsSpan().IndexOf(Convert.FromHexString("0D00580015010000110400000700000002000000")) >= 0,
                "Confirm Active uses JIS type and supported input flags");
            foreach (string invalid in new[] { "", "\ud800", "a\0", "\udc00", new string('x', 65) })
            {
                try { await target.SendTextAsync(invalid); throw new Exception("Unexpected invalid text."); }
                catch (ArgumentException) { }
            }
            foreach (int delta in new[] { -257, 0, 256 })
            {
                try { await target.SendWheelAsync(1, 1, delta); throw new Exception("Invalid wheel delta."); }
                catch (ArgumentOutOfRangeException) { }
            }
            McsTests.Check(keys.Sent.Count == 6, "Reject invalid text and wheel deltas before sending");
            await target.SendWheelAsync(3, 5, -120);
            await target.SendWheelAsync(6, 7, 120, true);
            McsTests.Check(keys.Sent[6].AsSpan()[^8..].SequenceEqual(Convert.FromHexString("0180880303000500")) &&
                keys.Sent[7].AsSpan()[^8..].SequenceEqual(Convert.FromHexString("0180780406000700")),
                "Signed vertical and horizontal wheel deltas and coordinates");
            await target.SendTextAsync("あ😀");
            var text = new PacketReader(keys.Sent[8].AsMemory(32));
            text.Expect([6, 0, 0, 0]);
            foreach (char c in "あ😀")
            {
                foreach (var flags in new[] { 0, 0x8000 })
                    if (text.U32() != 0 || text.U16() != 5 || text.U16() != flags || text.U16() != c || text.U16() != 0)
                        throw new Exception("Incorrect Unicode input sequence.");
            }
            text.End();
            McsTests.Check(true, "Committed Japanese text and surrogate pair transitions in one PDU");
            await target.SendPauseAsync();
            McsTests.Check(keys.Sent[9].AsSpan(32).SequenceEqual(Convert.FromHexString(
                "0400000000000000040000021D000000000000000400000045000000" +
                "00000000040000C21D00000000000000040000C045000000")), "Pause uses extended E1 sequence");
        }
        foreach (var (requested, selected) in new[] { (24, 24), (32, 32), (32, 16) })
        {
            var offer = (byte[])demand.Clone();
            offer[offer.AsSpan().IndexOf(bitmap) + 4] = (byte)selected;
            var color = new ScriptedStream([.. Indication(License), .. Indication(offer),
                .. Indication([.. sync, .. cooperate, .. grant, .. font])]);
            var (negotiated, _) = await SessionActivation.OpenAsync(new(color, User, Io),
                options with { BitsPerPixel = requested, ReceivePointerUpdates = true }, IPAddress.Loopback, default);
            var confirm = color.Sent[1];
            int bitmapStart = confirm.AsSpan().IndexOf(Convert.FromHexString("02001C00"));
            McsTests.Check(negotiated.Info.BitsPerPixel == selected && bitmapStart >= 0 && confirm[bitmapStart + 4] == selected &&
                confirm[bitmapStart + 23] == (selected == 32 ? 8 : 0) &&
                confirm.AsSpan().IndexOf(Convert.FromHexString("0800080001001400")) >= 0,
                $"Confirm {selected} bpp from {requested} bpp request with color pointer cache");
        }
        try { await session.RequestRefreshAsync(); throw new Exception("Sent unsupported Refresh Rect."); }
        catch (RdpException e) when (e.Error == RdpError.Unsupported)
        { McsTests.Check(stream.Sent.Count == 6, "No Refresh Rect without server support"); }

        byte[] refreshDemand = (byte[])demand.Clone();
        int flag = refreshDemand.AsSpan().IndexOf(general) + 22;
        refreshDemand[flag] = 1;
        var screen = new ScriptedStream([.. Indication(License), .. Indication(refreshDemand),
            .. Indication([.. sync, .. cooperate, .. grant, .. font, .. graphics, .. graphics])]);
        var desktop = new McsConnection(screen, User, Io);
        var (active, reads) = await SessionActivation.OpenAsync(desktop, options, IPAddress.Loopback, default);
        using var events = new StringWriter();
        await using (var viewer = new RdpSession(active, reads, new StageOutput(TextWriter.Null, events)))
        {
            try { await viewer.SynchronizeKeyboardAsync((RdpToggleKeys)16); throw new Exception("Invalid toggle flags."); }
            catch (ArgumentOutOfRangeException) { }
            await viewer.SynchronizeKeyboardAsync(RdpToggleKeys.NumLock | RdpToggleKeys.CapsLock);
            await viewer.RequestRefreshAsync();
            McsTests.Check(screen.Sent.Count == 8 && screen.Sent[6][28] == 28 &&
                screen.Sent[6].AsSpan(32).SequenceEqual(Convert.FromHexString("01000000000000000000000006000000")),
                "Slow-path synchronization contains toggle flags and no keypress");
            McsTests.Check(viewer.Info.SupportsRefreshRect && screen.Sent[7][28] == 33 &&
                screen.Sent[7].AsSpan(32).SequenceEqual(Convert.FromHexString("01000000000000001F035702")),
                "Refresh Rect uses the inclusive bounds of the negotiated 800 by 600 desktop");
            await viewer.ReadEventAsync();
            await viewer.ReadEventAsync();
            McsTests.Check(events.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split(' ')[^1]).SequenceEqual(["FirstSessionData", "FirstBitmapPdu"]),
                "First data and bitmap diagnostics fire once for multiple updates");
        }
        McsTests.Check(await session.ReadEventAsync() is RdpLogonNotification,
            "Only a received logon notification confirms Windows logon");
        var update = (RdpBitmap)await session.ReadEventAsync();
        McsTests.Check(update is { X: 3, Y: 4, Width: 2, Height: 2 } && update.Bgra32.Span.SequenceEqual(
            Convert.FromHexString("FF0000FFFFFFFFFF0000FFFF00FF00FF")), "Coalesced PDUs, bottom-up RGB565 to owned BGRA32");
        await session.SendKeyAsync(0x1c, true, extended: true);
        await session.SendKeyAsync(0x1c, false, extended: true);
        await session.SendPointerAsync(22, 33, RdpPointerAction.Move);
        await session.SendPointerAsync(22, 33, RdpPointerAction.LeftDown);
        await session.SendPointerAsync(22, 33, RdpPointerAction.LeftUp);
        string[] expected = ["040000011C000000", "040000C11C000000", "0180000816002100", "0180009016002100", "0180001016002100"];
        McsTests.Check(expected.Select((hex, i) => stream.Sent[6 + i].AsSpan()[^8..].SequenceEqual(Convert.FromHexString(hex))).All(x => x),
            "Ordered extended key transitions, pointer motion and button transitions");
        try { await session.SendPointerAsync(800, 0, RdpPointerAction.Move); throw new Exception("Invalid coordinate."); }
        catch (ArgumentOutOfRangeException) { }
        await session.DisconnectAsync(); await session.DisconnectAsync();
        McsTests.Check(stream.Sent.Count == 12 && stream.Sent[^1].SequenceEqual(McsTests.Frame([0x21, 0x80])),
            "Out-of-range input is local and disconnect is idempotent");

        var premature = new McsConnection(new ScriptedStream([.. Indication(License), .. Indication(demand), .. Indication(font)]), User, Io);
        try { await SessionActivation.OpenAsync(premature, options, IPAddress.Loopback, default); throw new Exception("Premature activation."); }
        catch (InvalidDataException) { McsTests.Check(true, "Font Map alone cannot activate a session"); }
        var licensing = new McsConnection(new ScriptedStream(Indication([0x80, 0, 0, 0, 1])), User, Io);
        try { await SessionActivation.OpenAsync(licensing, options, IPAddress.Loopback, default); throw new Exception("License bypass."); }
        catch (NotSupportedException) { McsTests.Check(true, "Unsupported licensing exchange stops activation"); }
        try { RdpSession.ReadLogon(new PacketReader(new byte[] { 2, 0, 0, 0 })); throw new Exception("Truncated logon."); }
        catch (InvalidDataException) { McsTests.Check(true, "Malformed logon notification cannot confirm logon"); }
        var probeStream = new ScriptedStream([.. Indication(graphics), .. Indication(plainLogon)]);
        var probeMcs = new McsConnection(probeStream, User, Io);
        await using var probeSession = new RdpSession(share with { Mcs = probeMcs }, new ShareReader(probeMcs));
        using var report = new StringWriter();
        int result = await SessionProbe.ObserveAsync(probeSession, TimeSpan.FromSeconds(5), report, TextWriter.Null, default, stages);
        McsTests.Check(result == 0 && report.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .SequenceEqual(new[] { "First bitmap received.", "Server logon notification received." }) && probeStream.Sent.Count == 0,
            "Default CLI probe observes both server events and sends no input");
        McsTests.Check(diagnostics.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split(' ')[^1]).SequenceEqual(["ClientInfoSent", "LicenseAccepted", "CapabilitiesReceived",
                "FastPathOutputAdvertised", "ActivationRequestsSent", "ServerSynchronized", "ControlCooperated",
                "ControlGranted", "FontMapReceived", "FirstBitmap", "LogonNotification"]), "Debug log distinguishes activation, bitmap and logon without event data");
        try
        {
            await SessionProbe.MonitorAsync(probeSession, TimeSpan.FromSeconds(3), report, default);
            throw new Exception("Premature EOF accepted during observation.");
        }
        catch (RdpException ex) when (ex.Error == RdpError.Disconnected)
        {
            McsTests.Check(!report.ToString().Contains("Observation ended"), "CLI observation rejects premature disconnect");
        }
        byte[] sndFormats = [7, 0, 38, 0, .. new byte[14], 1, 0, 0, 8, 0, 0,
            .. Convert.FromHexString("0100020080BB000000EE0200040010000000")];
        var audioWire = new ScriptedStream([.. Indication(plainLogon), .. Indication(graphics),
            .. ChannelTests.Indication(1008, sndFormats),
            .. ChannelTests.Indication(1008, [13, 0, 16, 0, 0, 0, 0, 0, 5, 0, 0, 0, .. new byte[8]])]);
        var audioMcs = new McsConnection(audioWire, User, Io) { Channels = new Dictionary<string, int> { ["rdpsnd"] = 1008 } };
        await using (var audioSession = new RdpSession(share with { Mcs = audioMcs }, new(audioMcs),
            options: options with { EnableAudioOutput = true }))
        {
            using var audioReport = new StringWriter();
            int code = await SessionProbe.ObserveAsync(audioSession, TimeSpan.FromSeconds(3), audioReport, TextWriter.Null,
                default, checkAudio: true);
            McsTests.Check(code == 0 && audioReport.ToString().Contains("PCM received 48000 Hz") &&
                audioWire.Sent.Count == 3 && audioWire.Sent[^1][^2] == 5, "CLI audio check requires PCM and emits wave confirmation");
        }
        // Same sequence as a Windows desktop: MCS logon notification followed by fast-path graphics.
        byte[] start = [.. Indication(License), .. Indication(demand), .. Indication([.. sync, .. cooperate, .. grant])];
        byte[] pixels = [1, 0, 1, 0, .. rectangle];
        byte[] single = [0, 35, 1, 30, 0, .. pixels];
        var mixed = new McsConnection(new ScriptedStream([.. start, .. Indication([.. font, .. plainLogon]),
            .. single, .. Indication(graphics)]), User, Io);
        var (mixedShare, mixedReader) = await SessionActivation.OpenAsync(mixed, options, IPAddress.Loopback, default);
        using var trace = new StringWriter();
        await using (var viewer = new RdpSession(mixedShare, mixedReader, new StageOutput(TextWriter.Null, trace)))
        {
            McsTests.Check(await viewer.ReadEventAsync() is RdpLogonNotification &&
                await viewer.ReadEventAsync() is RdpBitmap fast && fast.Bgra32.Span.SequenceEqual(update.Bgra32.Span) &&
                await viewer.ReadEventAsync() is RdpBitmap slow && slow.Bgra32.Span.SequenceEqual(update.Bgra32.Span),
                "Fast-path bitmap between coalesced logon and slow-path repaint");
            McsTests.Check(trace.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split(' ')[^1]).SequenceEqual(["FirstSessionData", "FirstFastPathPdu", "FirstBitmapPdu"]),
                "Fast-path and bitmap milestones are distinct and fire once");
        }

        // A 15-bit length, several updates, and an early PDU before Font Map.
        byte[] batch = RdpWire.Build(w =>
        {
            w.Write(new byte[] { 3, 0, 0, 8, 4, 0, 1, 0, 2, 0, 6, 0, 0 });
            for (int i = 0; i < 9; i++)
            {
                w.Write(new byte[] { 0x81, 0 }); w.U16(pixels.Length); w.Write(pixels);
            }
        });
        int length = batch.Length + 3;
        var early = new McsConnection(new ScriptedStream([.. start, 0, (byte)(0x80 | (length >> 8)), (byte)length, .. batch,
            .. Indication([.. font, .. plainLogon])]), User, Io);
        var (earlyShare, earlyReader) = await SessionActivation.OpenAsync(early, options, IPAddress.Loopback, default);
        await using (var viewer = new RdpSession(earlyShare, earlyReader))
        {
            for (int i = 0; i < 9; i++)
                if (await viewer.ReadEventAsync() is not RdpBitmap { X: 3, Y: 4 }) throw new Exception("Lost rectangle.");
            McsTests.Check(await viewer.ReadEventAsync() is RdpLogonNotification,
                "Fast-path long frame preserves early batched updates, skips pointer and sync, then drains MCS");
        }
        var excess = new McsConnection(new ScriptedStream([.. start, .. Enumerable.Repeat(single, 33).SelectMany(b => b),
            .. Indication(font)]), User, Io);
        try { await SessionActivation.OpenAsync(excess, options, IPAddress.Loopback, default); throw new Exception("No early frame limit."); }
        catch (InvalidDataException) { McsTests.Check(true, "Fast-path frames awaiting Font Map are bounded"); }
        try { await RdpWire.ReadAsync(new ScriptedStream(single), default); throw new Exception("Early graphics accepted."); }
        catch (InvalidDataException) { McsTests.Check(true, "No fast-path frame accepted during MCS setup"); }
        await FastPathTestsAsync(share, single);
        CompressionTests();
    }

    private static readonly byte[] FastTile = Convert.FromHexString(
        "008021011B000100010000000000C700C700C800C800100001040500F3409C00F8");

    private static async Task FastPathTestsAsync(ActiveShare share, byte[] single)
    {
        var mcs = new McsConnection(new ScriptedStream(FastTile), User, Io);
        await using (var viewer = new RdpSession(share with { Mcs = mcs }, new(mcs)))
        {
            var tile = (RdpBitmap)await viewer.ReadEventAsync();
            McsTests.Check(tile is { Width: 200, Height: 200 } &&
                tile.Bgra32.Span[^4..].SequenceEqual(new byte[] { 0, 0, 255, 255 }),
                "Fast-path RLE with two-byte length encoding of a small frame");
        }

        async Task Reject(byte[] frame, RdpError expected)
        {
            var wire = new McsConnection(new ScriptedStream(frame), User, Io);
            await using var viewer = new RdpSession(share with { Mcs = wire }, new(wire));
            try { await viewer.ReadEventAsync(); throw new Exception("Unexpected frame accepted."); }
            catch (RdpException e) when (e.Error == expected)
            {
                if (frame.AsSpan().SequenceEqual(new byte[]{0,5,1,8,0}))
                    McsTests.Check(e.Message.EndsWith("Receive=FastPath Check=FastPathLength Type=1."),"Fast-path diagnostics identify the failing check and type");
            }
        }
        await Reject([0, 4], RdpError.InvalidMessage);
        await Reject([0, 0x80, 5], RdpError.InvalidMessage);
        await Reject([0, 0x80], RdpError.Disconnected);
        await Reject(single[..^1], RdpError.Disconnected);
        await Reject([0, 5, 1, 8, 0], RdpError.InvalidMessage);
        await Reject([0, 7, 1, 2, 0, 3, 0], RdpError.InvalidMessage);
        await Reject([0x80, 5, 3, 0, 0], RdpError.InvalidMessage);
        await Reject([0, 5, 0x41, 0, 0], RdpError.InvalidMessage);
        McsTests.Check(true, "Fast-path invalid lengths, truncation, type and security flags fail closed");
        await Reject([0, 6, 0x81, 0x20, 0, 0], RdpError.Unsupported);
        await Reject([0, 5, 0x21, 0, 0], RdpError.Unsupported);
        await Reject([0, 5, 4, 0, 0], RdpError.Unsupported);
        McsTests.Check(true, "Fast-path rejects unnegotiated bulk compression, fragmentation and surface commands");
    }

    // Optional Windows-only test. No network, real desktop data, or credentials.
    internal static async Task ViewerSmokeAsync()
    {
        await ViewerSmokeAsync(false);
        await ViewerSmokeAsync(true);
    }

    private static async Task ViewerSmokeAsync(bool fitWindow)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var stream = new DelayedScreen(FastTile);
        var mcs = new McsConnection(stream, User, Io);
        var info = new RdpSessionInfo(200, 200, 16) { SupportsRefreshRect = true };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var output = new PaintObserver(stop);
        var stages = new StageOutput(TextWriter.Null, output);
        await using var session = new RdpSession(new(mcs, ShareId, Server, info), new(mcs), stages);
        try
        {
            await Task.Factory.StartNew(() => new DesktopWindow(session, stages, fitWindow: fitWindow).Run(stop.Token),
                stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        var log = output.ToString();
        Console.Write(log);
        McsTests.Check(stream.Refreshes == 2 && log.Contains("FirstBitmapDelayed") &&
            log.Contains("RefreshRetried") && log.Contains("FirstFastPathPdu") && log.Contains("FirstBitmapPdu") &&
            log.Contains("FirstPaint") && !log.Contains("LogonNotification"),
            $"Windows viewer paints a fast-path bitmap after one retry without implying logon, fit={fitWindow}");
    }

    private sealed class PaintObserver(CancellationTokenSource stop) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.EndsWith(" FirstPaint", StringComparison.Ordinal) == true) stop.Cancel();
        }
    }

    private sealed class DelayedScreen(byte[] frame) : MemoryStream(frame)
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Refreshes { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await released.Task.WaitAsync(token);
            if (Position == Length) await Task.Delay(Timeout.Infinite, token);
            return await base.ReadAsync(buffer, token);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (data.Length == 44 && data.Span[28] == 33 && ++Refreshes == 2) released.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static void VerifyConfirm(byte[] frame)
    {
        var r = new PacketReader(frame.AsMemory(7));
        r.Expect([0x64]); r.Big16(); r.Big16(); r.Byte();
        var p = new PacketReader(r.Take(r.PerLength()));
        r.End(); p.U16(); p.Expect([0x13, 0]); p.U16(); p.U32(); p.U16();
        int name = p.U16(), len = p.U16();
        p.Take(name);
        var caps = new PacketReader(p.Take(len));
        p.End();
        int count = caps.U16(); caps.U16();
        var types = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int type = caps.U16();
            types.Add(type);
            var cap = new PacketReader(caps.Take(caps.U16() - 4));
            if (type == 1)
            {
                cap.Take(10);
                McsTests.Check(cap.U16() == 0x0405, "Confirm Active advertises fast-path output and long credentials");
            }
        }
        caps.End();
        McsTests.Check(types.SequenceEqual(new[] { 1, 2, 3, 4, 8, 13, 15, 16, 17, 20, 12 }), "Confirm Active capability lengths and count");
    }

    private static int[] DecodeRuns(PacketReader input, int width, int height)
    {
        var result = new int[width * height];
        InterleavedRle.Decode(input, width, height, 16, (y, row) => row.CopyTo(result.AsSpan(y * width)));
        return result;
    }

    private static void CompressionTests()
    {
        int[] pixels = DecodeRuns(new PacketReader(Convert.FromHexString("0183FFFF000000F804")), 4, 2);
        McsTests.Check(pixels.SequenceEqual(new int[] { 0, 65535, 0, 0xf800, 0, 65535, 0, 0xf800 }), "RLE literal and previous scanline");
        pixels = DecodeRuns(new PacketReader(Convert.FromHexString("01030103")), 4, 2);
        McsTests.Check(pixels.SequenceEqual(new int[] { 0, 65535, 0, 0, 0, 0, 0, 0 }), "Consecutive background runs on first and subsequent rows");
        pixels = DecodeRuns(new PacketReader(Convert.FromHexString("D003E00705E200F81F00")), 8, 1);
        McsTests.Check(pixels.SequenceEqual(new int[] { 0x7e0, 0, 0x7e0, 0, 0xf800, 31, 0xf800, 31 }), "RLE set-foreground mask and dithered pairs");
        pixels = DecodeRuns(new PacketReader(Convert.FromHexString("F302001F00F9FD FE".Replace(" ", ""))), 12, 1);
        McsTests.Check(pixels[0] == 31 && pixels[2] == 65535 && pixels[4] == 0 && pixels[^2] == 65535, "Extended runs, special mask and colors");
        byte[] compressed = Convert.FromHexString("0100030004000600040004000100100001000B000000030004000800641F00");
        var bitmap = BitmapUpdate.Decode(new PacketReader(compressed), new(800, 600, 16))[0];
        McsTests.Check(bitmap.Width == 4 && bitmap.Bgra32.Span[..4].SequenceEqual(new byte[] {255,0,0,255}),
            "Compressed rectangle with compression header");
        foreach (string hex in new[] { "03", "05", "F50000", "6400", "F00000" })
        {
            try { DecodeRuns(new PacketReader(Convert.FromHexString(hex)), 4, 1); throw new Exception("Invalid bitmap."); }
            catch (InvalidDataException) { }
        }
        McsTests.Check(true, "RLE rejects incomplete, oversized and unsupported runs");
    }

    private static byte[] Indication(byte[] data) => McsTests.Frame(RdpWire.Build(w =>
    {
        w.Write((byte)0x68); w.Big16(1); w.Big16(Io); w.Write((byte)0x70); w.PerLength(data.Length); w.Write(data);
    }));
    private static byte[] Control(int kind, byte[] body) => RdpWire.Build(w =>
    {
        w.U16(body.Length + 6); w.U16(0x10 | kind); w.U16(Server); w.Write(body);
    });
    private static byte[] Data(byte kind, byte[] body) => Control(7, RdpWire.Build(w =>
    {
        w.Write(ShareId); w.U16(0); w.U16(body.Length + 18); w.Write(kind); w.Write((byte)0); w.U16(0); w.Write(body);
    }));
}
