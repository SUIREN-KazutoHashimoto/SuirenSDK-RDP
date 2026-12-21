using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace SuirenSDK.RDP;

internal enum TlsPromptStatus { Strict, Ineligible, SelfSignedNotConfigured, RevocationNotConfigured, HandlerFailed, Approved }

internal sealed class RdpTlsException(SslPolicyErrors policy, X509ChainStatusFlags chain, bool mismatch = false,
    TlsPromptStatus prompt = TlsPromptStatus.Strict)
    : AuthenticationException(mismatch ? "The server certificate does not match the configured SHA-256 fingerprint." :
        policy == SslPolicyErrors.None && chain == X509ChainStatusFlags.NoError
        ? "TLS handshake failed without a certificate policy error."
        : $"Policy={policy}. Chain={chain}. CertificatePrompt={prompt}.")
{
    internal SslPolicyErrors Policy { get; } = policy;
    internal X509ChainStatusFlags Chain { get; } = chain;
    internal bool Mismatch { get; } = mismatch;
}

public enum RdpStage
{
    TcpConnected, CredentialsDelegated, ChannelsJoined, SessionActive,
    TcpConnecting, NlaSelected, TlsEstablished, CredSspStarted, ServerBindingVerified,
    McsConnectConfirmed, McsUserAttached, ClientInfoSent, LicenseAccepted, CapabilitiesReceived,
    FirstSessionData, FirstBitmapPdu, FastPathOutputAdvertised, FirstFastPathPdu,
    KerberosSelected, NtlmSelected, OtherSspiPackage, TcpRetrying,
    ReliableUdpConnecting, ReliableUdpReady, ReliableUdpUnavailable, FirstReliableUdpData,
    GatewayConnecting, GatewayAuthenticationRequested, GatewayTunnelCreated, GatewayChannelReady, RemoteGuardVerified,
    ActivationRequestsSent, MonitorLayoutReceived, ServerSynchronized, ControlCooperated, ControlGranted, FontMapReceived
}
