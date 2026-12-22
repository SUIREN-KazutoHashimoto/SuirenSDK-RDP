namespace SuirenSDK.RDP;

public enum RdpDisconnectReason
{
    LocalClose, Cancelled, TransportLost, Timeout, ServerDisconnect, ServerLogoff,
    IdleTimeout, LogonTimeout, SessionReplaced, ServerResourceLimit, AccessDenied,
    ServerError, ProtocolError, LocalError
}

/// <summary>Terminal status of one connection. Contains no server strings or reconnect credentials.</summary>
public sealed record RdpTermination(RdpDisconnectReason Reason, uint? ServerErrorInfo)
{
    internal static RdpTermination From(Exception error)
    {
        uint? code = (error as RdpException)?.ServerErrorInfo;
        var reason = error switch
        {
            OperationCanceledException => RdpDisconnectReason.Cancelled,
            ProviderDisconnectException => RdpDisconnectReason.ServerDisconnect,
            _ when code.HasValue => code.Value switch // MS-RDPBCGR, Set Error Info PDU
            {
                1 or 11 => RdpDisconnectReason.ServerDisconnect,
                2 or 12 => RdpDisconnectReason.ServerLogoff,
                3 => RdpDisconnectReason.IdleTimeout,
                4 => RdpDisconnectReason.LogonTimeout,
                5 => RdpDisconnectReason.SessionReplaced,
                6 => RdpDisconnectReason.ServerResourceLimit,
                7 or 9 => RdpDisconnectReason.AccessDenied,
                _ => RdpDisconnectReason.ServerError
            },
            _ => ((error as RdpException)?.Error ?? RdpClient.Classify(error)) switch
            {
                RdpError.Timeout => RdpDisconnectReason.Timeout,
                RdpError.Connection or RdpError.Disconnected => RdpDisconnectReason.TransportLost,
                RdpError.InvalidMessage or RdpError.Unsupported or RdpError.Negotiation => RdpDisconnectReason.ProtocolError,
                _ => RdpDisconnectReason.LocalError
            }
        };
        return new(reason, code);
    }
}

internal sealed class ProviderDisconnectException() : EndOfStreamException("MCS provider disconnected.");

public sealed partial class RdpSession
{
    private readonly TaskCompletionSource<RdpTermination> completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>First observed termination. Keep reading events to detect a remote close. Await disposal for transport cleanup.</summary>
    public Task<RdpTermination> Completion => completion.Task;

    private readonly object terminationGate = new();
    private bool BeginClose(RdpTermination status, Exception? error = null,
        RdpFailureOperation operation = RdpFailureOperation.Send, string? receive = null,
        int? type = null, string? channel = null, BitmapCheck? bitmapCheck = null)
    {
        lock (terminationGate)
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return false;
            Volatile.Write(ref endedAt, System.Diagnostics.Stopwatch.GetTimestamp());
            if (error != null) diagnostics.Record(error, operation, status, receive, type, channel, bitmapCheck: bitmapCheck);
            completion.TrySetResult(status);
            return true;
        }
    }

    // Under the writer gate. A simultaneous receive can still own the channel state,
    // so it will release that data itself after exiting the reader gate.
    private void ReleaseWriter()
    {
        writeGate.Release();
        if (IsClosed) ReleaseReceivedData();
    }

    // Never wait for a reader from a progress callback. The last reader also tries this after releasing its gate.
    private void ReleaseReceivedData()
    {
        if (!IsClosed || !readGate.Wait(0)) return;
        try
        {
            pending.Clear();
            share.Mcs.Guard?.Dispose();
            if (writeGate.Wait(0))
            {
                try
                {
                    outputAudio?.Clear();
                    inputAudio?.Clear();
                    pressedKeys.Clear();
                    devices = null;
                    deviceDynamic = null;
                }
                finally { writeGate.Release(); }
            }
            ResetGraphics(null);
            fastUpdates = null;
            pointers = null;
            assemblies.Clear();
            graphicsChannel?.Clear();
            reader.Clear();
        }
        finally { readGate.Release(); }
    }
}
