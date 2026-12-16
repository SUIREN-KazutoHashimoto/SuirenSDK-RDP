using SuirenSDK.RDP;

internal static class SessionProbe
{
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
