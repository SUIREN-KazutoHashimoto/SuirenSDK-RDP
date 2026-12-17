using System.Buffers;
using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SuirenSDK.RDP;

internal static class CredSspClient
{
    // The initial TCP TLS policy is independent of a later optional multitransport request.
    internal static ValueTask<SslStream> EstablishForSessionAsync(Stream transport, string host,
        RdpClientOptions options, int port, CancellationToken token, IProgress<RdpStage>? progress = null,
        Action<byte>? negotiatedFlags = null) =>
        TlsTransport.EstablishAsync(transport, host, options.ConnectTimeout, token, options.OnRevocationUnavailable,
            port, progress, options.OnSelfSignedCertificate, negotiatedFlags, options.CollectionName,
            options.ServerCertificateSha256);

    // The returned stream is ready for the RDP session handshake, not a confirmed Windows logon.
    // Credentials are supplied explicitly by the caller, never read from a cache or logged.
    internal static async ValueTask<(SslStream Stream, RdpConnectionSecurity Security)> OpenAsync(Stream transport, string host,
        NetworkCredential credential, RdpClientOptions options, int port, CancellationToken cancellationToken = default,
        IProgress<RdpStage>? progress = null, Action<byte>? negotiatedFlags = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This CredSSP client requires Windows SSPI.");
        ArgumentNullException.ThrowIfNull(credential);
        if (string.IsNullOrWhiteSpace(credential.UserName))
            throw new ArgumentException("Explicit RDP credentials are required.", nameof(credential));
        TimeSpan timeout = options.ConnectTimeout;
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        SslStream? tls = null;
        try
        {
            tls = await EstablishForSessionAsync(transport, host, options, port, deadline.Token,
                progress, negotiatedFlags).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            if (tls.RemoteCertificate is not X509Certificate certificate || !tls.IsEncrypted || !tls.IsSigned)
                throw new AuthenticationException("CredSSP requires validated, encrypted TLS.");

            progress?.Report(RdpStage.CredSspStarted);
            bool mutual = options.RequireKerberosForDelegation || options.KerberosOnly;
            using var negotiate = new WindowsNegotiate(host, credential, mutual, options.KerberosOnly);
            await ExchangeAsync(tls, certificate.GetPublicKey(), negotiate,
                () => EncodePassword(credential), deadline.Token, progress, mutual)
                .ConfigureAwait(false);
            return (tls, new(tls.SslProtocol, negotiate.Package, negotiate.Mutual));
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested &&
            deadline.IsCancellationRequested)
        {
            if (tls is not null) await tls.DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException("RDP TLS or CredSSP negotiation timed out.", error);
        }
        catch
        {
            if (tls is not null) await tls.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Internal test seam: production callers use OpenAsync, which owns TLS validation and SSPI.
    internal static async ValueTask ExchangeAsync(Stream tls, byte[] subjectPublicKey, ICredSspNegotiate negotiate,
        Func<byte[]> passwordCredentials, CancellationToken token, IProgress<RdpStage>? progress = null,
        bool requireKerberosForDelegation = false)
    {
        const int maxRounds = 16;
        uint? peerVersion = null;
        byte[] input = [];
        for (int round = 0; round < maxRounds; round++)
        {
            token.ThrowIfCancellationRequested();
            byte[]? outgoing = negotiate.Step(input, out NegotiateAuthenticationStatusCode status);
            if (status == NegotiateAuthenticationStatusCode.ContinueNeeded && outgoing is { Length: > 0 })
            {
                await WriteAsync(new() { Tokens = [outgoing] }).ConfigureAwait(false);
                var next = await ReadServerAsync(expectBinding: false).ConfigureAwait(false);
                input = next.Tokens[0];
                continue;
            }
            if (status != NegotiateAuthenticationStatusCode.Completed || !negotiate.HasProtection ||
                (round == 0 && outgoing is not { Length: > 0 }))
                throw new AuthenticationException($"CredSSP security negotiation did not complete securely ({status}).");

            progress?.Report(negotiate.Package switch
            {
                RdpSspiPackage.Kerberos => RdpStage.KerberosSelected,
                RdpSspiPackage.Ntlm => RdpStage.NtlmSelected,
                _ => RdpStage.OtherSspiPackage
            });
            if (requireKerberosForDelegation && (negotiate.Package != RdpSspiPackage.Kerberos || !negotiate.Mutual))
                throw new AuthenticationException("Mutual Kerberos authentication is required for delegation.");

            var nonce = RandomNumberGenerator.GetBytes(32);
            byte[] proof = negotiate.Seal(CredSspBinding.Compute(nonce, subjectPublicKey, false));
            await WriteAsync(new()
            {
                ClientNonce = nonce, PublicKeyAuth = proof,
                Tokens = outgoing is { Length: > 0 } ? [outgoing] : []
            }).ConfigureAwait(false);

            var server = await ReadServerAsync(expectBinding: true).ConfigureAwait(false);
            byte[] binding = negotiate.OpenSealed(server.PublicKeyAuth!);
            if (!CredSspBinding.VerifyServer(binding, nonce, subjectPublicKey))
                throw new AuthenticationException("CredSSP server proof did not bind to the TLS key.");
            token.ThrowIfCancellationRequested();
            progress?.Report(RdpStage.ServerBindingVerified);
            token.ThrowIfCancellationRequested();
            byte[] password = passwordCredentials();
            byte[] sealedPassword;
            try { sealedPassword = negotiate.Seal(password); }
            finally { CryptographicOperations.ZeroMemory(password); }
            await WriteAsync(new() { AuthInfo = sealedPassword }).ConfigureAwait(false);
            return;
        }
        throw new AuthenticationException("CredSSP negotiation round limit exceeded.");

        async ValueTask<CredSspRequest> ReadServerAsync(bool expectBinding)
        {
            var frame = await CredSspFrame.ReadAsync(tls, token).ConfigureAwait(false);
            var request = CredSspRequest.Decode(frame);
            request.RequireServerStage(expectBinding);
            if (peerVersion.HasValue && peerVersion.Value != request.Version)
                throw new AuthenticationException("CredSSP server changed its protocol version.");
            peerVersion = request.Version;
            return request;
        }

        async ValueTask WriteAsync(CredSspRequest request)
        {
            token.ThrowIfCancellationRequested();
            await tls.WriteAsync(request.Encode(), token).ConfigureAwait(false);
            await tls.FlushAsync(token).ConfigureAwait(false);
        }
    }

    private static byte[] EncodePassword(NetworkCredential credential)
    {
        var fields = new AsnWriter(AsnEncodingRules.DER);
        var envelope = new AsnWriter(AsnEncodingRules.DER);
        byte[]? inner = null;
        try
        {
            using (fields.PushSequence())
            {
                WriteField(fields, 0, credential.Domain);
                WriteField(fields, 1, credential.UserName);
                WriteField(fields, 2, credential.Password);
            }
            inner = fields.Encode();
            using (envelope.PushSequence())
            {
                using (envelope.PushSequence(Tag(0))) envelope.WriteInteger(1);
                using (envelope.PushSequence(Tag(1))) envelope.WriteOctetString(inner);
            }
            return envelope.Encode();
        }
        finally
        {
            if (inner is not null) CryptographicOperations.ZeroMemory(inner);
            fields.Reset();
            envelope.Reset();
        }

        static void WriteField(AsnWriter writer, int field, string value)
        {
            byte[] bytes = Encoding.Unicode.GetBytes(value);
            try { using (writer.PushSequence(Tag(field))) writer.WriteOctetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        static Asn1Tag Tag(int number) => new(TagClass.ContextSpecific, number, isConstructed: true);
    }

    internal static string PackageName(bool kerberosOnly) => kerberosOnly ? "Kerberos" : "Negotiate";

    private sealed class WindowsNegotiate(string host, NetworkCredential credential, bool requireMutual, bool kerberosOnly) : ICredSspNegotiate, IDisposable
    {
        private readonly NegotiateAuthentication context = new(new NegotiateAuthenticationClientOptions
        {
            Package = PackageName(kerberosOnly),
            RequireMutualAuthentication = requireMutual,
            TargetName = "TERMSRV/" + host,
            Credential = credential,
            RequiredProtectionLevel = ProtectionLevel.EncryptAndSign
        });

        public RdpSspiPackage Package => RdpConnectionSecurity.Classify(context.Package);
        public bool Mutual => context.IsMutuallyAuthenticated;
        public bool HasProtection => context.IsAuthenticated && context.IsEncrypted && context.IsSigned;
        public byte[]? Step(ReadOnlySpan<byte> input, out NegotiateAuthenticationStatusCode status) =>
            context.GetOutgoingBlob(input, out status);

        public byte[] Seal(ReadOnlySpan<byte> plaintext)
        {
            var output = new ArrayBufferWriter<byte>(CredSspFrame.MaxContentLength);
            try
            {
                if (plaintext.Length > 32 * 1024 ||
                    context.Wrap(plaintext, output, true, out bool encrypted) != NegotiateAuthenticationStatusCode.Completed ||
                    !encrypted || output.WrittenCount == 0)
                    throw new AuthenticationException("CredSSP could not protect the outgoing message.");
                return output.WrittenSpan.ToArray();
            }
            finally
            {
                // Include unwritten capacity: SSPI may copy plaintext before returning an error.
                CryptographicOperations.ZeroMemory(output.GetSpan());
                output.Clear();
            }
        }

        public byte[] OpenSealed(ReadOnlySpan<byte> ciphertext)
        {
            byte[] copy = ciphertext.ToArray();
            try
            {
                if (context.UnwrapInPlace(copy, out int offset, out int count, out bool encrypted) !=
                    NegotiateAuthenticationStatusCode.Completed || !encrypted || count != 32)
                    throw new AuthenticationException("CredSSP server proof could not be decrypted and verified.");
                return copy.AsSpan(offset, count).ToArray();
            }
            finally { CryptographicOperations.ZeroMemory(copy); }
        }

        public void Dispose() => context.Dispose();
    }
}

internal interface ICredSspNegotiate
{
    RdpSspiPackage Package { get; }
    bool Mutual { get; }
    bool HasProtection { get; }
    byte[]? Step(ReadOnlySpan<byte> input, out NegotiateAuthenticationStatusCode status);
    byte[] Seal(ReadOnlySpan<byte> plaintext);
    byte[] OpenSealed(ReadOnlySpan<byte> ciphertext);
}
