using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using SuirenSDK.RDP;

internal static class CertificateWarningTests
{
    internal static void Run()
    {
        const SslPolicyErrors chainErrors = SslPolicyErrors.RemoteCertificateChainErrors;
        const X509ChainStatusFlags offline =
            X509ChainStatusFlags.OfflineRevocation | X509ChainStatusFlags.RevocationStatusUnknown;
        Check(new RdpClientOptions().OnRevocationUnavailable is null &&
            RevocationPrompt.CanPrompt(chainErrors, offline, offline, 0),
            "Strict SDK default and eligible offline leaf");

        foreach (var error in Enum.GetValues<X509ChainStatusFlags>())
        {
            if ((error & ~offline) == 0) continue;
            if (RevocationPrompt.CanPrompt(chainErrors, offline | error, offline, 0) ||
                RevocationPrompt.CanPrompt(chainErrors, offline, offline | error, 0) ||
                RevocationPrompt.CanPrompt(chainErrors, offline, offline, error))
                throw new Exception("A separate chain failure was offered for approval.");
        }
        Check(!RevocationPrompt.CanPrompt(chainErrors | SslPolicyErrors.RemoteCertificateNameMismatch, offline, offline, 0)
            && !RevocationPrompt.CanPrompt(chainErrors | SslPolicyErrors.RemoteCertificateNotAvailable, offline, offline, 0)
            && !RevocationPrompt.CanPrompt(chainErrors, offline, offline, offline)
            && !RevocationPrompt.CanPrompt(chainErrors, offline, X509ChainStatusFlags.RevocationStatusUnknown, 0),
            "Reject unrelated chain failures, name mismatch, missing certificate and issuer errors");

        var warning = new RdpRevocationWarning("desktop.example.test", 3391, "Test\r\nCA\u001b\u202e",
            DateTimeOffset.UnixEpoch, new string('A', 64));
        using var text = new StringWriter();
        CertificatePrompt.WriteWarning(text, warning);
        string output = text.ToString();
        Check(output.Contains(warning.Host) && output.Contains("3391") && output.Contains(warning.Sha256Fingerprint)
            && output.Contains("1970-01-01") && output.Contains("Test??CA??") && output.Contains("キャンセル"),
            "CLI warning shows endpoint, fingerprint, expiry, sanitized issuer and cancellation");

        int prompts = 0;
        char input = 'Y';
        var options = new RdpClientOptions
        {
            OnRevocationUnavailable = (shown, _) =>
            {
                if (shown != warning) throw new Exception("Wrong certificate shown.");
                prompts++;
                return CertificatePrompt.Choice(input);
            }
        };
        RevocationPrompt NewPrompt(CancellationToken token = default) =>
            new(warning.Host, warning.Port, options.OnRevocationUnavailable, token);
        Check(NewPrompt().Confirm(warning) && prompts == 1, "Explicit continue applies to this handshake");
        input = '\r';
        var next = NewPrompt();
        Check(!next.Confirm(warning) && next.Declined && prompts == 2 &&
            new[] { 'n', 'N', '\u001b', ' ', '\0' }.All(c => CertificatePrompt.Choice(c) == RdpCertificateDecision.Cancel),
            "New connection prompts again and defaults to cancel");

        using var cancelled = new CancellationTokenSource();
        var timedOut = new RevocationPrompt(warning.Host, warning.Port, (_, _) =>
        {
            cancelled.Cancel();
            return RdpCertificateDecision.ContinueOnce;
        }, cancelled.Token);
        var failed = new RevocationPrompt(warning.Host, warning.Port, (_, _) => throw new InvalidOperationException(), default);
        Check(!timedOut.Confirm(warning) && !NewPrompt(cancelled.Token).Confirm(warning) && prompts == 2 &&
            !failed.Confirm(warning), "Expired or failed certificate prompt cannot authorize a connection");
    }

    private static void Check(bool success, string name)
    {
        if (!success) throw new Exception("Failed: " + name);
        Console.WriteLine("PASS " + name);
    }
}
