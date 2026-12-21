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
    public RdpFailureReport? FailureReport => RdpFailureReport.FromException(this);
    /// <summary>Present only for a received Set Error Info PDU. No peer-controlled text is included.</summary>
    public uint? ServerErrorInfo { get; }
    internal RdpException(uint code) : this(RdpError.Disconnected, $"Server error info 0x{code:X8}.")
        => ServerErrorInfo = code;
    internal RdpException(RdpError error, string? detail = null)
        : base(detail is null ? $"RDP operation failed ({error})." : $"RDP operation failed ({error}). {detail}")
        => Error = error;
}

public static partial class RdpClient
{
    /// <summary>Checks X.224 NLA selection and strict TLS only. Never begins CredSSP.</summary>
    public static Task ProbeTlsAsync(string host, int port = 3389,
        IProgress<RdpStage>? progress = null, CancellationToken cancellationToken = default) =>
        ProbeTlsCoreAsync(host, null, port, progress, cancellationToken);

    /// <summary>Require standard TLS validation and a matching leaf fingerprint. Disconnect before SSPI.</summary>
    public static Task ProbePinnedTlsAsync(string host, string sha256, int port = 3389,
        IProgress<RdpStage>? progress = null, CancellationToken cancellationToken = default) =>
        ProbeTlsCoreAsync(host, sha256 ?? "", port, progress, cancellationToken);

