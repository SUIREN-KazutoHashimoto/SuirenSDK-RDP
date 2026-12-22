using System.Net;

namespace SuirenSDK.RDP;

public sealed record RdpSessionDeactivated : RdpEvent;
public sealed record RdpSessionReactivated(RdpSessionInfo Info) : RdpEvent;

public sealed partial class RdpSession
{
    private readonly RdpClientOptions options;
    private readonly string? host;
    private readonly int port;
    private volatile bool deactivated;
    public bool IsClosed => Volatile.Read(ref closed) != 0;
    public bool IsActive => !IsClosed && !deactivated;

    private sealed class InactiveSessionException() : InvalidOperationException("The active desktop changed.");

    /// <summary>Start one fresh TLS/NLA connection to the same endpoint after closure. Never replays credentials or input.</summary>
    public Task<RdpSession> ReconnectAsync(NetworkCredential credential, RdpClientOptions options,
        IProgress<RdpStage>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!IsClosed || host is null) throw new InvalidOperationException("Close the original connection first.");
        if (this.options.ViewOnly && !options.ViewOnly || this.options.BlockWindowsKeys && !options.BlockWindowsKeys ||
            this.options.RemoteGuard || this.options.KerberosOnly && !options.KerberosOnly ||
            this.options.ServerCertificateSha256 is not null && options.ServerCertificateSha256 is null)
            throw new InvalidOperationException("A reconnect cannot remove the original connection protections.");
        return RdpClient.ConnectAsync(host, credential, options, port, progress, cancellationToken);
    }

    private async ValueTask<RdpEvent> DeactivateAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        var body = new PacketReader(payload);
        body.Take(4);
        if (body.U16() != share.ServerId) throw new InvalidDataException("Invalid activation source.");
        if (body.Remaining != 0)
        {
            body.U32(); // shareId field is ignored per MS-RDPBCGR.
            body.Take(body.U16());
            body.End();
        }
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            deactivated = true;
            diagnostics.Note(RdpDiagnosticKind.Deactivated);
            pressedKeys.Clear();
            pointers = null;
            ResetGraphics(null);
            receivedBitmap = false;
            return new RdpSessionDeactivated();
        }
        finally { ReleaseWriter(); }
    }

    private async ValueTask<RdpEvent> ReactivateAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(options.ConnectTimeout);
        try
        {
            var demand = await reader.NextActivationAsync(deadline.Token, awaitingDemand: true).ConfigureAwait(false);
            for (int i = 0; demand.Span[2] == 0x17; i++)
            {
                // Preserve the terminal code even between Deactivate All and Demand Active.
                if (share.ReadData(demand).Type != 47 || i >= 4)
                    throw new InvalidDataException("Expected Demand Active.");
                demand = await reader.NextActivationAsync(deadline.Token, awaitingDemand: true).ConfigureAwait(false);
            }
            await writeGate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                ThrowIfClosed();
                share = await SessionActivation.ActivateAsync(share.Mcs, reader, options, demand, deadline.Token,
                    progress).ConfigureAwait(false);
                ResetGraphics(share.Info);
                if (share.Info.ReceivePointerUpdates) pointers = new();
                diagnostics.Activated(share.Info, share.Mcs.Security, true);
                deactivated = false;
                return new RdpSessionReactivated(share.Info);
            }
            finally { ReleaseWriter(); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new RdpException(RdpError.Timeout);
        }
    }
}
