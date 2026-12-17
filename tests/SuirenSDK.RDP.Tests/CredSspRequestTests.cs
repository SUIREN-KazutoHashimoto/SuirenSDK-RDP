using System.Security.Authentication;
using SuirenSDK.RDP;

internal static class CredSspRequestTests
{
    internal static void Run()
    {
        var tokenFrame = Convert.FromHexString("3013A003020106A10C300A3008A006040401020304");
        var message = CredSspRequest.Decode(tokenFrame);
        message.RequireServerStage(expectBinding: false);
        Check(message.Version == 6 && message.Tokens.Single().SequenceEqual(new byte[] { 1, 2, 3, 4 })
            && message.Encode().SequenceEqual(tokenFrame), "TSRequest token fixture");

        for (int i = 0; i < tokenFrame.Length; i++)
            Reject<InvalidDataException>(() => CredSspRequest.Decode(tokenFrame[..i]));
        Reject<InvalidDataException>(() => CredSspRequest.Decode((byte[])[..tokenFrame, 0]));
        foreach (string hex in new[]
        {
            "300AA003020106A003020106", // duplicate
            "3005A0030201FF",           // negative version
            "3009A003020106A1023000",   // empty token list
            "300AA003020106A503040100", // short nonce
            "300AA003020106A603040100"  // unknown field
        })
            Reject<InvalidDataException>(() => CredSspRequest.Decode(Convert.FromHexString(hex)));
        Reject<InvalidDataException>(() => CredSspRequest.Decode(Convert.FromHexString("300AA0080206010000000000")));
        Reject<InvalidDataException>(() => new CredSspRequest { Tokens = [new byte[131072]] }.Encode());
        Check(true, "TSRequest bounds, canonical DER and trailing data");

        var signedError = CredSspRequest.Decode(Convert.FromHexString("300DA003020106A4060204C000006D"));
        Check(signedError.ErrorCode == 0xC000006Du && CredSspRequest.Decode(signedError.Encode()).ErrorCode == signedError.ErrorCode,
            "CredSSP signed and unsigned NTSTATUS");
        Reject<AuthenticationException>(() => signedError.RequireServerStage(expectBinding: false));
        Reject<AuthenticationException>(() =>
            CredSspRequest.Decode(Convert.FromHexString("3005A003020104")).RequireServerStage(expectBinding: false));
        Reject<AuthenticationException>(() => message.RequireServerStage(expectBinding: true));
        Reject<AuthenticationException>(() => new CredSspRequest { AuthInfo = [1], PublicKeyAuth = [1] }
            .RequireServerStage(expectBinding: true));
        Reject<AuthenticationException>(() => new CredSspRequest { PublicKeyAuth = [1], ClientNonce = new byte[32] }
            .RequireServerStage(expectBinding: true));
        new CredSspRequest { PublicKeyAuth = [1] }.RequireServerStage(expectBinding: true);
        Check(true, "CredSSP legacy, server secrets, and wrong-stage messages rejected");

        byte[] nonce = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        byte[] key = Convert.FromHexString("3003020103");
        byte[] client = CredSspBinding.Compute(nonce, key, false);
        byte[] server = Convert.FromHexString("914570b44a2223fd6bc86877b224594663f3f25f7361ea8471092761eb93148f");
        Check(Convert.ToHexStringLower(client) == "40b086c5f8c522555fc77f5fe819df87aa82c921832462658136837afbb1247e" &&
            CredSspBinding.VerifyServer(server, nonce, key) && !CredSspBinding.VerifyServer(client, nonce, key),
            "CredSSP directional SHA-256 binding vectors");
        nonce[0] ^= 1;
        Check(!CredSspBinding.VerifyServer(server, nonce, key), "CredSSP rejects wrong nonce");
        nonce[0] ^= 1;
        key[0] ^= 1;
        Check(!CredSspBinding.VerifyServer(server, nonce, key), "CredSSP rejects wrong TLS key");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Missing expected rejection: " + typeof(T).Name);
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("Failed: " + name);
        Console.WriteLine("PASS " + name);
    }
}
