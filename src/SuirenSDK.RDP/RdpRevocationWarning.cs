using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SuirenSDK.RDP;

public enum RdpCertificateDecision { Cancel, ContinueOnce }

/// <summary>Details of the server certificate being checked on this connection.</summary>
public sealed record RdpRevocationWarning(string Host, int Port, string Issuer,
    DateTimeOffset ExpiresAt, string Sha256Fingerprint);

internal sealed class RevocationPrompt(string host, int port,
    Func<RdpRevocationWarning, CancellationToken, RdpCertificateDecision>? decide, CancellationToken token)
{
    internal bool Declined { get; private set; }
    internal SslPolicyErrors PolicyErrors { get; private set; }
    internal X509ChainStatusFlags ChainErrors { get; private set; }

    internal bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        // Retain only local flags. Never keep the peer's certificate or OS status text.
        PolicyErrors = errors;
        ChainErrors = chain is null ? X509ChainStatusFlags.NoError : Flags(chain.ChainStatus);
        if (token.IsCancellationRequested || certificate is null) return false;
        if (errors == SslPolicyErrors.None) return ChainErrors == X509ChainStatusFlags.NoError;
        if (decide is null || chain is null || chain.ChainElements.Count < 2) return false;

        var leaf = chain.ChainElements[0];
        if (!leaf.Certificate.Equals(certificate)) return false;
        var issuerErrors = X509ChainStatusFlags.NoError;
        for (int i = 1; i < chain.ChainElements.Count; i++)
            issuerErrors |= Flags(chain.ChainElements[i].ChainElementStatus);

        if (!CanPrompt(errors, ChainErrors, Flags(leaf.ChainElementStatus), issuerErrors))
            return false;

        var warning = new RdpRevocationWarning(host, port,
            chain.ChainElements[1].Certificate.GetNameInfo(X509NameType.SimpleName, false),
            leaf.Certificate.NotAfter.ToUniversalTime(),
            leaf.Certificate.GetCertHashString(HashAlgorithmName.SHA256));
        return Confirm(warning);
    }

    internal bool Confirm(RdpRevocationWarning warning)
    {
        if (decide is null || token.IsCancellationRequested) return false;
        try
        {
            Declined = decide(warning, token) != RdpCertificateDecision.ContinueOnce;
            return !Declined && !token.IsCancellationRequested;
        }
        catch (Exception)
        {
            // Never let a failed UI authorize TLS or propagate arbitrary UI text.
            return false;
        }
    }

    private static X509ChainStatusFlags Flags(X509ChainStatus[] statuses)
    {
        var result = X509ChainStatusFlags.NoError;
        foreach (var status in statuses) result |= status.Status;
        return result;
    }

    internal static bool CanPrompt(SslPolicyErrors errors, X509ChainStatusFlags chain,
        X509ChainStatusFlags leaf, X509ChainStatusFlags issuers)
    {
        const X509ChainStatusFlags offline =
            X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;
        return errors == SslPolicyErrors.RemoteCertificateChainErrors &&
            chain == offline && leaf == offline && issuers == X509ChainStatusFlags.NoError;
    }
}
