using System.Security.Authentication;
using SuirenSDK.RDP;

internal static class GuardTests
{
    private sealed class Platform(int fault = 0) : IRdpRemoteGuardProvider, IRdpRemoteGuardContext
    {
        internal int Calls, Disposed, Redirects;
        internal readonly List<byte[]> Buffers = [];
        public IRdpRemoteGuardContext Create(string servicePrincipalName, ReadOnlyMemory<byte> certificate)
        {
            if (servicePrincipalName != "TERMSRV/host.example.org" || !certificate.Span.SequenceEqual(new byte[]{1,2}))
                throw new Exception("Invalid binding");
            return this;
        }
        public ValueTask<byte[]> NextFrameAsync(ReadOnlyMemory<byte> input, CancellationToken token)
        {
            if (fault == 3) throw new IOException("PRIVATE");
            var next = ++Calls switch
            {
                1 when fault == 1 => new CredSspRequest { AuthInfo = [3] },
                1 when input.IsEmpty => new CredSspRequest { Tokens = [[1]] },
                2 when CredSspRequest.Decode(input).Tokens.Count == 1 =>
                    new CredSspRequest { PublicKeyAuth = [2], ClientNonce = new byte[32] },
                3 when CredSspRequest.Decode(input).PublicKeyAuth is not null => new CredSspRequest { AuthInfo = [3] },
                _ => throw new Exception()
            };
            Buffers.Add(next.Encode());
            return ValueTask.FromResult(Buffers.Last());
        }
        public bool IsRemoteGuardVerified => Calls == 3 && fault != 2;
        public ValueTask<byte[]> RedirectAsync(ReadOnlyMemory<byte> packet, CancellationToken token)
        {
            Redirects++;
            var output = packet.ToArray(); output[^1]++;
            return ValueTask.FromResult(output);
        }
        public void Dispose() => Disposed++;
    }

    private static ScriptedStream Wire(uint version = 6) => new([
        .. new CredSspRequest { Tokens = [[7]] }.Encode(),
        .. new CredSspRequest { Version = version, PublicKeyAuth = [8] }.Encode()]);

    internal static async Task RunAsync()
    {
        var provider = new Platform();
        try
        {
            await RdpClient.ConnectWithRemoteGuardAsync("host.example.org", provider, new());
            throw new Exception("Unpinned Guard accepted.");
        }
        catch (RdpException e) when (e.Error == RdpError.Configuration)
        { McsTests.Check(provider.Calls == 0, "Guard requires strict pinned TLS before any network operation"); }
        var offer = new ScriptedStream(Convert.FromHexString("030000130ED000001234000201080002000000"));
        try
        {
            await TlsTransport.EstablishAsync(offer,"host.example.org",TimeSpan.FromSeconds(5),remoteGuard:true,
                expectedSha256:new string('1',64));
            throw new Exception("Guard downgrade accepted.");
        }
        catch (RdpNegotiationException)
        {
            McsTests.Check(offer.Sent.Single()[12] == 2 && SecurityNegotiation.CreateRequest()[12] == 0,
                "Guard negotiation refuses missing server flag without retry");
        }
        for (int i=1;i<=4;i++)
        {
            var bad = new Platform(i);
            var wire = Wire(i == 4 ? 5u : 6u);
            using var failed = new RemoteGuardChannel();
            try
            {
                await failed.AuthenticateAsync(wire,bad,"host.example.org",[1,2],null,default);
                throw new Exception("Unexpected success.");
            }
            catch (AuthenticationException ex)
            {
                McsTests.Check(!ex.ToString().Contains("PRIVATE") && bad.Disposed == 1 && wire.Sent.Count < 3 &&
                    wire.Sent.All(x => CredSspRequest.Decode(x).AuthInfo is null),
                    "Guard rejects early output, missing proof, provider fault or version change " + i);
            }
        }
        var transport = Wire();
        using var guard = new RemoteGuardChannel();
        await guard.AuthenticateAsync(transport,provider,"host.example.org",[1,2],null,default);
        McsTests.Check(transport.Sent.Count == 3 && provider.IsRemoteGuardVerified &&
            provider.Buffers.All(buffer => buffer.All(x => x == 0)), "Guard sequences protected frames and clears temporary data");
        byte[] outer = [0xc8,0xc3,0xac,0x4e,25,..new byte[19],7];
        byte[] create = [16,9,.."Microsoft::Windows::RDS::AuthRedirection\0"u8];
        McsTests.Check((await guard.RouteAsync(create,null,default))!.Single().Length == 6,
            "Guard accepts the dedicated authentication channel after verification");
        foreach (int i in new[] {0,4,8,16})
        {
            byte[] broken = outer.ToArray(); broken[i]++;
            try { await guard.RouteAsync([48,9,..broken],null,default); throw new Exception("Invalid header accepted."); }
            catch (InvalidDataException) { McsTests.Check(provider.Redirects == 0, "Guard verifies outer field " + i); }
        }
        await guard.RouteAsync([32,9,25,..outer[..10]],null,default);
        var admission = await guard.RouteAsync([48,9,..outer[10..]],null,default);
        McsTests.Check(provider.Redirects == 1 && admission!.Single()[^1] == 8,
            "Guard reassembles bounded protected messages on the same DVC");
        await guard.RouteAsync([64,9],null,default);
        guard.Dispose();
        McsTests.Check(provider.Disposed == 1, "Guard closes the native context exactly once");
    }
}