    private static async Task ProbeTlsCoreAsync(string host, string? sha256, int port,
        IProgress<RdpStage>? progress, CancellationToken cancellationToken)
    {
        var diagnostics = new ConnectionDiagnostics(progress, null);
        progress = diagnostics;
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || port is < 1 or > 65535)
            throw diagnostics.Wrap(RdpError.Configuration);
        var timeout = new RdpClientOptions().ConnectTimeout;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            CertificateValidation.ValidatePin(sha256);
            deadline.Token.ThrowIfCancellationRequested();
            progress?.Report(RdpStage.TcpConnecting);
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
            progress?.Report(RdpStage.TcpConnected);
            await using var tls = await TlsTransport.EstablishAsync(client.GetStream(), host, timeout,
                deadline.Token, port: port, progress: progress, expectedSha256: sha256).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw diagnostics.Wrap(RdpError.Timeout); }
        catch (Exception error) when (Classify(error) is RdpError category)
        { throw diagnostics.Wrap(category, error); }
        catch (Exception error) { diagnostics.Record(error); throw; }
    }

    /// <summary>Closes the transport after the server confirms both MCS joins.</summary>
    public static async Task ProbeChannelsAsync(string host, NetworkCredential credential, RdpClientOptions options,
        int port = 3389, IProgress<RdpStage>? progress = null, CancellationToken cancellationToken = default)
    {
        var channels = await OpenAsync(host, credential, options, port, progress, (mcs, _, _, _) => Task.FromResult(mcs),
            cancellationToken).ConfigureAwait(false);
        channels.Tunnel?.Dispose();
        await channels.Stream.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task<T> OpenAsync<T>(string host, NetworkCredential? credential, RdpClientOptions options,
        int port, IProgress<RdpStage>? progress, Func<McsConnection, IPAddress, CancellationToken, ConnectionDiagnostics, Task<T>> finish,
        CancellationToken cancellationToken, IRdpRemoteGuardProvider? provider = null)
    {
        var diagnostics = new ConnectionDiagnostics(progress, options);
        progress = diagnostics;
        Stream? transport = null;
        RemoteGuardChannel? guard = null;
        Socket? socket = null, direct = null;
        ReliableTunnel? tunnel = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            if (options.KerberosOnly && Uri.CheckHostName(host) != UriHostNameType.Dns)
                throw new ArgumentException("Kerberos-only authentication requires a DNS name.");
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown || port is < 1 or > 65535 ||
                options.RemoteGuard != (provider is not null) ||
                (provider is null ? credential is null || string.IsNullOrWhiteSpace(credential.UserName) :
                    credential is not null || !host.Contains('.') || !ConnectionBroker.ValidName(host,253)))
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
                    (s, ct) => ConnectAddressAsync(s,host,port,options.AddressMode,ct), deadline.Token, options.TcpRetryDelay).ConfigureAwait(false);
                address = ((IPEndPoint)socket.LocalEndPoint!).Address;
                peer = (IPEndPoint)socket.RemoteEndPoint!;
                direct = socket;
                transport = new NetworkStream(socket, ownsSocket: true);
                socket = null;
                progress?.Report(RdpStage.TcpConnected);
            }
            (SslStream Stream, RdpConnectionSecurity Security) secured;
            if (provider is null)
            {
                secured = await CredSspClient.OpenAsync(transport, host, credential!, options, port, deadline.Token,
                    progress, value => flags = value).ConfigureAwait(false);
                transport = secured.Stream;
                progress?.Report(RdpStage.CredentialsDelegated);
            }
            else
            {
                var tls = await TlsTransport.EstablishAsync(transport, host, options.ConnectTimeout, deadline.Token,
                    port:port, progress:progress, expectedSha256:options.ServerCertificateSha256, remoteGuard:true).ConfigureAwait(false);
                transport = tls;
                if (!tls.IsEncrypted || !tls.IsSigned || tls.RemoteCertificate is null) throw new AuthenticationException();
                guard = new();
                progress?.Report(RdpStage.CredSspStarted);
                await guard.AuthenticateAsync(tls,provider,host,tls.RemoteCertificate.GetRawCertData(),progress,deadline.Token)
                    .ConfigureAwait(false);
                secured = (tls, new(tls.SslProtocol, RdpSspiPackage.Kerberos, true) { RemoteGuard = true });
                progress?.Report(RdpStage.RemoteGuardVerified);
            }
            // Extended client data blocks require EXTENDED_CLIENT_DATA_SUPPORTED.
            var offered = options.EnableReliableUdp && (flags & 1) == 0 ? options with { EnableReliableUdp = false } : options;
            if (options.ReceiveBytesPerSecond is int rate) transport = new PacedStream(transport,rate);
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
            mcs = mcs with { Peer = RdpPeerCertificate.Read(secured.Stream.RemoteCertificate!), DirectSocket = direct, Security = secured.Security, Tunnel = tunnel, Guard = guard };
            progress?.Report(RdpStage.ChannelsJoined);
            var result = await finish(mcs, address, deadline.Token, diagnostics).ConfigureAwait(false);
            tunnel = null;
            guard = null;
            transport = null; // Ownership passes to the successful caller.
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw diagnostics.Wrap(RdpError.Timeout); }
        catch (Exception error) when (Classify(error) is RdpError category)
        { throw diagnostics.Wrap(category, error); }
        catch (Exception error) { diagnostics.Record(error); throw; }
        finally
        {
            guard?.Dispose();
            // The successful path transferred ownership. Keep the original connection failure on teardown.
            try { tunnel?.Dispose(); }
            catch (Exception cleanup) when (IsCleanupError(cleanup)) { }
            if (transport is not null)
            {
                try { await transport.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) when (IsCleanupError(cleanup)) { }
            }
            socket?.Dispose();
        }
    }

    // This loop ends before X.224, TLS or SSPI. A failed handshake can never repeat a credential attempt.
    internal static async Task<Socket> ConnectTcpAsync(int retries, IProgress<RdpStage>? progress,
        Func<Socket, CancellationToken, ValueTask> connect, CancellationToken token, TimeSpan? initialDelay = null)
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
                await Task.Delay((initialDelay ?? TimeSpan.FromMilliseconds(250)) * (1 << attempt), token).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    internal static bool IsCleanupError(Exception error) =>
        error is IOException or ObjectDisposedException or SocketException or OperationCanceledException;

    internal static string? SafeDetail(Exception error) =>
        error is InvalidDataException invalid ? SessionActivation.Detail(invalid) :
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
