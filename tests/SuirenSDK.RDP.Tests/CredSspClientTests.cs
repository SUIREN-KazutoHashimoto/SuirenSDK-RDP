using System.Net.Security;
using System.Security.Authentication;
using SuirenSDK.RDP;

internal static class CredSspClientTests
{
    private static readonly byte[] Key = [3, 1, 7];

    internal static async Task RunAsync()
    {
        await TestAsync("synthetic exchange sequences binding before credential delegation");
        await TestAsync("mutual Kerberos", require: true);
        await TestAsync("NTLM", expectSuccess: false, require: true);
        await TestAsync("unknown package", expectSuccess: false, require: true);
        await TestAsync("non-mutual Kerberos", expectSuccess: false, require: true);
        McsTests.Check(RdpConnectionSecurity.Classify("kErBeRoS") == RdpSspiPackage.Kerberos &&
            RdpConnectionSecurity.Classify("ntlm") == RdpSspiPackage.Ntlm &&
            RdpConnectionSecurity.Classify("Negotiate") == RdpSspiPackage.Other, "Report only confirmed SSPI packages");
        foreach (string fault in new[] { "legacy version", "server error", "missing protection",
            "wrong key", "version change", "unsealed proof", "unsealed credentials" })
            await TestAsync(fault, expectSuccess: false);
    }

    private static async Task TestAsync(string label, bool expectSuccess = true, bool require = false)
    {
        using var wire = new Peer(label);
        var provider = new Negotiate(label);
        byte[] password = [7, 8, 9]; // synthetic, never emitted in plaintext
        int supplied = 0;
        using var log = new StringWriter();
        try
        {
            await CredSspClient.ExchangeAsync(wire, Key, provider, () =>
            {
                if (wire.Reads != 2) throw new Exception("Requested credentials before reading proof.");
                supplied++;
                return password;
            }, CancellationToken.None, new StageOutput(TextWriter.Null, log), require);
            if (!expectSuccess) throw new Exception("Accepted bad exchange.");
            if (wire.Writes != 3 || supplied != 1 || password.Any(x => x != 0))
                throw new Exception("Final stage or clear failed.");
        }
        catch (AuthenticationException) when (!expectSuccess)
        {
            bool finalWrapFailure = label == "unsealed credentials";
            if (wire.Writes > 2 || supplied != (finalWrapFailure ? 1 : 0) ||
                (finalWrapFailure && password.Any(x => x != 0)))
                throw new Exception("Delegated credentials on a rejected exchange.");
        }
        if (log.ToString().Contains("ServerBindingVerified") != (supplied == 1))
            throw new Exception("CredSSP binding event was reported at the wrong stage.");
        Console.WriteLine("PASS CredSSP " + label);
    }

    private sealed class Negotiate(string fault) : ICredSspNegotiate
    {
        public RdpSspiPackage Package => fault switch
        {
            "mutual Kerberos" or "non-mutual Kerberos" => RdpSspiPackage.Kerberos,
            "unknown package" => RdpSspiPackage.Other,
            _ => RdpSspiPackage.Ntlm
        };
        public bool Mutual => fault != "non-mutual Kerberos";
        public bool HasProtection => fault != "missing protection";
        public byte[]? Step(ReadOnlySpan<byte> input, out NegotiateAuthenticationStatusCode status)
        {
            if (input.IsEmpty)
            {
                status = NegotiateAuthenticationStatusCode.ContinueNeeded;
                return [1];
            }
            if (!input.SequenceEqual(new byte[] { 2 })) throw new Exception("Unexpected test token.");
            status = NegotiateAuthenticationStatusCode.Completed;
            return [3];
        }

        public byte[] Seal(ReadOnlySpan<byte> message)
        {
            if (fault == "unsealed credentials" && message.Length == 3)
                throw new AuthenticationException("Synthetic wrap failure.");
            return [0xCA, .. message.ToArray().Select(b => (byte)(b ^ 0xAA))];
        }

        public byte[] OpenSealed(ReadOnlySpan<byte> message) =>
            fault == "unsealed proof" || message[0] != 0xBC
                ? throw new AuthenticationException("Synthetic unwrap failure.")
                : message[1..].ToArray();
    }

    private sealed class Peer(string fault) : MemoryStream
    {
        private byte[] response = [];
        private int offset;
        public int Writes { get; private set; }
        public int Reads { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var request = CredSspRequest.Decode(buffer);
            Writes++;
            offset = 0;
            if (Writes == 1 && request.AuthInfo is null && request.PublicKeyAuth is null &&
                request.Tokens.Single().SequenceEqual(new byte[] { 1 }))
            {
                response = fault switch
                {
                    "legacy version" => Convert.FromHexString("3005A003020104"),
                    "server error" => new CredSspRequest { ErrorCode = 0xC000006D }.Encode(),
                    _ => new CredSspRequest { Tokens = [[2]] }.Encode()
                };
            }
            else if (Writes == 2 && request.AuthInfo is null && request.ClientNonce is { Length: 32 } nonce &&
                request.PublicKeyAuth is { Length: 33 } proof && request.Tokens.Single().SequenceEqual(new byte[] { 3 }))
            {
                byte[] expected = CredSspBinding.Compute(nonce, Key, false);
                if (proof[0] != 0xCA || !proof.Skip(1).Select(b => (byte)(b ^ 0xAA)).SequenceEqual(expected))
                    throw new Exception("Invalid client challenge proof.");
                byte[] binding = CredSspBinding.Compute(nonce, fault == "wrong key" ? [55] : Key, true);
                response = new CredSspRequest { Version = fault == "version change" ? 5U : 6U,
                    PublicKeyAuth = [0xBC, .. binding] }.Encode();
            }
            else if (Writes == 3 && request.AuthInfo is { Length: 4 } value &&
                value.SequenceEqual(new byte[] { 0xCA, 0xAD, 0xA2, 0xA3 }) &&
                request.Tokens.Count == 0 && request.ClientNonce is null && request.PublicKeyAuth is null)
                response = [];
            else throw new Exception("Unexpected message from client.");
            return ValueTask.CompletedTask;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(buffer.Length, response.Length - offset);
            response.AsMemory(offset, count).CopyTo(buffer);
            offset += count;
            if (offset == response.Length) Reads++;
            return ValueTask.FromResult(count);
        }
    }
}
