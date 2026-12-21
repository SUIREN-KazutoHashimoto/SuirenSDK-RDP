using System.Buffers.Binary;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace SuirenSDK.RDP;

/// <summary>Trusted OS integration. Create a fresh bound CredSSP context for this verified endpoint only.
/// Must enforce Remote Credential Guard, mutual Kerberos, TLS key binding and local delegation policy.</summary>
public interface IRdpRemoteGuardProvider
{
    IRdpRemoteGuardContext Create(string servicePrincipalName, ReadOnlyMemory<byte> serverCertificate);
}

/// <summary>A single platform security context. All buffers are complete protected protocol frames.
/// Do not expose account secrets, keep copies of incoming buffers or fall back to password delegation.</summary>
public interface IRdpRemoteGuardContext : IDisposable
{
    /// <summary>Process one DER TSRequest. Empty input starts the exchange. Return a new owned TSRequest.</summary>
    ValueTask<byte[]> NextFrameAsync(ReadOnlyMemory<byte> serverFrame, CancellationToken cancellationToken);
    /// <summary>Set by the trusted platform only after verifying mutual Kerberos, the server binding and the protected delegation mode.</summary>
    bool IsRemoteGuardVerified { get; }
    /// <summary>Process one protected MS-RDPEAR outer packet under the same security context.</summary>
    ValueTask<byte[]> RedirectAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken);
}

public static partial class RdpClient
{
    /// <summary>Windows SSO via a trusted native Remote Credential Guard adapter. No password fallback.
    /// Requires a direct DNS destination, strict TLS and a pinned certificate.</summary>
    public static Task<RdpSession> ConnectWithRemoteGuardAsync(string host, IRdpRemoteGuardProvider provider,
        RdpClientOptions options, int port = 3389, IProgress<RdpStage>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(options);
        var guarded = options with { KerberosOnly = true, RemoteGuard = true };
        return OpenAsync(host, null, guarded, port, progress, async (mcs, address, token, diagnostics) =>
        {
            var (share, reader) = await SessionActivation.OpenAsync(mcs, guarded, address, token, diagnostics).ConfigureAwait(false);
            diagnostics.Report(RdpStage.SessionActive);
            return new RdpSession(share, reader, diagnostics, guarded, host, port);
        }, cancellationToken, provider);
    }
}

// The native adapter owns the actual SSO security context. The SDK enforces the negotiation,
// ordering and framing and never parses tickets or routes security calls to local devices.
internal sealed class RemoteGuardChannel : IDisposable
{
    private IRdpRemoteGuardContext? context;
    private uint? channel;
    private byte[]? fragment;
    private int offset;
    private bool opened;
    private const int Limit = 128 * 1024;
    private static AuthenticationException Failed() => new("Remote Credential Guard was not verified.");

    internal async ValueTask AuthenticateAsync(Stream stream, IRdpRemoteGuardProvider provider,
        string host, byte[] certificate, IProgress<RdpStage>? progress, CancellationToken token)
    {
        if (context is not null) throw Failed();
        byte[] incoming = [];
        try
        {
            token.ThrowIfCancellationRequested();
            try { context = provider.Create("TERMSRV/" + host, certificate) ?? throw Failed(); }
            catch { throw Failed(); }
            uint? version = null;
            bool proof = false;
            for (int step = 0; step < 17; step++)
            {
                byte[] output;
                token.ThrowIfCancellationRequested();
                try { output = await context.NextFrameAsync(incoming, token).ConfigureAwait(false) ?? throw Failed(); }
                catch { token.ThrowIfCancellationRequested(); throw Failed(); }
                try
                {
                    token.ThrowIfCancellationRequested();
                    var frame = CredSspRequest.Decode(output);
                    if (frame.Version != 6 || frame.ErrorCode.HasValue) throw Failed();
                    if (proof)
                    {
                        bool verified;
                        try { verified = context.IsRemoteGuardVerified; }
                        catch { throw Failed(); }
                        if (!verified || frame.AuthInfo is not { Length: > 0 } || frame.PublicKeyAuth is not null ||
                            frame.ClientNonce is not null || frame.Tokens.Count != 0) throw Failed();
                        progress?.Report(RdpStage.KerberosSelected);
                        progress?.Report(RdpStage.ServerBindingVerified);
                    }
                    else
                    {
                        if (frame.AuthInfo is not null || frame.Tokens.Count > 1 ||
                            step == 0 && frame.Tokens.Count != 1 ||
                            frame.PublicKeyAuth is null && (frame.Tokens.Count == 0 || frame.ClientNonce is not null) ||
                            frame.PublicKeyAuth is not null && frame.ClientNonce?.Length != 32) throw Failed();
                    }
                    token.ThrowIfCancellationRequested();
                    await stream.WriteAsync(output, token).ConfigureAwait(false);
                    await stream.FlushAsync(token).ConfigureAwait(false);
                    if (proof) return;
                    proof = frame.PublicKeyAuth is not null;
                }
                finally { CryptographicOperations.ZeroMemory(output); }
                CryptographicOperations.ZeroMemory(incoming);
                incoming = await CredSspFrame.ReadAsync(stream, token).ConfigureAwait(false);
                var peer = CredSspRequest.Decode(incoming);
                peer.RequireServerStage(proof);
                if (peer.Version < 5 || version.HasValue && peer.Version != version) throw Failed();
                version = peer.Version;
            }
            throw Failed();
        }
        catch { Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(incoming); }
    }

