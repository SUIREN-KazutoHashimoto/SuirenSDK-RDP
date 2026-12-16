using System.Security.Authentication;

namespace SuirenSDK.RDP;

public enum RdpSspiPackage { Other, Kerberos, Ntlm }

/// <summary>Negotiated transport and SSPI properties. These do not establish Windows desktop logon.</summary>
public sealed record RdpConnectionSecurity(SslProtocols TlsProtocol, RdpSspiPackage Package, bool IsMutuallyAuthenticated)
{
    /// <summary>The trusted platform provider confirmed protected authentication. No desktop logon is implied.</summary>
    public bool RemoteGuard { get; internal init; }
    internal static RdpSspiPackage Classify(string? name) =>
        string.Equals(name, "Kerberos", StringComparison.OrdinalIgnoreCase) ? RdpSspiPackage.Kerberos :
        string.Equals(name, "NTLM", StringComparison.OrdinalIgnoreCase) ? RdpSspiPackage.Ntlm : RdpSspiPackage.Other;
}
