using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SuirenSDK.RDP;

/// <summary>Allow one exact destination and optional gateway. No suffix matching or automatic redirects.</summary>
public sealed record RdpConnectionPolicy(string Host,int Port=3389)
{
    public string? GatewayHost { get; init; }
    public int GatewayPort { get; init; } = 443;
    public bool RequireKerberos { get; init; } = true;
    public bool AllowDevices { get; init; }
    public bool AllowApplicationChannels { get; init; }
    public bool AllowClipboard { get; init; }
    public override string ToString()=>nameof(RdpConnectionPolicy);

    public void Validate(string host,int port,RdpClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (Uri.CheckHostName(host)==UriHostNameType.Unknown || port is <1 or >65535 ||
            !StringComparer.OrdinalIgnoreCase.Equals(host,Host) || port!=Port ||
            !StringComparer.OrdinalIgnoreCase.Equals(options.Gateway?.Host,GatewayHost) ||
            options.Gateway!=null && options.Gateway.Port!=GatewayPort ||
            options.OnRevocationUnavailable!=null || options.OnSelfSignedCertificate!=null ||
            RequireKerberos && (!options.KerberosOnly || Uri.CheckHostName(host)!=UriHostNameType.Dns) ||
            !AllowDevices && (options.Devices!=null || options.EnableAudioInput) ||
            !AllowApplicationChannels && options.ApplicationChannels != null ||
            !AllowClipboard && (options.EnableClipboardText || options.ComplexClipboard))
            throw new RdpException(RdpError.Configuration,"Connection policy rejected the request.");
    }
}

public sealed record RdpPeerCertificate(string Sha256, DateTimeOffset NotBefore, DateTimeOffset NotAfter)
{
    public override string ToString()=>nameof(RdpPeerCertificate);
    internal static RdpPeerCertificate Read(X509Certificate certificate)
    {
        using var copy=X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return new(copy.GetCertHashString(HashAlgorithmName.SHA256),copy.NotBefore.ToUniversalTime(),copy.NotAfter.ToUniversalTime());
    }
}

public sealed partial class RdpSession
{
    public RdpPeerCertificate? PeerCertificate => share.Mcs.Peer;
}

public static partial class RdpClient
{
    /// <summary>Validate before contacting the application's credential provider.
    /// No profile-driven security exceptions, credential storage or fallback identities.</summary>
    public static async Task<RdpSession> ConnectAuthorizedAsync(string host,int port,RdpClientOptions options,
        RdpConnectionPolicy policy,Func<CancellationToken,ValueTask<NetworkCredential>> acquire,
        IProgress<RdpStage>? progress=null,CancellationToken cancellationToken=default)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(policy);
            ArgumentNullException.ThrowIfNull(acquire);
            policy.Validate(host,port,options);
            cancellationToken.ThrowIfCancellationRequested();
            if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            var credential=await acquire(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return await ConnectAsync(host,credential,options,port,progress,cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (RdpFailureReport.FromException(error) == null)
                new ConnectionDiagnostics(progress, options).Record(error);
            throw;
        }
    }
}