    private static InvalidDataException Bad() => new("Invalid authentication redirection message.");
    private static uint Number(PacketReader p, int width) => width switch
    {
        0 => (uint)p.Byte(), 1 => (uint)p.U16(), 2 => p.U32(), _ => throw Bad()
    };

    internal static void ValidateOuter(byte[] data)
    {
        if (data.Length is <= 24 or > Limit || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0x4eacc3c8u ||
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) != data.Length ||
            data.AsSpan(8,16).ContainsAnyExcept((byte)0)) throw Bad();
    }

    internal async ValueTask<byte[][]?> RouteAsync(byte[] data, uint? display, CancellationToken token)
    {
        var p = new PacketReader(data);
        int header = p.Byte(), cmd = header >> 4;
        uint id = Number(p, header & 3);
        if (cmd == 1)
        {
            if (id == channel || id == display) throw Bad();
            if (!p.Take(p.Remaining).Span.SequenceEqual("Microsoft::Windows::RDS::AuthRedirection\0"u8)) return null;
            if (opened || context is null) throw Failed();
            opened = true; channel = id;
            return [RdpWire.Build(w => { DisplayControl.Prefix(w,1,id); w.Write(0); })];
        }
        if (channel != id) return null;
        if (cmd == 4)
        {
            p.End(); Dispose();
            return [RdpWire.Build(w => DisplayControl.Prefix(w,4,id))];
        }
        if (cmd == 2)
        {
            uint size = Number(p, (header >> 2) & 3);
            if (fragment is not null || size is <= 24 or > Limit || size <= p.Remaining) throw Bad();
            fragment = new byte[size]; offset = 0;
        }
        else if (cmd != 3) throw Bad();
        if (p.Remaining == 0) throw Bad();
        byte[] request;
        if (fragment is not null)
        {
            if (p.Remaining > fragment.Length - offset) throw Bad();
            int count = p.Remaining;
            p.Take(count).CopyTo(fragment.AsMemory(offset)); offset += count;
            if (offset < fragment.Length) return [];
            request = fragment; fragment = null;
        }
        else request = p.Take(p.Remaining).ToArray();
        try
        {
            ValidateOuter(request);
            byte[] reply;
            token.ThrowIfCancellationRequested();
            try { reply = await context!.RedirectAsync(request,token).ConfigureAwait(false) ?? throw Failed(); }
            catch { token.ThrowIfCancellationRequested(); throw Failed(); }
            try
            {
                token.ThrowIfCancellationRequested();
                ValidateOuter(reply);
                return DeviceDynamic.Packetize(id, reply);
            }
            finally { CryptographicOperations.ZeroMemory(reply); }
        }
        finally { CryptographicOperations.ZeroMemory(request); }
    }

    public void Dispose()
    {
        channel = null;
        if (fragment is not null) CryptographicOperations.ZeroMemory(fragment);
        fragment = null;
        var current = Interlocked.Exchange(ref context, null);
        try { current?.Dispose(); }
        catch { /* Never include provider diagnostics in a disconnect. */ }
    }
}
