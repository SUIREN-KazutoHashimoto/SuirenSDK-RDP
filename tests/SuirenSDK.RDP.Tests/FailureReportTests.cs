using System.Net;
using System.Text;
using System.Text.Json;
using SuirenSDK.RDP;

internal static class FailureReportTests
{
    private const string Secret = "PrivateProbe6274";

    internal static async Task RunAsync()
    {
        var options = new RdpClientOptions { ClientName = "SDK-TEST", EnableReliableUdp = true };
        using var password = new System.Security.SecureString();
        foreach (var c in Secret) password.AppendChar(c);
        try
        {
            await RdpClient.ConnectAsync(Secret, new NetworkCredential(Secret, password, Secret), options, port: 0);
            throw new Exception("Invalid port accepted");
        }
        catch (RdpException e)
        {
            McsTests.Check(e.FailureReport is { Operation: RdpFailureOperation.Connect, Error: RdpError.Configuration,
                FailureCode: RdpFailureCode.Configuration, History.Count: 0, Width: null, ReliableUdpRequested: true,
                ReliableUdpEstablished: null, LastStage: null } r && r.CorrelationId != Guid.Empty &&
                ReferenceEquals(r, RdpFailureReport.FromException(e)) && !r.ToJson().Contains(Secret),
                "Failure report available without tracing or a session");
        }
        try
        {
            await RdpClient.ConnectAuthorizedAsync("wrong.invalid", 3389, options,
                new RdpConnectionPolicy("allowed.invalid"), _ => throw new Exception("Unexpected callback"));
            throw new Exception("Policy bypassed");
        }
        catch (RdpException e)
        {
            McsTests.Check(e.FailureReport?.FailureCode == RdpFailureCode.Configuration, "Policy rejection carries a report");
        }

        var context = new ConnectionDiagnostics(null, options with { Diagnostics = new() { Enabled = true } });
        for (int i = 0; i < 3000; ++i) context.Report(RdpStage.TcpRetrying);
        context.Report(RdpStage.ReliableUdpUnavailable);
        var injected = new IOException(Secret + "\n" + Convert.ToBase64String(Encoding.UTF8.GetBytes(Secret)),
            new Exception(Secret));
        injected.Data["unsafe"] = Encoding.Unicode.GetBytes(Secret);
        context.Record(injected);
        var report = RdpFailureReport.FromException(injected)!;
        McsTests.Check(report is { DroppedEvents: 954, History.Count: 2048, ReliableUdpEstablished: false,
            ReliableUdpDataObserved: null, LastStage: RdpStage.ReliableUdpUnavailable },
            "Bounded history and explicit UDP fallback");
        var json = report.ToJson();
        using var doc = JsonDocument.Parse(json);
        McsTests.Check(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
            doc.RootElement.GetProperty("failureCode").GetString() == "Transport" &&
            Encoding.UTF8.GetByteCount(json) < 2 * 1024 * 1024 &&
            !json.Contains(Secret) && !json.Contains("unsafe") &&
            new[] { Encoding.UTF8, Encoding.Unicode }.All(enc =>
                !json.Contains(Convert.ToHexString(enc.GetBytes(Secret)), StringComparison.OrdinalIgnoreCase) &&
                !json.Contains(Convert.ToBase64String(enc.GetBytes(Secret)))),
            "Report excludes exception, inner exception, arbitrary data and encoded canaries");
        context.Record(new InvalidDataException(Secret));
        McsTests.Check(ReferenceEquals(context.Failure, report), "First failure report is immutable");
        var noTrace = new ConnectionDiagnostics(null, options with { Diagnostics = new() { SaveLocally = true } });
        noTrace.Report(RdpStage.ReliableUdpReady);
        noTrace.Report(RdpStage.FirstReliableUdpData);
        noTrace.Record(new RdpUnsupportedException(Secret));
        McsTests.Check(noTrace.Failure is { History.Count: 0, FailureCode: RdpFailureCode.Unknown,
            ReliableUdpEstablished: true, ReliableUdpDataObserved: true } clean && !clean.ToJson().Contains(Secret),
            "Storage flag alone cannot enable diagnostics and unknown detail is never exported");
        await TestStoreAsync(report);

        static RdpSession Session(Stream stream)
        {
            var wire = new McsConnection(stream, 1010, 1007);
            return new(new(wire, 0x103ea, 1002, new(800, 600, 16)), new(wire));
        }
        await using (var closed = Session(new ScriptedStream([])))
        {
            await closed.DisconnectAsync();
            McsTests.Check((await closed.Completion).Reason == RdpDisconnectReason.LocalClose && closed.FailureReport == null,
                "Local disconnect is not a failure");
        }
        await using (var cancelled = Session(new CancelledStream()))
        {
            try { await cancelled.ReadEventAsync(); throw new Exception("Cancellation missing"); }
            catch (OperationCanceledException e)
            {
                McsTests.Check(cancelled.FailureReport == null && RdpFailureReport.FromException(e) == null &&
                    (await cancelled.Completion).Reason == RdpDisconnectReason.Cancelled,
                    "Cancelled read produces no failure");
            }
        }
        await using (var send = Session(new FailingStream()))
        {
            try { await send.SendKeyAsync(0x1e, true); throw new Exception("Expected write error"); }
            catch (RdpException e)
            {
                McsTests.Check(e.FailureReport is { Operation: RdpFailureOperation.Send, Error: RdpError.Connection } r &&
                    r == send.FailureReport && !r.ToJson().Contains(Secret), "Write failure preserves safe first report");
            }
        }
        await using (var eof = Session(new ScriptedStream([])))
        {
            try { await eof.ReadEventAsync(); throw new Exception("EOF missing"); }
            catch (RdpException e)
            {
                McsTests.Check(e.FailureReport is { Operation: RdpFailureOperation.Receive, History.Count: 0,
                    DisconnectReason: RdpDisconnectReason.TransportLost }, "Unexpected EOF has report with trace off");
            }
        }
        var disconnect = new ConnectionDiagnostics(null, options);
        var requested = new RdpException(11u);
        disconnect.Record(requested, RdpFailureOperation.Receive, RdpTermination.From(requested));
        McsTests.Check(disconnect.Failure == null, "User-requested server disconnect is not a failure");
        var logoff = new ConnectionDiagnostics(null, options);
        var normal = new RdpException(2u);
        logoff.Record(normal, RdpFailureOperation.Receive, RdpTermination.From(normal));
        McsTests.Check(logoff.Failure == null && normal.FailureReport == null, "Server logoff is not a failure");
    }

