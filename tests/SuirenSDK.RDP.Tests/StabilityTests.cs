using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using SuirenSDK.RDP;

internal static class StabilityTests
{
    private static readonly byte[] Tile = Convert.FromHexString(
        "008021011B000100010000000000C700C700C800C800100001040500F3409C00F8");

    internal static async Task RunAsync(TimeSpan duration)
    {
        await TerminationAsync();
        await RetryAsync();
        await CancellationAsync();
        await ObservationProgressAsync();
        await OverlappingCloseAsync();
        await CancelBusyStreamAsync();
        await CheckReleasedAsync();
        using var stream = new RepeatingPeer();
        var mcs = new McsConnection(stream,1010,1007);
        await using var persistent = new RdpSession(new(mcs,1,1002,new(200,200,16)),new(mcs));
        using var desktop = new RdpDesktopBuffer(persistent.Info);
        int samples = 0;
        long peakLive = 0;
        TimeSpan gap = TimeSpan.Zero, last = TimeSpan.Zero;
        Console.WriteLine($"Synthetic start requestedSeconds={(long)duration.TotalSeconds}");
        var elapsed = Stopwatch.StartNew();
        int cycles = 0;
        long baseline = GC.GetTotalMemory(true);
        do
        {
            using var batch = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var before = elapsed.Elapsed;
            if (before-last > gap) gap = before-last;
            if (gap > TimeSpan.FromSeconds(45)) throw new Exception("Synthetic observation interrupted.");
            last = before;
            await CheckPersistentAsync(persistent,desktop,++samples,batch.Token);
            var references = new WeakReference[100];
            for (int i = 0; i < references.Length; i++) references[i] = await CycleAsync();
            cycles += references.Length;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long live = GC.GetTotalMemory(true);
            peakLive = Math.Max(peakLive,live);
            int retained = references.Count(r => r.IsAlive);
            // A runtime may keep the last completed state machine alive across a collection.
            if (retained > 1) throw new Exception("Prior session references retained.");
            Console.WriteLine($"Synthetic cycles {cycles}, retained sessions {retained}, managed bytes {live}, delta {live - baseline}, samples {samples}, elapsedMs {elapsed.ElapsedMilliseconds}.");
            var wait = duration - elapsed.Elapsed;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait < TimeSpan.FromSeconds(10) ? wait : TimeSpan.FromSeconds(10));
        } while (elapsed.Elapsed < duration);
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await CheckPersistentAsync(persistent,desktop,++samples,finish.Token);
        if (elapsed.Elapsed-last > gap) gap = elapsed.Elapsed-last;
        if (gap > TimeSpan.FromSeconds(45) || elapsed.Elapsed < duration || !persistent.IsActive ||
            stream.Writes != samples * 3) throw new Exception("Incomplete synthetic observation.");
        await persistent.DisconnectAsync();
        McsTests.Check((await persistent.Completion).Reason == RdpDisconnectReason.LocalClose,
            "Persistent session retains correct frame and input counters across churn");
        Console.WriteLine($"Synthetic completed requestedSeconds={(long)duration.TotalSeconds} elapsedMs={elapsed.ElapsedMilliseconds} cycles={cycles} samples={samples} peakLiveBytes={peakLive} maxGapMs={(long)gap.TotalMilliseconds}");
        McsTests.Check(cycles >= 100, "Synthetic lifecycle, frame delivery, input, concurrent close and collection");
    }

    private sealed class RepeatingPeer() : MemoryStream(Tile)
    {
        internal long Writes;
        public override ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (Position == Length) Position = 0;
            return base.ReadAsync(data[..Math.Min(3,data.Length)],token);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested(); Writes++; return ValueTask.CompletedTask;
        }
    }

    private static async Task CheckPersistentAsync(RdpSession session, RdpDesktopBuffer desktop, int n, CancellationToken token)
    {
        if (!desktop.Apply(await session.ReadEventAsync(token)) || desktop.Bgra32.Span[^2] != 255)
            throw new Exception("Synthetic desktop drift.");
        await session.SendKeyAsync(0x1e,true,token:token);
        await session.SendKeyAsync(0x1e,false,token:token);
        await session.SendPointerAsync(100,80,RdpPointerAction.Move,token);
        var sample = session.Sample();
        if (sample.Traffic.ReceivedPackets != n || sample.Traffic.SentPackets != 3L*n ||
            sample.Graphics.Pixels != 40000L*n || sample.Graphics.Rectangles != n)
            throw new Exception("Synthetic counter drift.");
        var preview = RdpScreenCapture.Copy(desktop, new(0,0,200,200), 25);
        if (preview.Width != 25 || preview.Height != 25 || preview.Bgra32.Span[^2] != 255)
            throw new Exception("Synthetic preview drift.");
    }

    private sealed class BusyPeer(byte[] frame, CancellationTokenSource stop) : MemoryStream(frame)
    {
        internal int Frames;
        public override ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token = default)
        {
            if (Position == Length) Position = 0;
            if (Position == 0 && ++Frames > 2) throw new Exception("Cancellation not observed.");
            var read = base.ReadAsync(data,CancellationToken.None);
            if (Position == Length) stop.Cancel();
            return read;
        }
    }

    private static async Task CancelBusyStreamAsync()
    {
        using var stop = new CancellationTokenSource();
        // A complete fast-path Synchronize update has no desktop event.
        using var stream = new BusyPeer([0,5,3,0,0],stop);
        var mcs = new McsConnection(stream,1010,1007);
        await using var session = new RdpSession(new(mcs,1,1002,new(200,200,16)),new(mcs));
        try { await session.ReadEventAsync(stop.Token); throw new Exception("Unexpected event."); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            McsTests.Check(stream.Frames == 1 && session.IsClosed, "Busy synchronous stream honors cancellation between updates");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(RdpSession Session, WeakReference Snapshot)> ClosedWithDeviceAsync()
    {
        var snapshot = new RdpReadOnlyDrive(new Dictionary<string,byte[]> { ["demo"] = new byte[1024] });
        var mcs = new McsConnection(new ScriptedStream([]),1010,1007);
        var session = new RdpSession(new(mcs,1,1002,new(200,200,16)),new(mcs),
            options:new() { Devices = new() { Drive = snapshot } });
        await session.DisposeAsync();
        return (session,new WeakReference(snapshot));
    }

    private static async Task CheckReleasedAsync()
    {
        var closed = await ClosedWithDeviceAsync();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        McsTests.Check(!closed.Snapshot.IsAlive && closed.Session.IsClosed,"Closed session releases shared device snapshot");
        GC.KeepAlive(closed.Session);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> CycleAsync()
    {
        var wire = new ScriptedStream(Tile);
        var mcs = new McsConnection(wire, 1010, 1007);
        await using var session = new RdpSession(new(mcs, 1, 1002, new(200, 200, 16)), new(mcs));
        using var desktop = new RdpDesktopBuffer(session.Info);
        if (!desktop.Apply(await session.ReadEventAsync()) || desktop.Bgra32.Span[^2] != 255)
            throw new Exception("Frame not applied.");
        await session.SendKeyAsync(0x1e, true);
        await session.SendKeyAsync(0x1e, false);
        await Task.WhenAll(session.DisconnectAsync().AsTask(), session.DisposeAsync().AsTask());
        if (!session.IsClosed || wire.CanRead || wire.Sent.Count != 3)
            throw new Exception("Session shutdown was not idempotent.");
        return new WeakReference(session);
    }

    private static async Task OverlappingCloseAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stream = new PausedWrite();
        var mcs = new McsConnection(stream, 1010, 1007);
        await using var session = new RdpSession(new(mcs, 1, 1002, new(200, 200, 16)), new(mcs));
        var input = session.SendKeyAsync(0x1e, true, token: timeout.Token).AsTask();
        await stream.Waiting.Task.WaitAsync(timeout.Token);
        var close = session.DisconnectAsync().AsTask();
        var dispose = session.DisposeAsync().AsTask();
        stream.Resume.TrySetResult();
        await Task.WhenAll(close, dispose, input).WaitAsync(timeout.Token);
        McsTests.Check(session.IsClosed && (await session.Completion).Reason == RdpDisconnectReason.LocalClose && stream.Writes == 2 && !stream.CanWrite,
            "Overlapping close waits for input and sends one disconnect");
    }

    private sealed class PausedWrite : MemoryStream
    {
        internal int Writes { get; private set; }
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            Writes++;
            Waiting.TrySetResult();
            await Resume.Task.WaitAsync(token);
        }
    }

    private static async Task TerminationAsync()
    {
        var mcs = new McsConnection(new ScriptedStream(McsTests.Frame([0x21, 0x80])), 1010, 1007);
        await using var session = new RdpSession(new(mcs, 1, 1002, new(200, 200, 16)), new(mcs));
        McsTests.Check(!session.Completion.IsCompleted, "No premature termination");
        try { await session.ReadEventAsync(); throw new Exception("Provider disconnect ignored."); }
        catch (RdpException e) when (e.Error == RdpError.Disconnected) { }
        await session.DisposeAsync();
        McsTests.Check(await session.Completion == new RdpTermination(RdpDisconnectReason.ServerDisconnect, null),
            "MCS disconnect survives cleanup and is distinct from transport EOF");
        McsTests.Check(RdpTermination.From(new RdpException(12)).Reason == RdpDisconnectReason.ServerLogoff &&
            RdpTermination.From(new RdpException(5)).Reason == RdpDisconnectReason.SessionReplaced &&
            RdpTermination.From(new RdpException(0xdead)) == new RdpTermination(RdpDisconnectReason.ServerError, 0xdead) &&
            RdpTermination.From(new InvalidDataException()).Reason == RdpDisconnectReason.ProtocolError,
            "Known, unknown and malformed session termination");
        using var idle = new PartialFrame();
        var ipc = new McsConnection(idle, 1010, 1007);
        await using var active = new RdpSession(new(ipc, 1, 1002, new(200, 200, 16)), new(ipc));
        using var output = new StringWriter();
        await SessionProbe.MonitorAsync(active, TimeSpan.FromMilliseconds(80), output, default);
        McsTests.Check(output.ToString().Contains("Observation ended") &&
            output.ToString().Contains("Peer liveness is unconfirmed") && !idle.CanRead, "CLI observation ends an idle read at its deadline");
    }

    private static async Task RetryAsync()
    {
        int attempts = 0;
        Socket? previous = null;
        ValueTask Connect(Socket socket, CancellationToken ct)
        {
            if (attempts++ == 0)
            {
                previous = socket;
                throw new SocketException((int)SocketError.ConnectionRefused);
            }
            return ValueTask.CompletedTask;
        }
        using var result = await RdpClient.ConnectTcpAsync(1, null, Connect, default);
        McsTests.Check(attempts == 2 && previous!.SafeHandle.IsClosed && !result.SafeHandle.IsClosed,
            "TCP retry uses a fresh socket");
        attempts = 0;
        try { await RdpClient.ConnectTcpAsync(new RdpClientOptions().TcpRetryCount, null, Connect, default); throw new Exception(); }
        catch (SocketException) { McsTests.Check(attempts == 1, "TCP retries disabled by default"); }
        attempts = 0;
        try
        {
            await RdpClient.ConnectTcpAsync(3, null, (_, _) =>
            {
                attempts++;
                throw new SocketException((int)SocketError.AccessDenied);
            }, default);
            throw new Exception();
        }
        catch (SocketException) { McsTests.Check(attempts == 1, "No retry on access denial"); }
        using var stop = new CancellationTokenSource();
        try
        {
            await RdpClient.ConnectTcpAsync(3, null, (_, _) =>
            {
                stop.Cancel();
                throw new SocketException((int)SocketError.TimedOut);
            }, stop.Token);
            throw new Exception();
        }
        catch (OperationCanceledException) { McsTests.Check(true, "TCP retry honors the original cancellation deadline"); }
        try { new RdpClientOptions { TcpRetryCount = 4 }.Validate(); throw new Exception(); }
        catch (ArgumentException) { McsTests.Check(true, "TCP retry cap enforced"); }
    }

    private sealed class SampleLog : StringWriter
    {
        internal TaskCompletionSource<string> Sample { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            Sample.TrySetResult(value ?? "");
        }
    }

    private static async Task ObservationProgressAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var wire = new PartialFrame();
        var mcs = new McsConnection(wire, 1010, 1007);
        await using var session = new RdpSession(new(mcs, 1, 1002, new(200, 200, 16)), new(mcs), host: "private.example");
        using var progress = new SampleLog();
        using var output = new StringWriter();
        var task = SessionProbe.MonitorAsync(session, TimeSpan.FromMinutes(1), output, cancel.Token, progress,
            TimeSpan.FromMilliseconds(20));
        var sample = await progress.Sample.Task.WaitAsync(deadline.Token);
        McsTests.Check(sample.StartsWith("[debug] Observation seconds=") &&
            sample.Contains(" receivedBytes=0 lastReceiveSecondsAgo=-1 rectangles=0 managedBytes=") &&
            sample.Contains("receivedBytesPerSecond=0.0 pixelsPerSecond=0.0 decodeMs=0.0") &&
            !sample.Contains("private") && !task.IsCompleted && session.TrafficStatistics.SentPackets == 0,
            "Idle observation provides local statistics without exposing the host or sending input");
        cancel.Cancel();
        try { await task.WaitAsync(deadline.Token); throw new Exception("Cancellation lost."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested && !deadline.IsCancellationRequested) { }
        McsTests.Check(!output.ToString().Contains("Observation ended") && session.IsClosed && task.IsCanceled,
            "Interrupted observation never reports completion");
    }

    private static async Task CancellationAsync()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var wire = new PartialFrame();
        var mcs = new McsConnection(wire, 1010, 1007);
        await using var session = new RdpSession(new(mcs, 1, 1002, new(200, 200, 16)), new(mcs));
        var read = session.ReadEventAsync(cancel.Token).AsTask();
        await wire.Waiting.Task.WaitAsync(cancel.Token);
        cancel.Cancel();
        try { await read; throw new Exception("Cancelled read returned an event."); }
        catch (OperationCanceledException) { }
        McsTests.Check(session.IsClosed && !wire.CanRead && (await session.Completion).Reason == RdpDisconnectReason.Cancelled, "Cancelled partial frame closes the transport");
    }

    private sealed class PartialFrame() : MemoryStream([0, 8, 5])
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token = default)
        {
            if (Position < Length) return await base.ReadAsync(data, token);
            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }
}
