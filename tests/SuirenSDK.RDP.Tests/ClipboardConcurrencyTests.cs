using System.Buffers.Binary;
using SuirenSDK.RDP;
using static ClipboardAssertions;
using Upload = SuirenSDK.RDP.RdpClipboardStreamUpload;

internal static partial class ClipboardStreamTests
{
    private static readonly byte[] Pixels = [0, 35, 1, 30, 0, 1, 0, 1, 0,
        .. Convert.FromHexString("03000400040005000200020010000000080000F8E0071F00FFFF")];

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Synthetic I/O only. Block a complete transport write until the test has queued input.
    private sealed class Transport(byte[] incoming) : MemoryStream(incoming)
    {
        internal readonly TaskCompletionSource Entered = Signal(), Resume = Signal();
        internal bool HoldInput, HoldImage;
        internal int Clips, Fragments, InputAt = -1, Failures;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            if (bytes.Length < 15 || bytes.Span[7] != 0x64) return;
            int id = BinaryPrimitives.ReadUInt16BigEndian(bytes.Span[10..]);
            int header = (bytes.Span[13] & 128) == 0 ? 14 : 15;
            if (id == 1007) InputAt = Fragments;
            if (id == 1008)
            {
                if ((bytes.Span[header + 4] & 0x10) == 0) throw new Exception("Missing CHANNEL_FLAG_SHOW_PROTOCOL.");
                Clips++;
                if (BinaryPrimitives.ReadInt32LittleEndian(bytes.Span[header..]) == MiB + 8) Fragments++;
                if (bytes.Length == header + 20 && bytes.Span[header + 8] == 9 && bytes.Span[header + 10] == 2)
                {
                    Failures++;
                    if (BinaryPrimitives.ReadInt32LittleEndian(bytes.Span[(header + 16)..]) != Failures)
                        throw new Exception("Out-of-order failure.");
                }
            }
            if ((id == 1007 && HoldInput || id == 1008 && HoldImage && Fragments == 1) && Entered.TrySetResult())
                await Resume.Task.WaitAsync(token);
        }
    }

    private sealed class SlowSource() : MemoryStream([1, 2, 3])
    {
        internal readonly TaskCompletionSource Started = Signal(), Cancelled = Signal(), Return = Signal();
        internal int Calls;
        public override async ValueTask<int> ReadAsync(Memory<byte> bytes, CancellationToken token = default)
        {
            Calls++;
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally
            {
                Cancelled.TrySetResult();
                await Return.Task;
            }
            return 0;
        }
    }

    private static RdpSession Interactive(Stream stream)
    {
        var options = new RdpClientOptions { EnableClipboardFiles = true, EnableClipboardImages = true,
            ClipboardPolicy = Large with { MaximumSendImageBytes = 100 * MiB } };
        options.Validate();
        var mcs = new McsConnection(stream, 1010, 1007) { Channels = new Dictionary<string, int> { ["cliprdr"] = 1008 } };
        return new(new(mcs, 1, 1002, new(800, 600, 16)), new(mcs), options: options);
    }

    private enum Stop { Dispose, Clear, NewOwner, Close, EndOfStream }

    private static async Task WhileReading(Stop stop)
    {
        string label = $"Schedule.{stop}.";
        var burst = Enumerable.Range(1, 9).SelectMany(i => Frame(Query(i, 0, 1, 1)));
        byte[] end = stop switch
        {
            Stop.EndOfStream => [],
            Stop.Clear => [.. Frame(Accepted)],
            _ => [.. Frame(Formats), .. Pixels]
        };
        using var source = new SlowSource();
        var wire = new Transport([.. Hello, .. Frame(Accepted), .. burst, .. Pixels, .. end]);
        await using var session = Interactive(wire);
        await Next<RdpClipboardReady>(session);
        var lease = await session.OfferClipboardStreamsAsync([Upload.File("loan.bin", source)]);
        await Next<RdpClipboardOfferResult>(session);
        try
        {
            var picture = await Next<RdpBitmap>(session);
            await source.Started.Task;
            await session.SendKeyAsync(30, true);
            Require(picture is { X: 3, Y: 4 } && wire.InputAt == 0 && source.Calls == 1 &&
                !source.Cancelled.Task.IsCompleted, label + "GraphicsInputSingleRead");
            Task? withdrawal = null;
            if (stop == Stop.NewOwner) withdrawal = Next<RdpClipboardFormatsChanged>(session);
            else if (stop == Stop.Clear) withdrawal = session.ClearClipboardOfferAsync().AsTask();
            else if (stop == Stop.Close) await session.DisconnectAsync();
            else if (stop == Stop.EndOfStream)
            {
                try { await session.ReadEventAsync(); throw new Exception("Expected remote close."); }
                catch (RdpException error) when (error.Error == RdpError.Disconnected) { }
            }
            else withdrawal = lease.DisposeAsync().AsTask();
            await source.Cancelled.Task;
            var drain = lease.DisposeAsync().AsTask();
            Require(!drain.IsCompleted && source.CanRead, label + "DrainWaits");
            source.Return.TrySetResult();
            await drain;
            if (withdrawal is not null) await withdrawal;
            if (stop == Stop.Clear) await Next<RdpClipboardOfferResult>(session);
            if (stop == Stop.Dispose) await Next<RdpClipboardFormatsChanged>(session);
            if (stop == Stop.NewOwner) await Next<RdpBitmap>(session);
            Require(source.CanRead && source.Position == 0 && source.Calls == 1, label + "BorrowReturned");
            Require(stop is Stop.Close or Stop.EndOfStream ? session.IsClosed :
                session.IsActive && wire.Failures == 9, label + "NoQueuedDisclosure");
        }
        finally
        {
            source.Return.TrySetResult();
            await lease.DisposeAsync();
        }
    }

    private static async Task Interleave()
    {
        var wire = new Transport([.. Hello, .. Frame(Accepted), .. Frame(Pdu(4, 0, [8, 0, 0, 0])),
            .. Pixels, .. Frame(Formats)]) { HoldImage = true };
        await using var session = Interactive(wire);
        await Next<RdpClipboardReady>(session);
        await session.OfferClipboardDataAsync(RdpClipboardFormat.Dib, new byte[MiB]);
        await Next<RdpClipboardOfferResult>(session);
        try
        {
            await Next<RdpBitmap>(session);
            await wire.Entered.Task;
            var key = session.SendKeyAsync(30, true);
            Require(!key.IsCompleted && wire.Fragments == 1, "Schedule.InputQueued");
            wire.Resume.TrySetResult();
            await key;
            await Next<RdpClipboardFormatsChanged>(session);
            Require(wire.InputAt == 1 && wire.Fragments == (MiB + 8 + 1599) / 1600 && session.IsActive,
                "Schedule.InputBeforeSecondFragment");
            Console.WriteLine($"MEASURE 1MiB image fragments={wire.Fragments} inputAfter={wire.InputAt} bitmapWhileBlocked=1");
        }
        finally { wire.Resume.TrySetResult(); }
    }

    private static async Task WithdrawBeforeCommit()
    {
        var wire = new Transport([.. Hello, .. Frame(Accepted)]) { HoldInput = true };
        await using var session = Interactive(wire);
        await Next<RdpClipboardReady>(session);
        var key = session.SendKeyAsync(30, true);
        await wire.Entered.Task;
        using var cancel = new CancellationTokenSource();
        try
        {
            var pending = session.OfferClipboardDataAsync(RdpClipboardFormat.Dib, new byte[12], cancel.Token);
            cancel.Cancel();
            try { await pending; throw new Exception("Unsent offer was not cancelled."); }
            catch (OperationCanceledException) { }
            Require(session.IsActive && wire.Clips == 2, "Schedule.NoCommitBeforeWriter");
        }
        finally { wire.Resume.TrySetResult(); }
        await key;
        using var file = new MemoryStream([1, 2, 3]);
        await ClipboardSelection.OfferApprovedAsync(session, [("test", file)], policy: Large);
        Require((await Next<RdpClipboardOfferResult>(session)).Accepted && file.CanRead,
            "Schedule.BufferedSelectionAllowsLargePolicy");
    }

    internal static async Task ReactivationAsync(byte[] activation)
    {
        using var source = new SlowSource();
        var wire = new Transport([.. Hello, .. Frame(Accepted), .. Frame(Query(1, 0, 0, 2)),
            .. activation, .. Frame(Barrier), .. Frame(Formats)]);
        await using var session = Interactive(wire);
        await Next<RdpClipboardReady>(session);
        await using var loan = await session.OfferClipboardStreamsAsync([Upload.File("data", source)]);
        try
        {
            await Next<RdpClipboardOfferResult>(session);
            await Next<RdpSessionDeactivated>(session);
            await source.Started.Task;
            await Next<RdpSessionReactivated>(session);
            await Next<RdpBitmap>(session);
            var drain = loan.DisposeAsync().AsTask();
            await source.Cancelled.Task;
            source.Return.TrySetResult();
            await drain;
            await Next<RdpClipboardFormatsChanged>(session);
            Require(session.IsActive && wire.Failures == 1 && source.CanRead && source.Position == 0,
                "Schedule.Reactivation");
            Console.WriteLine("PASS Pending stream response survives desktop reactivation on the same MCS connection");
        }
        finally { source.Return.TrySetResult(); }
    }

    internal static async Task ConcurrencyAsync()
    {
        var timeout = TimeSpan.FromSeconds(15);
        foreach (var stop in Enum.GetValues<Stop>()) await WhileReading(stop).WaitAsync(timeout);
        Console.WriteLine("PASS One active read and eight queued file ranges allow bitmap, input and cancellation without source disposal");
        await Interleave().WaitAsync(timeout);
        await WithdrawBeforeCommit().WaitAsync(timeout);
        Console.WriteLine("PASS Input between clipboard fragments and cancellation before first writer acquisition preserve the session");
        Report();
    }
}