    private sealed class CancelledStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> bytes, CancellationToken token = default)
            => ValueTask.FromCanceled<int>(new CancellationToken(true));
    }

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
            => ValueTask.FromException(new IOException(Secret));
    }

    private static async Task TestStoreAsync(RdpFailureReport report)
    {
        string dir = Directory.CreateTempSubdirectory("rdp-diagnostic-test-").FullName;
        try
        {
            for (int i = 0; i < 7; ++i) LocalDiagnosticStore.Rotate(dir, report, DateTime.UtcNow);
            var files = Directory.GetFiles(dir, "*.jsonl");
            McsTests.Check(files.Length == 5 && files.All(file => new FileInfo(file).Length <= 5 * 1024 * 1024 &&
                File.ReadAllText(file) == report.ToJson() + "\n"), "Diagnostic rotation contains only bounded report JSON");
            var other = Path.Combine(dir, "unrelated.jsonl");
            File.WriteAllText(other, "");
            LocalDiagnosticStore.Rotate(dir, null, DateTime.UtcNow.AddHours(25));
            McsTests.Check(Directory.GetFiles(dir).SequenceEqual([other]), "Expiry touches only owned diagnostic slots");
        }
        finally { Directory.Delete(dir, true); }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int writes = 0;
        var writer = new DiagnosticWriter(_ =>
        {
            if (++writes == 1)
            {
                entered.SetResult();
                release.Wait(TimeSpan.FromSeconds(10));
                throw new IOException(Secret);
            }
            recovered.TrySetResult();
        });
        try
        {
            writer.TryPost(report);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            McsTests.Check(Enumerable.Range(0, 64).Count(_ => writer.TryPost(report)) == 8, "Blocked diagnostic writer drops overflow");
        }
        finally { release.Set(); writer.Complete(); }
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        McsTests.Check(true, "Diagnostic write failure does not stop subsequent writes");
    }
}
