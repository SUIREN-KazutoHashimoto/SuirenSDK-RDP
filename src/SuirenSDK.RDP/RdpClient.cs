using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace SuirenSDK.RDP;

public enum RdpError { Configuration, Connection, Timeout, TlsValidation, Authentication, Negotiation, Unsupported, InvalidMessage, Disconnected }
public sealed class RdpException : IOException
{
    public RdpError Error { get; }
    /// <summary>Present only for a received Set Error Info PDU. No peer-controlled text is included.</summary>
    public uint? ServerErrorInfo { get; }
    internal RdpException(uint code) : this(RdpError.Disconnected, $"Server error info 0x{code:X8}.")
        => ServerErrorInfo = code;
    internal RdpException(RdpError error, string? detail = null)
        : base(detail is null ? $"RDP operation failed ({error})." : $"RDP operation failed ({error}). {detail}")
        => Error = error;
}

// Only local protocol diagnostics may be included in CLI errors. OS and peer text stays private.
internal sealed class RdpUnsupportedException(string detail) : NotSupportedException(detail);

internal sealed class RdpTlsException(SslPolicyErrors policy, X509ChainStatusFlags chain)
    : AuthenticationException(policy == SslPolicyErrors.None && chain == X509ChainStatusFlags.NoError
        ? "TLS handshake failed without a certificate policy error."
        : $"Policy={policy}. Chain={chain}.");

public enum RdpStage
{
    TcpConnected, CredentialsDelegated, ChannelsJoined, SessionActive,
    TcpConnecting, NlaSelected, TlsEstablished, CredSspStarted, ServerBindingVerified,
    McsConnectConfirmed, McsUserAttached, ClientInfoSent, LicenseAccepted, CapabilitiesReceived,
    FirstSessionData, FirstBitmapPdu, FastPathOutputAdvertised, FirstFastPathPdu,
    KerberosSelected, NtlmSelected, OtherSspiPackage, TcpRetrying,
    ReliableUdpConnecting, ReliableUdpReady, ReliableUdpUnavailable, FirstReliableUdpData,
    GatewayConnecting, GatewayAuthenticationRequested, GatewayTunnelCreated, GatewayChannelReady
}

