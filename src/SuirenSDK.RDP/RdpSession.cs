using System.Net;
using System.Security.Authentication;

namespace SuirenSDK.RDP;

public static partial class RdpClient
{
    public static Task<RdpSession> ConnectAsync(string host, NetworkCredential credential, RdpClientOptions options,
        int port = 3389, IProgress<RdpStage>? progress = null, CancellationToken cancellationToken = default) =>
        OpenAsync(host, credential, options, port, progress, async (mcs, address, token, diagnostics) =>
        {
            var (share, reader) = await SessionActivation.OpenAsync(mcs, options, address, token, diagnostics, credential.UserName).ConfigureAwait(false);
            diagnostics.Report(RdpStage.SessionActive);
            return new RdpSession(share, reader, diagnostics, options, host, port);
        }, cancellationToken);
}

[Flags]
public enum RdpToggleKeys { None = 0, ScrollLock = 1, NumLock = 2, CapsLock = 4, KanaLock = 8 }

public enum RdpPointerAction { Move, LeftDown, LeftUp, RightDown, RightUp, MiddleDown, MiddleUp, X1Down, X1Up, X2Down, X2Up }

public sealed partial class RdpSession : IAsyncDisposable
{
    private volatile ActiveShare share;
    private readonly ShareReader reader;
    private readonly ConnectionDiagnostics diagnostics;
    private IProgress<RdpStage> progress => diagnostics;
    public Guid CorrelationId => diagnostics.CorrelationId;
    public RdpFailureReport? FailureReport => diagnostics.Failure;
    public IReadOnlyList<RdpDiagnosticEvent> GetDiagnosticHistory() => diagnostics.Snapshot();
    private bool receivedData, receivedBitmap, receivedFastPath;
    private PacketReader? fastUpdates;
    private PointerUpdates? pointers;
    private readonly HashSet<int> pressedKeys = [];
    private readonly Queue<RdpEvent> pending = new();
    private readonly SemaphoreSlim readGate = new(1), writeGate = new(1);
    private readonly object closeLock = new();
    private Task? closing;
    private int closed;
    public RdpSessionInfo Info => share.Info;
    public RdpConnectionSecurity Security => share.Mcs.Security ??
        throw new InvalidOperationException("Transport security information unavailable.");

    internal RdpSession(ActiveShare share, ShareReader reader, IProgress<RdpStage>? progress = null,
        RdpClientOptions? options = null, string? host = null, int port = 3389)
    {
        // Never retain credential or certificate decision callbacks in a live session.
        this.options = options is null ? new RdpClientOptions { BitsPerPixel = share.Info.BitsPerPixel,
            ReceivePointerUpdates = share.Info.ReceivePointerUpdates } :
            options.ForSession();
        if (this.options.RemoteAppAlias is { } alias) remoteProgram = new(alias);
        if (options?.Devices is { } selected)
        {
            if (selected.Static) devices = new(selected, options.Validate());
            if (selected.Dynamic) deviceDynamic = new(selected);
        }
        clipboard = new(this.options);
        display = new(this.options.EnableDisplayControl);
        if (this.options.ApplicationChannels is { } registry) applications = new(registry);
        if (this.options.EnableTouchInput) touch = new();
        if (this.options.EnableGraphicsPipeline) graphicsChannel = new(this.options.GraphicsMode);
        if (this.options.EnableAudioInput) inputAudio = new();
        if (this.options.EnableAudioOutput) outputAudio = new();
        gatewayClientHash = options?.Gateway?.ClientCertificate?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
        gatewayPin = options?.Gateway?.ServerCertificateSha256;
        gatewayHost = options?.Gateway?.Host;
        gatewayPort = options?.Gateway?.Port;
        gatewayProxy = options?.Gateway?.Proxy;
        this.host = host;
        this.port = port;
        this.share = share;
        readOrders = ReadOrders;
        ResetGraphics(share.Info);
        if (share.Info.ReceivePointerUpdates) pointers = new();
        this.reader = reader;
        diagnostics = progress as ConnectionDiagnostics ?? new ConnectionDiagnostics(progress, this.options);
        diagnostics.Activated(share.Info, share.Mcs.Security, false);
    }

