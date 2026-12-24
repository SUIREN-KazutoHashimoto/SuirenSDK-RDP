using System.Text;
using System.Threading.Channels;

namespace SuirenSDK.RDP;

// A single bounded worker handles both cleanup and persistence. Never wait for disk from RDP.
internal static class LocalDiagnosticStore
{
    private static readonly DiagnosticWriter Writer = new(Write);
    private static readonly Lazy<Timer> Cleanup = new(() =>
        new Timer(_ => Writer.TryPost(null), null, TimeSpan.Zero, TimeSpan.FromMinutes(15)));

    internal static void Start()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Do not capture the caller's execution context or retain application state in this timer.
        if (ExecutionContext.IsFlowSuppressed()) _ = Cleanup.Value;
        else { using (ExecutionContext.SuppressFlow()) _ = Cleanup.Value; }
    }

    internal static void Enqueue(RdpFailureReport report)
    {
        if (OperatingSystem.IsWindows()) Writer.TryPost(report);
    }

    private static void Write(RdpFailureReport? report)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed) return;
        var directory = new DirectoryInfo(Path.Combine(root, "SuirenSDK.RDP", "Diagnostics"));
        // Refuse redirected folders and junctions, including those in the parent path.
        var chain = new Stack<DirectoryInfo>();
        for (var dir = directory; dir != null; dir = dir.Parent) chain.Push(dir);
        foreach (var dir in chain)
        {
            if (!dir.Exists)
            {
                if (report == null) return;
                dir.Create();
            }
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return;
        }
        Rotate(directory.FullName, report, DateTime.UtcNow);
    }

    // Only our five fixed failure slots can be removed. CreateNew never follows an existing file.
    internal static void Rotate(string directory, RdpFailureReport? report, DateTime now)
    {
        string? free = null;
        FileInfo? oldest = null;
        for (int i = 0; i < 5; ++i)
        {
            var file = new FileInfo(Path.Combine(directory, $"failure-{i}.jsonl"));
            if (!file.Exists) { free ??= file.FullName; continue; }
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return;
            if (file.LastWriteTimeUtc <= now.AddHours(-24) || file.LastWriteTimeUtc > now)
            {
                file.Delete();
                free ??= file.FullName;
            }
            else if (oldest == null || file.LastWriteTimeUtc < oldest.LastWriteTimeUtc) oldest = file;
        }
        if (report == null) return;
        var bytes = Encoding.UTF8.GetBytes(report.ToJson() + "\n");
        if (bytes.Length > 5 * 1024 * 1024) return;
        if (free == null)
        {
            free = oldest!.FullName;
            oldest.Delete();
        }
        using var stream = new FileStream(free, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
    }
}

internal sealed class DiagnosticWriter
{
    private readonly Channel<RdpFailureReport?> queue = Channel.CreateBounded<RdpFailureReport?>(
        new BoundedChannelOptions(8) { SingleReader = true, AllowSynchronousContinuations = false });

    internal DiagnosticWriter(Action<RdpFailureReport?> write)
    {
        ThreadPool.UnsafeQueueUserWorkItem(state => { _ = PumpAsync(state); }, write, false);
    }

    internal bool TryPost(RdpFailureReport? report) => queue.Writer.TryWrite(report);
    internal void Complete() => queue.Writer.TryComplete();

    private async Task PumpAsync(Action<RdpFailureReport?> write)
    {
        await foreach (var report in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { write(report); }
            catch (Exception) { /* Diagnostic I/O is best effort. Do not log paths or exception text. */ }
        }
    }
}
