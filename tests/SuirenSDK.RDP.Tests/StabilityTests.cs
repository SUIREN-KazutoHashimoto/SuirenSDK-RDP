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
        var elapsed = Stopwatch.StartNew();
        int cycles = 0;
        long baseline = GC.GetTotalMemory(true);
        do
        {
            var references = new WeakReference[100];
            for (int i = 0; i < references.Length; i++) references[i] = await CycleAsync();
            cycles += references.Length;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long live = GC.GetTotalMemory(true);
            int retained = references.Count(r => r.IsAlive);
            // A runtime may keep the last completed state machine alive across a collection.
            if (retained > 1) throw new Exception("Prior session references retained.");
            Console.WriteLine($"Synthetic cycles {cycles}, retained sessions {retained}, managed bytes {live}, delta {live - baseline}.");
            var wait = duration - elapsed.Elapsed;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait < TimeSpan.FromSeconds(10) ? wait : TimeSpan.FromSeconds(10));
        } while (elapsed.Elapsed < duration);
        McsTests.Check(cycles >= 100, "Synthetic lifecycle, frame delivery, input, concurrent close and collection");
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
        McsTests.Check(output.ToString().Contains("Observation ended") && !idle.CanRead, "CLI observation ends an idle read at its deadline");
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