    /// <summary>Pulls a screen rectangle, optional pointer event or server logon notification. A cancelled partial read closes the session.</summary>
    public async ValueTask<RdpEvent> ReadEventAsync(CancellationToken token = default)
    {
        await readGate.WaitAsync(token).ConfigureAwait(false);
        string receive = "Session", channelCheck = "Unknown";
        int? messageType = null;
        BitmapCheck? bitmapCheck = null;
        try
        {
            ThrowIfClosed();
            while (pending.Count == 0)
            {
                // A synchronous stream can keep returning control-only PDUs even after cancellation.
                token.ThrowIfCancellationRequested();
                ThrowIfClosed();
                // Drain one update at a time so a batch cannot multiply the decoded pixel budget.
                receive = "Frame";
                messageType = null;
                bitmapCheck = null;
                if (fastUpdates is { Remaining: > 0 })
                {
                    receive = "FastPath";
                    messageType = fastUpdates.PeekByte() & 15;
                    diagnostics.Note(RdpDiagnosticKind.Receive, receive: receive, type: messageType);
                    if (FastPathOutput.ReadUpdate(fastUpdates, pointers, pending, fragments, readOrders, ref bitmapCheck) is { } bitmap)
                        DecodeBitmap(bitmap, ref bitmapCheck);
                    continue;
                }
                fastUpdates = null;
                if (deactivated)
                {
                    receive = "Activation";
                    return await ReactivateAsync(token).ConfigureAwait(false);
                }
                var (fastPath, payload, channel) = await reader.NextOutputAsync(token).ConfigureAwait(false);
                if (!receivedData)
                {
                    receivedData = true;
                    progress?.Report(RdpStage.FirstSessionData);
                }
                if (channel >= 0 && (channel == 0 || channel != share.Mcs.MessageChannel))
                    measurement.Observe(payload.Length);
                if (channel != 0)
                {
                    receive = "VirtualChannel";
                    channelCheck = channel == share.Mcs.MessageChannel ? "Message" :
                        channel == -1 ? "SideTransport" :
                        share.Mcs.Channels.GetValueOrDefault("drdynvc") == channel ? "Dynamic" :
                        share.Mcs.Channels.GetValueOrDefault("cliprdr") == channel ? "Clipboard" :
                        share.Mcs.Channels.GetValueOrDefault("rdpsnd") == channel ? "Audio" :
                        share.Mcs.Channels.GetValueOrDefault("rdpdr") == channel ? "Device" :
                        share.Mcs.Channels.GetValueOrDefault("rail") == channel ? "Rail" : "Unknown";
                    diagnostics.Note(RdpDiagnosticKind.Receive, receive: channelCheck);
                    await HandleChannelAsync(channel, payload, token).ConfigureAwait(false);
                    continue;
                }
                if (fastPath)
                {
                    if (!receivedFastPath)
                    {
                        receivedFastPath = true;
                        progress?.Report(RdpStage.FirstFastPathPdu);
                    }
                    fastUpdates = new PacketReader(payload);
                    continue;
                }

                receive = "ShareHeader";
                if (ConnectionBroker.IsReferral(payload))
                {
                    ConnectionBroker.Parse(payload);
                    continue;
                }
                if (payload.Span[2] == 0x16 && payload.Span[3] == 0)
                    return await DeactivateAsync(payload, token).ConfigureAwait(false);
                var (type, body) = share.ReadData(payload);
                receive = "SlowPath";
                messageType = type;
                diagnostics.Note(RdpDiagnosticKind.Receive, receive: receive, type: type);
                switch (type)
                {
                    case 2:
                        int update = body.U16();
                        if (update == 0)
                        {
                            body.U16(); int count = body.U16(); body.U16();
                            ReadOrders(body, count);
                            break;
                        }
                        if (update == 2) { BitmapUpdate.ReadPalette(body); break; }
                        if (update == 3) { body.Take(2); body.End(); break; } // graphics synchronization
                        if (update != 1) throw new RdpUnsupportedException("Unsupported graphics update.");
                        DecodeBitmap(body, ref bitmapCheck);
                        break;
                    case 55 when options.EnableDisplayControl:
                        var monitors = MonitorLayout.Parse(body, Info);
                        return new RdpMonitorLayoutChanged(monitors);
                    case 38:
                        if (ReadLogon(body)) pending.Enqueue(new RdpLogonNotification());
                        break;
                    case 27:
                        if (pointers is not null) pending.Enqueue(pointers.ReadSlow(body));
                        break;
                    case 34: // Play Sound. No local beeps advertised or played.
                        body.Take(8); body.End();
                        break;
                    case 45: // MS-RDPBCGR 3.2.5.8.2.2: no local IME integration.
                        body.Take(10); body.End();
                        break;
                    case 41: // Keyboard indicators.
                    case 47: // Nonzero error already handled in ReadData.
                        break;
                    default: throw new RdpUnsupportedException("Unsupported session data PDU.");
                }
            }
            var nextEvent = pending.Dequeue();
            diagnostics.Observe(nextEvent);
            remoteProgram?.Observe(nextEvent);
            return nextEvent;
        }
        catch (Exception error)
        {
            Abort(error, receive == "Activation" ? RdpFailureOperation.Reactivate : RdpFailureOperation.Receive,
                receive, messageType, channelCheck, bitmapCheck);
            if (RdpClient.Classify(error) is RdpError category)
            {
                string? detail = RdpClient.SafeDetail(error);
                if (RdpWire.ReadCheck(error) is { } check) detail = $"Receive={receive} Check={check}.";
                if (bitmapCheck.HasValue && category == RdpError.InvalidMessage)
                    detail = $"Receive={receive} Check={bitmapCheck} Type={messageType}.";
                if (category == RdpError.InvalidMessage && detail == null)
                    detail = TextClipboard.Metadata(error) is { } clip
                        ? $"Receive=VirtualChannel Channel=Clipboard Check={clip.Check} Type={clip.Type}."
                        : DvcCapabilities.Metadata(error) is { } dvc
                        ? $"Receive=VirtualChannel Channel=Dynamic Check={dvc.Check} Type={dvc.Type}."
                        : GraphicsChannel.Diagnostic(error) ?? ChannelAssembly.Diagnostic(error) ??
                        (error.Message switch
                        {
                            "Invalid graphics message size." => "Receive=VirtualChannel Check=GraphicsLength.",
                            "Invalid graphics fragment." => "Receive=VirtualChannel Check=GraphicsFragment.",
                            "Invalid DVC field width." => "Receive=VirtualChannel Check=FieldWidth.",
                            "Duplicate graphics channel identifier." => "Receive=VirtualChannel Check=GraphicsIdentifier.",
                            "Unknown virtual channel." => "Receive=VirtualChannel Check=Unknown.",
                            "Invalid network measurement." => "Receive=VirtualChannel Check=NetworkMeasurement.",
                            "Unexpected transport request." => "Receive=VirtualChannel Check=TransportType.",
                            "Invalid reliable multitransport message." => "Receive=VirtualChannel Check=Multitransport.",
                            "Invalid display control capabilities." => "Receive=VirtualChannel Check=Display.",
                            "Truncated RDP field." when receive == "VirtualChannel" => $"Receive=VirtualChannel Check=Truncated Channel={channelCheck}.",
                            _ when receive == "VirtualChannel" => $"Receive=VirtualChannel Check={channelCheck}.",
                            _ => null
                        }) ?? (messageType.HasValue
                        ? $"Receive={receive} Type={messageType}." : $"Receive={receive}.");
                throw WithReport(new RdpException(category, detail));
            }
            throw;
        }
        finally { readGate.Release(); ReleaseReceivedData(); }
    }