public static partial class RdpClient
{
    /// <summary>Checks X.224 NLA selection and strict TLS only. Never begins CredSSP.</summary>
    public static async Task ProbeTlsAsync(string host, int port = 3389,
        IProgress<RdpStage>? progress = null, CancellationToken cancellationToken = default)
    {
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || port is < 1 or > 65535)
            throw new RdpException(RdpError.Configuration);
        var timeout = new RdpClientOptions().ConnectTimeout;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            progress?.Report(RdpStage.TcpConnecting);
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
            progress?.Report(RdpStage.TcpConnected);
            await using var tls = await TlsTransport.EstablishAsync(client.GetStream(), host, timeout,
                deadline.Token, port: port, progress: progress).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new RdpException(RdpError.Timeout); }
        catch (Exception error) when (Classify(error) is RdpError category)
        { throw new RdpException(category, SafeDetail(error)); }
    }

    /// <summary>Closes the transport after the server confirms both MCS joins.</summary>
    public static async Task ProbeChannelsAsync(string host, NetworkCredential credential, RdpClientOptions options,
        int port = 3389, IProgress<RdpStage>? progress = null, CancellationToken cancellationToken = default)
    {
        var channels = await OpenAsync(host, credential, options, port, progress, (mcs, _, _) => Task.FromResult(mcs),
            cancellationToken).ConfigureAwait(false);
        channels.Tunnel?.Dispose();
        await channels.Stream.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task<T> OpenAsync<T>(string host, NetworkCredential credential, RdpClientOptions options,
        int port, IProgress<RdpStage>? progress, Func<McsConnection, IPAddress, CancellationToken, Task<T>> finish,
        CancellationToken cancellationToken)
    {
        Stream? transport = null;
        Socket? socket = null;
        ReliableTunnel? tunnel = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown || port is < 1 or > 65535 ||
                credential is null || string.IsNullOrWhiteSpace(credential.UserName))
                throw new ArgumentException("Invalid connection settings.");
            cancellationToken.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            deadline.CancelAfter(options.ConnectTimeout);
            IPAddress address;
            IPEndPoint? peer = null;
            byte flags = 0;
            if (options.Gateway is not null)
            {
                transport = await GatewayStream.OpenAsync(options, host, port, progress, deadline.Token).ConfigureAwait(false);
                // Do not disclose a local adapter address to a remote resource.
                address = IPAddress.Any;
            }
            else
            {
                socket = await ConnectTcpAsync(options.TcpRetryCount, progress,
                    (s, ct) => s.ConnectAsync(host, port, ct), deadline.Token).ConfigureAwait(false);
                address = ((IPEndPoint)socket.LocalEndPoint!).Address;
                peer = (IPEndPoint)socket.RemoteEndPoint!;
                transport = new NetworkStream(socket, ownsSocket: true);
                socket = null;
                progress?.Report(RdpStage.TcpConnected);
            }
            var secured = await CredSspClient.OpenAsync(transport, host, credential, options, port, deadline.Token, progress, value => flags = value)
                .ConfigureAwait(false);
            transport = secured.Stream;
            progress?.Report(RdpStage.CredentialsDelegated);
            // Extended client data blocks require EXTENDED_CLIENT_DATA_SUPPORTED.
            var offered = options.EnableReliableUdp && (flags & 1) == 0 ? options with { EnableReliableUdp = false } : options;
            var mcs = await McsConnection.OpenAsync(transport, offered, deadline.Token, progress).ConfigureAwait(false);
            if (options.EnableReliableUdp)
            {
                if (peer is not null && mcs.MessageChannel != 0 && (mcs.Transports & 1) != 0)
                {
                    byte[] primary = secured.Stream.RemoteCertificate!.GetRawCertData();
                    tunnel = ReliableTunnel.ForPeer(peer, host, primary, progress);
                }
                else progress?.Report(RdpStage.ReliableUdpUnavailable);
            }
            mcs = mcs with { Security = secured.Security, Tunnel = tunnel };
            progress?.Report(RdpStage.ChannelsJoined);
            var result = await finish(mcs, address, deadline.Token).ConfigureAwait(false);
            tunnel = null;
            transport = null; // Ownership passes to the successful caller.
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new RdpException(RdpError.Timeout); }
        catch (Exception error) when (Classify(error) is RdpError category)
        { throw new RdpException(category, SafeDetail(error)); }
        finally
        {
            tunnel?.Dispose();
            if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
            socket?.Dispose();
        }
    }

    // This loop ends before X.224, TLS or SSPI. A failed handshake can never repeat a credential attempt.
    internal static async Task<Socket> ConnectTcpAsync(int retries, IProgress<RdpStage>? progress,
        Func<Socket, CancellationToken, ValueTask> connect, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(RdpStage.TcpConnecting);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await connect(socket, token).ConfigureAwait(false);
                return socket;
            }
            catch (SocketException ex) when (attempt < retries && ex.SocketErrorCode is
                SocketError.TimedOut or SocketError.ConnectionRefused or SocketError.ConnectionReset or
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown)
            {
                socket.Dispose();
                progress?.Report(RdpStage.TcpRetrying);
                await Task.Delay(250 << attempt, token).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    private static string? SafeDetail(Exception error) =>
        error is RdpTlsException or RdpUnsupportedException ? error.Message : null;

    internal static RdpError? Classify(Exception error) => error switch
    {
        RdpBrokerReferralException => null,
        RdpException => null, // Already classified. Preserve the numeric server status.
        ArgumentException => RdpError.Configuration,
        RdpTlsException => RdpError.TlsValidation,
        AuthenticationException => RdpError.Authentication,
        RdpNegotiationException => RdpError.Negotiation,
        NotSupportedException => RdpError.Unsupported,
        TimeoutException => RdpError.Timeout,
        InvalidDataException => RdpError.InvalidMessage,
        EndOfStreamException => RdpError.Disconnected,
        SocketException or IOException => RdpError.Connection,
        _ => null
    };
}
