using SuirenSDK.RDP;

internal static class SessionProbe
{
    // Start the observation window only after positive logon and desktop evidence.
    // Idle desktops need not send updates. This measures observed disconnects, not end-to-end latency.
    internal static async Task MonitorAsync(RdpSession session, TimeSpan duration, TextWriter output, CancellationToken token,
        TextWriter? diagnostics = null, TimeSpan? progressInterval = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        stop.CancelAfter(duration);
        long rectangles = 0, reactivations = 0;
        bool inactive = false;
        output.WriteLine("Observing the session without sending input.");
        var initial = session.Sample();
        var reporting = diagnostics is null ? Task.CompletedTask :
            ReportAsync(session, diagnostics, clock, progressInterval ?? TimeSpan.FromMinutes(1), stop.Token);
        try
        {
            while (true)
            {
                stop.Token.ThrowIfCancellationRequested();
                switch (await session.ReadEventAsync(stop.Token))
                {
                    case RdpBitmap: rectangles++; break;
                    case RdpSessionDeactivated: inactive = true; break;
                    case RdpSessionReactivated: inactive = false; reactivations++; break;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && stop.IsCancellationRequested)
        {
            if (inactive || session.Completion.IsCompletedSuccessfully &&
                (await session.Completion).Reason != RdpDisconnectReason.Cancelled)
                throw new IOException("Session ended during observation.");
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await reporting.ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        var final = session.Sample();
        var received = final.Traffic.ReceivedPackets - initial.Traffic.ReceivedPackets;
        output.WriteLine($"Observation ended. Elapsed ms {clock.ElapsedMilliseconds}, received packets {received}, rectangles {rectangles}, reactivations {reactivations}.");
        if (received == 0) output.WriteLine("No new packets observed. Peer liveness is unconfirmed.");
    }

    // A local timer is not evidence of server liveness. Never send synthetic input.
    private static async Task ReportAsync(RdpSession session, TextWriter writer, System.Diagnostics.Stopwatch clock,
        TimeSpan interval, CancellationToken token)
    {
        using var timer = new PeriodicTimer(interval);
        var previous = session.Sample();
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var current = session.Sample();
                var totals = current.Traffic;
                var rates = current.TryMeasureSince(previous, out var measured)
                    ? FormattableString.Invariant($" receivedBytesPerSecond={measured.ReceivedBytesPerSecond:F1} pixelsPerSecond={measured.PixelsPerSecond:F1} decodeMs={measured.DecodeTime.TotalMilliseconds:F1}") : "";
                previous = current;
                long idle = totals.SinceLastReceive is TimeSpan last ? (long)last.TotalSeconds : -1;
                writer.WriteLine($"[debug] Observation seconds={(long)clock.Elapsed.TotalSeconds} receivedBytes={totals.ReceivedBytes} lastReceiveSecondsAgo={idle} rectangles={current.Graphics.Rectangles} managedBytes={GC.GetTotalMemory(false)}{rates}");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal static async Task<int> ObserveAsync(RdpSession session, TimeSpan timeout, TextWriter output, TextWriter error,
        CancellationToken token, StageOutput? progress = null, bool checkAudio = false)
    {
        // The default probe sends no input and saves no pixels.
        bool logon = false, bitmap = false, audio = false;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(timeout);
        try
        {
            while (!logon || !bitmap || (checkAudio && !audio))
            {
                switch (await session.ReadEventAsync(wait.Token))
                {
                    case RdpAudioBlock block when checkAudio:
                        await session.ConfirmAudioAsync(block, wait.Token);
                        if (!audio) output.WriteLine($"PCM received {block.Format.SampleRate} Hz, {block.Format.Channels} channels.");
                        audio = true; break;
                    case RdpLogonNotification when !logon:
                        progress?.Mark(CliStage.LogonNotification);
                        logon = true; output.WriteLine("Server logon notification received."); break;
                    case RdpBitmap when !bitmap:
                        progress?.Mark(CliStage.FirstBitmap);
                        bitmap = true; output.WriteLine("First bitmap received."); break;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            error.WriteLine(checkAudio && !audio ? "Observation timed out before PCM arrived." :
                "Observation timed out before both server events were received.");
            return 3;
        }
        return 0;
    }
}