    private void DecodeBitmap(PacketReader body, ref BitmapCheck? check)
    {
        int size = body.Remaining;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        var rectangles = BitmapUpdate.Decode(body, Info, ref check);
        foreach (var bitmap in rectangles) orders?.Remember(bitmap);
        EmitRectangles(rectangles, size, start);
    }

    private void EmitRectangles(IReadOnlyList<RdpBitmap> rectangles, int bytes, long start)
    {
        if (rectangles.Count > 0 && !receivedBitmap)
        {
            receivedBitmap = true;
            progress?.Report(RdpStage.FirstBitmapPdu);
        }
        long pixels = 0;
        foreach (var bitmap in rectangles)
        {
            pixels += (long)bitmap.Width * bitmap.Height;
            pending.Enqueue(bitmap);
        }
        lock (statisticsLock)
        {
            totalRectangles += rectangles.Count;
            totalPixels += pixels;
            totalBytes += bytes;
            totalDecodeTime += System.Diagnostics.Stopwatch.GetElapsedTime(start);
        }
    }

    // Identity fields are validated as bounded UTF-16 strings and immediately discarded.
    internal static bool ReadLogon(PacketReader body)
    {
        switch (body.U32())
        {
            case 0:
                Name(body, body.U32(), 52);
                Name(body, body.U32(), 512);
                body.U32();
                break;
            case 1:
                if (body.U16() != 1 || body.U32() is not (18 or 576))
                    throw new InvalidDataException("Invalid long logon information.");
                body.U32();
                uint domain = body.U32(), user = body.U32();
                body.Take(558);
                Name(body, domain); Name(body, user);
                break;
            case 2: body.Take(576); break;
            case 3:
                // Extended info can contain a reconnect cookie or a logon warning. It never proves logon.
                body.U16();
                uint fields = body.U32();
                if ((fields & 1) != 0) body.Take(Length(body.U32()));
                if ((fields & 2) != 0)
                {
                    if (body.U32() != 8) throw new InvalidDataException("Invalid logon status.");
                    body.Take(8);
                    throw new AuthenticationException("Server reported a logon warning or error.");
                }
                body.Take(570); body.End();
                return false;
            default: throw new InvalidDataException("Invalid logon notification type.");
        }
        body.End();
        return true;

        static int Length(uint n) => n <= ushort.MaxValue ? (int)n : throw new InvalidDataException("Invalid logon length.");
        static void Name(PacketReader p, uint n, int? fixedSize = null)
        {
            int len = Length(n);
            var data = p.Take(fixedSize ?? len);
            if (len < 2 || len > data.Length || (len & 1) != 0 || data.Span[len - 1] != 0 || data.Span[len - 2] != 0)
                throw new InvalidDataException("Invalid logon name field.");
        }
    }

