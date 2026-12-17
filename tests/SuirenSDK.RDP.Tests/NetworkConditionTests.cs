using System.Diagnostics;
using SuirenSDK.RDP;

// Deterministic synthetic stream conditions. Never touches the OS network configuration.
internal static class NetworkConditionTests
{
    private static readonly byte[] Tile = Convert.FromHexString(
        "008021011B000100010000000000C700C700C800C800100001040500F3409C00F8");

    private sealed class Delayed(byte[] bytes, int seed, int delay) : MemoryStream(bytes)
    {
        private readonly Random random = new(seed);
        internal TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Reading.TrySetResult();
            if (delay > 0) await Task.Delay(delay + random.Next(1, 4), token);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, random.Next(1, 9))], token);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }
    }

    private static RdpSession Open(Stream transport)
    {
        var mcs = new McsConnection(transport, 1010, 1007);
        return new RdpSession(new(mcs, 1, 1002, new(200, 200, 16)), new(mcs));
    }

    internal static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var owner = new RdpSessionManager();
        var slowStream = new Delayed([.. Tile, .. Tile], 1, 8);
        var slow = Open(slowStream);
        var fast = Open(new Delayed([.. Tile, .. Tile], 2, 0));
        var left = owner.Add(slow);
        var right = owner.Add(fast);
        var clock = Stopwatch.StartNew();
        var first = slow.ReadEventAsync(token).AsTask();
        await slowStream.Reading.Task.WaitAsync(token);
        var a = (RdpBitmap)await fast.ReadEventAsync(token);
        await fast.SendPointerAsync(100, 80, RdpPointerAction.Move, token);
        var b = (RdpBitmap)await first;
        McsTests.Check(a.Bgra32.Span.SequenceEqual(b.Bgra32.Span) && clock.ElapsedMilliseconds >= 16 &&
            slow.TrafficStatistics.ReceivedPackets == 1 && fast.TrafficStatistics.SentPackets == 1,
            "Delayed fragmented streams preserve pixels and separate input counters");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stalled = slow.ReadEventAsync(stop.Token).AsTask();
        stop.Cancel();
        try { await stalled; throw new Exception("Cancelled stream returned data."); }
        catch (OperationCanceledException) { }
        McsTests.Check((await slow.Completion).Reason == RdpDisconnectReason.Cancelled &&
            await fast.ReadEventAsync(token) is RdpBitmap && owner.Get(right).IsActive &&
            owner.Snapshot().Single(s => s.Id == left).Graphics.Rectangles == 1,
            "Cancelling a delayed read leaves a second session usable");
        foreach (int cut in new[] { 0, 1, 2, 4, 9, Tile.Length - 1 })
        {
            var interrupted = Open(new Delayed(Tile[..cut], 12, 0));
            var id = owner.Add(interrupted);
            try { await interrupted.ReadEventAsync(token); throw new Exception("Partial frame delivered."); }
            catch (RdpException e) when (e.Error == RdpError.Disconnected) { }
            var replacement = await owner.ReplaceAsync(id, (_, _) => Task.FromResult(Open(new Delayed(Tile, 3, 0))), token);
            if (interrupted.GraphicsStatistics.Rectangles != 0 || await replacement.ReadEventAsync(token) is not RdpBitmap ||
                replacement.TrafficStatistics.SentPackets != 0 || !await owner.RemoveAsync(id))
                throw new Exception("Synthetic recovery failed.");
        }
        McsTests.Check(true, "Interrupted frame boundaries discard partial graphics and never replay input");
    }
}
