using System.Diagnostics;
using SuirenSDK.RDP;

internal enum CliStage
{
    TlsCheck, ChannelCheck, SessionCheck, Viewer, RevocationWarning, SelfSignedWarning, NameMismatch, ContinueOnce,
    WindowOpened, FirstBitmap, LogonNotification, ObservationTimeout, Cancelled, Failed, Finished,
    KeyboardSynchronized, RefreshRequested, RefreshUnsupported, ReadStarted, FirstBitmapDelayed,
    RefreshRetried, FirstPaint, PaintSkipped, GraphicsPipelineReady, GraphicsPipelineClosed, Avc420Negotiated, Avc444Negotiated, Avc444V2Negotiated
}

// Accept only local milestones. No argv, identifiers, peer text, packet data or input events.
internal sealed class StageOutput(TextWriter output, TextWriter? diagnostics) : IProgress<RdpStage>
{
    private readonly Stopwatch clock = new();

    public void Report(RdpStage value)
    {
        if (value is RdpStage.TcpConnected or RdpStage.CredentialsDelegated or RdpStage.ChannelsJoined or RdpStage.SessionActive)
            output.WriteLine(value);
        Trace(value);
    }

    internal void Terminated(RdpDisconnectReason reason) => Trace(reason);
    internal void Mark(CliStage value) => Trace(value);

    private void Trace<T>(T value) where T : struct, Enum
    {
        if (diagnostics is null) return;
        if (!clock.IsRunning) clock.Start();
        diagnostics.WriteLine($"[debug +{clock.ElapsedMilliseconds}ms] {value}");
    }
}