    /// <summary>Request a full repaint if advertised by the server. Coordinates are inclusive.</summary>
    public ValueTask RequestRefreshAsync(CancellationToken token = default)
    {
        if (!Info.SupportsRefreshRect) throw new RdpException(RdpError.Unsupported, "Refresh Rect is unavailable.");
        return WriteDataAsync(33, () => RdpWire.Build(w =>
        {
            w.Write(1u); // one area followed by three zero padding bytes
            w.U16(0); w.U16(0); w.U16(Info.Width - 1); w.U16(Info.Height - 1);
        }), token);
    }

    /// <summary>Synchronize toggle keys on initial focus. Does not synthesize any keystrokes.</summary>
    public ValueTask SynchronizeKeyboardAsync(RdpToggleKeys toggles, CancellationToken token = default)
    {
        if ((uint)toggles > 15) throw new ArgumentOutOfRangeException(nameof(toggles));
        return WriteDataAsync(28, () =>
        {
            pressedKeys.Clear();
            return RdpWire.Build(w =>
            {
                w.U16(1); w.U16(0); w.Write(0u); w.U16(0); w.U16(0); w.Write((uint)toggles);
            });
        }, token);
    }

    public ValueTask SendKeyAsync(byte scanCode, bool pressed, bool extended = false, CancellationToken token = default)
    {
        if (scanCode is 0 or > 0x7f) throw new ArgumentOutOfRangeException(nameof(scanCode));
        CheckScan(scanCode,extended);
        return InputAsync(4, (pressed ? 0 : 0x8000) | (extended ? 0x100 : 0), scanCode, 0, token);
    }

