using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace SuirenSDK.RDP;

public enum RdpError { Configuration, Connection, Timeout, TlsValidation, Authentication, Negotiation, Unsupported, InvalidMessage, Disconnected }
public sealed class RdpException : IOException
{
    public RdpError Error { get; }
    internal RdpException(RdpError error, string? detail = null)
        : base(detail is null ? $"RDP operation failed ({error})." : $"RDP operation failed ({error}). {detail}")
        => Error = error;
}

// Only local protocol diagnostics may be included in CLI errors. OS and peer text stays private.
internal sealed class RdpUnsupportedException(string detail) : NotSupportedException(detail);

internal sealed class RdpTlsException() : AuthenticationException("TLS authentication failed.");

public enum RdpStage { TcpConnected, CredentialsDelegated, ChannelsJoined, SessionActive }

public static partial class RdpClient
{
    /// <summary>Closes the transport after the server confirms both MCS joins.</summary>
    public static async Task ProbeChannelsAsync(string host, NetworkCredential credential, RdpClientOptions options,
        int port = 3389, IProgress<RdpStage>? progress = null, CancellationToken cancellationToken = default)
    {
        var channels = await OpenAsync(host, credential, options, port, progress, (mcs, _, _) => Task.FromResult(mcs),
            cancellationToken).ConfigureAwait(false);
        await channels.Stream.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task<T> OpenAsync<T>(string host, NetworkCredential credential, RdpClientOptions options,
        int port, IProgress<RdpStage>? progress, Func<McsConnection, IPAddress, CancellationToken, Task<T>> finish,
        CancellationToken cancellationToken)
    {
        Stream? transport = null;
        Socket? socket = null;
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
            socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(host, port, deadline.Token).ConfigureAwait(false);
            var address = ((IPEndPoint)socket.LocalEndPoint!).Address;
            transport = new NetworkStream(socket, ownsSocket: true);
            socket = null;
            progress?.Report(RdpStage.TcpConnected);
            transport = await CredSspClient.OpenAsync(transport, host, credential, options.ConnectTimeout, deadline.Token)
                .ConfigureAwait(false);
            progress?.Report(RdpStage.CredentialsDelegated);
            var mcs = await McsConnection.OpenAsync(transport, options, deadline.Token).ConfigureAwait(false);
            progress?.Report(RdpStage.ChannelsJoined);
            var result = await finish(mcs, address, deadline.Token).ConfigureAwait(false);
            transport = null; // Ownership passes to the successful caller.
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new RdpException(RdpError.Timeout); }
        catch (Exception error) when (Classify(error) is RdpError category)
        { throw new RdpException(category, (error as RdpUnsupportedException)?.Message); }
        finally
        {
            if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
            socket?.Dispose();
        }
    }

    internal static RdpError? Classify(Exception error) => error switch
    {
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
