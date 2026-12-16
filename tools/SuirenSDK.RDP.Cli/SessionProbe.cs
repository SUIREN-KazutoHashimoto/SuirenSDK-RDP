using SuirenSDK.RDP;

internal static class SessionProbe
{
    // Start the observation window only after positive logon and desktop evidence.
    // Idle desktops need not send updates. This measures observed disconnects, not end-to-end latency.
    internal static async Task MonitorAsync(RdpSession session, TimeSpan duration, TextWriter output, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(duration);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long rectangles = 0, reactivations = 0;
        bool inactive = false;
        output.WriteLine("Observing the session without sending input.");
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
            output.WriteLine($"Observation ended. Seconds {(long)clock.Elapsed.TotalSeconds}, rectangles {rectangles}, reactivations {reactivations}.");
        }
    }

    internal static async Task<int> ObserveAsync(RdpSession session, TimeSpan timeout, TextWriter output, TextWriter error,
        CancellationToken token, StageOutput? progress = null)
    {
        // The default probe sends no input and saves no pixels.
        bool logon = false, bitmap = false;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(timeout);
        try
        {
            while (!logon || !bitmap)
            {
                switch (await session.ReadEventAsync(wait.Token))
                {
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
            error.WriteLine("Observation timed out before both server events were received.");
            return 3;
        }
        return 0;
    }
}
