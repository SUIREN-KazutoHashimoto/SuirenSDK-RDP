using System.Net;
using System.Net.NetworkInformation;

namespace SuirenSDK.RDP;

/// <summary>For one explicitly requested recovery. Never stores credentials or retries SSPI.</summary>
public sealed record RdpRecoveryPolicy
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan StabilizationDelay { get; init; } = TimeSpan.FromSeconds(1);
    public Func<CancellationToken, Task>? WaitForNetworkAsync { get; init; }
    public override string ToString() => nameof(RdpRecoveryPolicy);

    internal async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> open, CancellationToken token)
    {
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromMinutes(10) ||
            StabilizationDelay < TimeSpan.Zero || StabilizationDelay >= Timeout)
            throw new ArgumentOutOfRangeException(nameof(Timeout));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Timeout);
        var ct = deadline.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (WaitForNetworkAsync != null)
                await WaitForNetworkAsync(ct).WaitAsync(ct).ConfigureAwait(false);
            else
                while (!NetworkInterface.GetIsNetworkAvailable())
                    await Task.Delay(500,ct).ConfigureAwait(false);
            await Task.Delay(StabilizationDelay,ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return await open(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new ConnectionDiagnostics(null, null).Wrap(RdpError.Timeout);
        }
    }
}

public sealed partial class RdpSessionManager
{
    /// <summary>After transport loss, wait for network readiness, request new credentials once and
    /// establish a replacement session. Resume reading events on the returned instance.</summary>
    public Task<RdpSession> RecoverAsync(Guid id, RdpClientOptions options, RdpRecoveryPolicy policy,
        Func<CancellationToken, ValueTask<NetworkCredential>> acquire, IProgress<RdpStage>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(acquire);
        options.Validate();
        return ReplaceAsync(id,(previous, token) =>
        {
            previous.ValidateRecovery(options);
            return policy.RunAsync(async ct =>
            {
                var credentials = await acquire(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return await previous.ReconnectAsync(credentials,options,progress,ct).ConfigureAwait(false);
            },token);
        },cancellationToken);
    }
}

public sealed partial class RdpSession
{
    // Retain only routing metadata for comparison, not gateway credential providers.
    private readonly string? gatewayHost;
    private readonly int? gatewayPort;
    private readonly Uri? gatewayProxy;
    private readonly string? gatewayPin, gatewayClientHash;

    internal void ValidateRecovery(RdpClientOptions next)
    {
        if (!IsClosed || host is null || options.RemoteGuard ||
            options.ViewOnly && !next.ViewOnly || options.BlockWindowsKeys && !next.BlockWindowsKeys ||
            options.KerberosOnly && !next.KerberosOnly ||
            options.RequireKerberosForDelegation && !next.RequireKerberosForDelegation ||
            options.ServerCertificateSha256 is not null &&
                !StringComparer.OrdinalIgnoreCase.Equals(options.ServerCertificateSha256,next.ServerCertificateSha256) ||
            next.OnRevocationUnavailable != null || next.OnSelfSignedCertificate != null ||
            !StringComparer.OrdinalIgnoreCase.Equals(gatewayHost,next.Gateway?.Host) ||
            gatewayPort != next.Gateway?.Port || gatewayProxy != next.Gateway?.Proxy ||
            gatewayClientHash != next.Gateway?.ClientCertificate?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256) ||
            options.AddressMode != next.AddressMode || gatewayPin != null &&
            !StringComparer.OrdinalIgnoreCase.Equals(gatewayPin,next.Gateway?.ServerCertificateSha256) ||
            options.CollectionName != next.CollectionName || options.BrokerSessionId != next.BrokerSessionId ||
            !(options.ApplicationChannels?.Names ?? []).SequenceEqual(next.ApplicationChannels?.Names ?? []) ||
            options.RemoteAppAlias != next.RemoteAppAlias)
            throw new InvalidOperationException("Recovery requires the same route and strict authentication.");
    }
}
