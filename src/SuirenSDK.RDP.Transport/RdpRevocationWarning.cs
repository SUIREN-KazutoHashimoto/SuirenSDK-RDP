using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SuirenSDK.RDP;

public enum RdpCertificateDecision { Cancel, ContinueOnce }

/// <summary>Details of the server certificate being checked on this connection.</summary>
public sealed record RdpRevocationWarning(string Host, int Port, string Issuer,
    DateTimeOffset ExpiresAt, string Sha256Fingerprint)
{
    public override string ToString() => nameof(RdpRevocationWarning);
}

/// <summary>Identity claimed by an untrusted self-signed server, for a single interactive decision.</summary>
public sealed record RdpSelfSignedWarning(string Host, int Port, string CertificateName, bool NameMismatch,
    DateTimeOffset ExpiresAt, string Sha256Fingerprint)
{
    public override string ToString() => nameof(RdpSelfSignedWarning);
}

internal sealed class CertificateValidation(string host, int port,
    Func<RdpRevocationWarning, CancellationToken, RdpCertificateDecision>? decide, CancellationToken token,
    Func<RdpSelfSignedWarning, CancellationToken, RdpCertificateDecision>? selfSigned = null, string? expectedSha256 = null)
{
    internal static void ValidatePin(string? value)
    {
        if (value is not null && (value.Length != 64 || !value.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("Expected a SHA-256 certificate fingerprint.");
    }

    internal TlsPromptStatus PromptStatus { get; private set; } = TlsPromptStatus.Strict;
    internal bool Mismatch { get; private set; }
    internal bool Declined { get; private set; }
    internal SslPolicyErrors PolicyErrors { get; private set; }
    internal X509ChainStatusFlags ChainErrors { get; private set; }

    internal bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        // Retain only local flags. Never keep the peer's certificate or OS status text.
        PromptStatus = expectedSha256 != null || (selfSigned == null && decide == null)
            ? TlsPromptStatus.Strict : TlsPromptStatus.Ineligible;
        PolicyErrors = errors;
        ChainErrors = chain is null ? X509ChainStatusFlags.NoError : Flags(chain.ChainStatus);
        if (token.IsCancellationRequested || certificate is null) return false;
        if (expectedSha256 is not null)
        {
            if (errors != SslPolicyErrors.None || ChainErrors != X509ChainStatusFlags.NoError) return false;
            ValidatePin(expectedSha256);
            Mismatch = !CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256),
                Convert.FromHexString(expectedSha256));
            return !Mismatch;
        }
        if (errors == SslPolicyErrors.None) return ChainErrors == X509ChainStatusFlags.NoError;
        if (chain is null || chain.ChainElements.Count == 0) return false;

        var leaf = chain.ChainElements[0];
        if (!leaf.Certificate.RawDataMemory.Span.SequenceEqual(certificate.GetRawCertData())) return false;
        if (chain.ChainElements.Count == 1)
        {
            if (selfSigned is null)
            {
                if (decide != null) PromptStatus = TlsPromptStatus.SelfSignedNotConfigured;
                return false;
            }
            if (!CanPromptSelfSigned(errors, ChainErrors, Flags(leaf.ChainElementStatus)) ||
                !SelfSignedCertificate.Verify(leaf.Certificate)) return false;

            var server = new RdpSelfSignedWarning(host, port,
                leaf.Certificate.GetNameInfo(X509NameType.DnsName, false),
                errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch),
                leaf.Certificate.NotAfter.ToUniversalTime(),
                leaf.Certificate.GetCertHashString(HashAlgorithmName.SHA256));
            return Confirm(server, selfSigned);
        }

        if (decide is null)
        {
            if (selfSigned != null) PromptStatus = TlsPromptStatus.RevocationNotConfigured;
            return false;
        }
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

    internal bool Confirm(RdpRevocationWarning warning) => Confirm(warning, decide);

    private bool Confirm<T>(T warning, Func<T, CancellationToken, RdpCertificateDecision>? callback)
    {
        if (callback is null || token.IsCancellationRequested) return false;
        try
        {
            Declined = callback(warning, token) != RdpCertificateDecision.ContinueOnce;
            if (!Declined) PromptStatus = TlsPromptStatus.Approved;
            return !Declined && !token.IsCancellationRequested;
        }
        catch (Exception)
        {
            PromptStatus = TlsPromptStatus.HandlerFailed;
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

    internal static bool CanPromptSelfSigned(SslPolicyErrors errors, X509ChainStatusFlags chain,
        X509ChainStatusFlags leaf) =>
        (errors & ~SslPolicyErrors.RemoteCertificateNameMismatch) == SslPolicyErrors.RemoteCertificateChainErrors &&
        chain == X509ChainStatusFlags.UntrustedRoot && leaf == X509ChainStatusFlags.UntrustedRoot;

    internal static bool CanPrompt(SslPolicyErrors errors, X509ChainStatusFlags chain,
        X509ChainStatusFlags leaf, X509ChainStatusFlags issuers)
    {
        const X509ChainStatusFlags offline =
            X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;
        return errors == SslPolicyErrors.RemoteCertificateChainErrors &&
            chain == offline && leaf == offline && issuers == X509ChainStatusFlags.NoError;
    }
}