    public ValueTask SendPointerAsync(int x, int y, RdpPointerAction action, CancellationToken token = default)
    {
        if ((uint)x >= Info.Width || (uint)y >= Info.Height) throw new ArgumentOutOfRangeException(nameof(x));
        int flags = action switch
        {
            RdpPointerAction.Move => 0x0800,
            RdpPointerAction.LeftDown => 0x9000, RdpPointerAction.LeftUp => 0x1000,
            RdpPointerAction.RightDown => 0xa000, RdpPointerAction.RightUp => 0x2000,
            RdpPointerAction.MiddleDown => 0xc000, RdpPointerAction.MiddleUp => 0x4000,
            RdpPointerAction.X1Down => 0x8001, RdpPointerAction.X1Up => 1,
            RdpPointerAction.X2Down => 0x8002, RdpPointerAction.X2Up => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        bool extra = action >= RdpPointerAction.X1Down;
        if (extra && !Info.SupportsExtendedMouse) throw new RdpException(RdpError.Unsupported);
        return InputAsync(extra ? 0x8002 : 0x8001, flags, x, y, token);
    }

    private ValueTask InputAsync(int type, int flags, int first, int second, CancellationToken token) =>
        WriteDataAsync(28, () =>
        {
            if (type == 4)
            {
                int key = first | (flags & 0x100);
                bool wasDown = (flags & 0x8000) != 0 ? pressedKeys.Remove(key) : !pressedKeys.Add(key);
                if (wasDown) flags |= 0x4000;
            }
            return RdpWire.Build(w =>
            {
                w.U16(1); w.U16(0); w.Write(0u); w.U16(type); w.U16(flags); w.U16(first); w.U16(second);
            });
        }, token);

    private async ValueTask WriteDataAsync(byte type, Func<byte[]> encode, CancellationToken token)
    {
        if (type == 28 && ViewOnly) throw new InvalidOperationException("Input disabled.");
        var expected = share;
        if (deactivated) throw new InvalidOperationException("Session is inactive.");
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            if (deactivated || !ReferenceEquals(share, expected))
                throw new InactiveSessionException();
            var payload = encode();
            if (payload.Length != 0)
            {
                await share.SendDataAsync(type, payload, token).ConfigureAwait(false);
                if (type == 28) Volatile.Write(ref lastInput, System.Diagnostics.Stopwatch.GetTimestamp());
            }
        }
        catch (InactiveSessionException) { throw; }
        catch (Exception error)
        {
            Abort(error);
            if (RdpClient.Classify(error) is RdpError category) throw WithReport(new RdpException(category, (error as RdpUnsupportedException)?.Message));
            throw;
        }
        finally { ReleaseWriter(); }
    }

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref closed) != 0) throw new ObjectDisposedException(nameof(RdpSession));
    }

    private RdpException WithReport(RdpException error) => FailureReport?.Attach(error) ?? error;

    private void Abort(Exception error, RdpFailureOperation operation = RdpFailureOperation.Send,
        string? receive = null, int? type = null, string? channel = null, BitmapCheck? bitmapCheck = null)
    {
        if (!BeginClose(RdpTermination.From(error), error, operation, receive, type, channel, bitmapCheck)) return;
        clipboard.Clear();
        ReleaseReceivedData();
        // Cleanup I/O failures must not replace the first failure observed by the caller.
        try { share.Mcs.Tunnel?.Dispose(); }
        catch (Exception cleanup) when (RdpClient.IsCleanupError(cleanup)) { }
        try { share.Mcs.Stream.Dispose(); }
        catch (Exception cleanup) when (RdpClient.IsCleanupError(cleanup)) { }
    }

    public ValueTask DisconnectAsync()
    {
        lock (closeLock) return new(closing ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        if (!BeginClose(new(RdpDisconnectReason.LocalClose, null))) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await writeGate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try { await RdpWire.WriteAsync(share.Mcs.Stream, [0x21, 0x80], deadline.Token).ConfigureAwait(false); }
            finally { ReleaseWriter(); }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        finally
        {
            clipboard.Clear();
            ReleaseReceivedData();
            share.Mcs.Tunnel?.Dispose();
            await share.Mcs.Stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => DisconnectAsync();
}
