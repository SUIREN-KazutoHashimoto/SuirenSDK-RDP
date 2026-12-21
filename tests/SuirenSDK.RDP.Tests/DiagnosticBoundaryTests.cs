using System.Text;
using System.Text.Json;
using SuirenSDK.RDP;

internal static class DiagnosticBoundaryTests
{
    private const string Marker = "SuirenTestOnly_個人情報_793015";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    internal static async Task RunAsync()
    {
        foreach (bool firstRead in new[] { true, false })
        {
            var io = new RacingStream();
            await using var session = Open(io);
            var read = Capture(async () => { _ = await session.ReadEventAsync(); });
            var send = Capture(async () => await session.SendKeyAsync(0x1e, true));
            await Task.WhenAll(io.ReadStarted.Task, io.SendStarted.Task).WaitAsync(Limit);
            (firstRead ? io.AllowRead : io.Send).TrySetResult();
            var end = await session.Completion.WaitAsync(Limit);
            var first = session.FailureReport;
            (firstRead ? io.Send : io.AllowRead).TrySetResult();
            var results = await Task.WhenAll(read, send).WaitAsync(Limit);
            McsTests.Check(first is not null && first == session.FailureReport &&
                first.Operation == (firstRead ? RdpFailureOperation.Receive : RdpFailureOperation.Send) &&
                end.Reason == first.DisconnectReason &&
                results.All(e => e.FailureReport == first) &&
                first.History.Count(e => e.Kind == RdpDiagnosticKind.Failure) == 1 &&
                !first.ToJson().Contains("SuirenTestOnly"),
                $"Concurrent read/write failures preserve first report before Completion, readFirst={firstRead}");
        }

        var closeIo = new RacingStream();
        await using (var session = Open(closeIo))
        {
            var reading = Capture(async () => { _ = await session.ReadEventAsync(); });
            await closeIo.ReadStarted.Task.WaitAsync(Limit);
            closeIo.Send.TrySetResult();
            await session.DisconnectAsync().AsTask().WaitAsync(Limit);
            closeIo.AllowRead.TrySetResult();
            var late = await reading.WaitAsync(Limit);
            McsTests.Check(session.FailureReport == null && late.FailureReport == null &&
                (await session.Completion).Reason == RdpDisconnectReason.LocalClose, "Local close wins late read failure");
        }

        await using (var session = Open(new CloseFailureStream()))
        {
            var error = await Capture(async () => { _ = await session.ReadEventAsync(); });
            McsTests.Check(error.FailureReport?.FailureCode == RdpFailureCode.FastPathUpdate &&
                error.FailureReport == session.FailureReport, "Dispose I/O error cannot replace original receive failure");
        }

        var diagnostics = new ConnectionDiagnostics(null, new() { Diagnostics = new() { Enabled = true } });
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 1024; i++)
            {
                diagnostics.Note(RdpDiagnosticKind.Receive, receive: "VirtualChannel", type: 255);
                if (i % 128 == 0 && diagnostics.Snapshot().Count > 2048) throw new Exception("History overflow");
            }
        }));
        await Task.WhenAll(tasks).WaitAsync(Limit);
        diagnostics.Note(RdpDiagnosticKind.Receive, receive: Marker);
        var ex = new InvalidDataException(Marker, new IOException(Marker));
        ex.Data[Marker] = Convert.ToHexString(Encoding.UTF8.GetBytes(Marker));
        diagnostics.Record(ex, RdpFailureOperation.Receive, receive: "VirtualChannel", channel: Marker);
        var report = diagnostics.Failure!;
        var before = report.ToJson();
        diagnostics.Report(RdpStage.SessionActive);
        McsTests.Check(report.History.Count == 2048 && report.DroppedEvents == 6146 &&
            report.History[^1].Kind == RdpDiagnosticKind.Failure && report.ToJson() == before &&
            Encoding.UTF8.GetByteCount(before) < 2 * 1024 * 1024, "Concurrent snapshots honor history limits and freeze on failure");
        CheckClean(before);
        await CheckStorageAsync(report);
    }

    private static void CheckClean(string text)
    {
        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
        {
            byte[] bytes = encoding.GetBytes(Marker);
            if (text.Contains("SuirenTestOnly", StringComparison.Ordinal) ||
                text.Contains(Convert.ToBase64String(bytes), StringComparison.Ordinal) ||
                text.Contains(Convert.ToHexString(bytes), StringComparison.OrdinalIgnoreCase))
                throw new Exception("Sensitive diagnostic field");
        }
        using var json = JsonDocument.Parse(text);
        McsTests.Check(json.RootElement.GetProperty("channel").ValueKind == JsonValueKind.Null,
            "Diagnostic output drops unknown free-form fields and encoded markers");
    }

    private static async Task CheckStorageAsync(RdpFailureReport report)
    {
        var root = Directory.CreateTempSubdirectory("rdp-failure-test-");
        try
        {
            var occupied = Path.Combine(root.FullName, "failure-0.jsonl");
            Directory.CreateDirectory(occupied);
            var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            var writer = new DiagnosticWriter(item =>
            {
                ++attempts;
                try
                {
                    LocalDiagnosticStore.Rotate(root.FullName, item, DateTime.UtcNow);
                    finished.TrySetResult();
                }
                finally { attempted.TrySetResult(); }
            });
            try
            {
                writer.TryPost(report);
                await attempted.Task.WaitAsync(Limit);
                McsTests.Check(!finished.Task.IsCompleted, "Real file creation failure isolated from caller");
                Directory.Delete(occupied);
                writer.TryPost(report);
                await finished.Task.WaitAsync(Limit);
                var saved = File.ReadAllText(occupied);
                CheckClean(saved);
                McsTests.Check(attempts == 2 && saved == report.ToJson() + "\n", "Diagnostic worker recovers after filesystem failure");
            }
            finally { writer.Complete(); }
            var tooLarge = new RdpFailureReport { Check = new string('x', 5 * 1024 * 1024) };
            LocalDiagnosticStore.Rotate(root.FullName, tooLarge, DateTime.UtcNow);
            McsTests.Check(Directory.GetFiles(root.FullName).Length == 1, "Reject oversized diagnostic without replacing prior report");
            File.SetLastWriteTimeUtc(occupied, DateTime.UtcNow.AddDays(-2));
            LocalDiagnosticStore.Rotate(root.FullName, null, DateTime.UtcNow);
            McsTests.Check(!File.Exists(occupied), "Expired report removed by maintenance without another failure");
        }
        finally { root.Delete(true); }
    }

    private static RdpSession Open(Stream stream)
    {
        var mcs = new McsConnection(stream, 1010, 1007);
        return new(new(mcs, 0x103ea, 1002, new(800, 600, 16)), new(mcs),
            options: new() { Diagnostics = new() { Enabled = true } });
    }

    private static async Task<RdpException> Capture(Func<Task> action)
    {
        try { await action(); throw new Exception("Expected I/O failure"); }
        catch (RdpException error) { return error; }
    }

    private sealed class RacingStream : MemoryStream
    {
        internal readonly TaskCompletionSource ReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource AllowRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Send = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token = default)
        {
            ReadStarted.TrySetResult();
            await AllowRead.Task.WaitAsync(Limit);
            throw new InvalidDataException(Marker);
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            SendStarted.TrySetResult();
            await Send.Task.WaitAsync(Limit);
            throw new IOException(Marker);
        }
    }

    private sealed class CloseFailureStream() : MemoryStream(new byte[] { 0, 5, 4, 0, 0 })
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) throw new IOException(Marker);
        }
    }
}
