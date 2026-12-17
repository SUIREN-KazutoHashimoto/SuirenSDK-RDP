using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace SuirenSDK.RDP;

/// <summary>Establishes the transport for CredSSP; it never accepts or delegates credentials.</summary>
internal static class TlsTransport
{
    internal static async ValueTask<SslStream> EstablishAsync(Stream transport, string targetHost,
        TimeSpan timeout, CancellationToken cancellationToken = default,
        Func<RdpRevocationWarning, CancellationToken, RdpCertificateDecision>? onRevocationUnavailable = null,
        int port = 3389, IProgress<RdpStage>? progress = null,
        Func<RdpSelfSignedWarning, CancellationToken, RdpCertificateDecision>? onSelfSignedCertificate = null,
        Action<byte>? negotiatedFlags = null, string? collection = null, string? expectedSha256 = null, bool remoteGuard = false)
    {
        ArgumentNullException.ThrowIfNull(transport);
        CertificateValidation.ValidatePin(expectedSha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHost);
        if (Uri.CheckHostName(targetHost) == UriHostNameType.Unknown)
            throw new ArgumentException("Use a DNS name or IP address, not a URL.", nameof(targetHost));
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(timeout));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var prompt = new CertificateValidation(targetHost, port, onRevocationUnavailable, deadline.Token,
            onSelfSignedCertificate, expectedSha256);
        var tls = new SslStream(transport, leaveInnerStreamOpen: false);
        try
        {
            // Write/read using the plain stream only for X.224 security negotiation.
            deadline.Token.ThrowIfCancellationRequested();
            var request = ConnectionBroker.ConnectionRequest(collection);
            if (remoteGuard)
            {
                if (expectedSha256 is null || collection is not null || onSelfSignedCertificate is not null || onRevocationUnavailable is not null)
                    throw new ArgumentException("Remote Credential Guard requires pinned direct TLS.");
                request[^7] = 2; // REDIRECTED_AUTHENTICATION_MODE_REQUIRED
            }
            await transport.WriteAsync(request, deadline.Token).ConfigureAwait(false);
            await transport.FlushAsync(deadline.Token).ConfigureAwait(false);
            var selection = await SecurityNegotiation.ReadConfirmAsync(transport, deadline.Token).ConfigureAwait(false);
            if (remoteGuard && (selection.ServerFlags & 0x10) == 0)
                throw new RdpNegotiationException("The server does not support Remote Credential Guard.");
            negotiatedFlags?.Invoke(selection.ServerFlags);

            progress?.Report(RdpStage.NlaSelected);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                AllowTlsResume = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                EncryptionPolicy = EncryptionPolicy.RequireEncryption,
                CertificateRevocationCheckMode = X509RevocationMode.Online,
                AllowRenegotiation = false,
                RemoteCertificateValidationCallback = prompt.Validate
            }, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            progress?.Report(RdpStage.TlsEstablished);
            return tls;
        }
        catch (AuthenticationException)
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new TimeoutException("RDP TLS verification timed out.");
            if (prompt.Declined) throw new OperationCanceledException("Server certificate declined.");
            throw new RdpTlsException(prompt.PolicyErrors, prompt.ChainErrors, prompt.Mismatch, prompt.PromptStatus);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException("The RDP security negotiation or TLS handshake timed out.", error);
        }
        catch
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
