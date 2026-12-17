using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SuirenSDK.RDP;

internal static class SelfSignedTests
{
    internal static void Run(X509Certificate2 certificate)
    {
        const SslPolicyErrors chain = SslPolicyErrors.RemoteCertificateChainErrors;
        const SslPolicyErrors mismatch = SslPolicyErrors.RemoteCertificateNameMismatch;
        const X509ChainStatusFlags root = X509ChainStatusFlags.UntrustedRoot;
        McsTests.Check(new RdpClientOptions().OnSelfSignedCertificate is null &&
            CertificateValidation.CanPromptSelfSigned(chain, root, root) &&
            CertificateValidation.CanPromptSelfSigned(chain | mismatch, root, root) &&
            !CertificateValidation.CanPromptSelfSigned(mismatch, root, root) &&
            !CertificateValidation.CanPromptSelfSigned(chain | SslPolicyErrors.RemoteCertificateNotAvailable, root, root),
            "Self-signed exception is opt-in and never applies to name-only or missing certificate errors");
        foreach (var flag in Enum.GetValues<X509ChainStatusFlags>())
        {
            if (flag is root or X509ChainStatusFlags.NoError) continue;
            if (CertificateValidation.CanPromptSelfSigned(chain, root | flag, root) ||
                CertificateValidation.CanPromptSelfSigned(chain | mismatch, root, root | flag))
                throw new Exception("Unexpected self-signed exception for " + flag);
        }
        McsTests.Check(true, "Self-signed exception rejects all additional chain and leaf errors");

        byte[] corrupted = certificate.RawData;
        corrupted[^1] ^= 1;
        using var changed = X509CertificateLoader.LoadCertificate(corrupted);
        McsTests.Check(SelfSignedCertificate.Verify(certificate) && !SelfSignedCertificate.Verify(changed),
            "Self-signed RSA signature checked with the leaf key");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var ec = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        using var wrongKey = request.Create(request.SubjectName, X509SignatureGenerator.CreateForECDsa(otherKey),
            now.AddDays(-1), now.AddDays(1), new byte[] { 1 });
        using var expired = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(-1));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        McsTests.Check(SelfSignedCertificate.Verify(ec) && !SelfSignedCertificate.Verify(wrongKey) &&
            !SelfSignedCertificate.Verify(expired) && !SelfSignedCertificate.Verify(ca),
            "Valid EC leaf required, rejecting a same-name issuer, expired leaf and CA");

        var warning = new RdpSelfSignedWarning("desktop", 3391, "test\r\n\u001b\u202e", true,
            DateTimeOffset.UnixEpoch, new string('A', 64));
        using var text = new StringWriter();
        CertificatePrompt.WriteSelfSignedWarning(text, warning);
        string output = text.ToString();
        text.GetStringBuilder().Clear();
        CertificatePrompt.WriteSelfSignedWarning(text, warning with { NameMismatch = false });
        McsTests.Check(output.Contains("自己署名") && output.Contains("一致しません") &&
            output.Contains("desktop") && output.Contains("3391") && output.Contains(warning.Sha256Fingerprint) &&
            output.Contains("1970-01-01") && output.Contains("test????") && output.Contains("キャンセル") &&
            !text.ToString().Contains("一致しません"), "CLI flags actual mismatch, sanitizes peer name and shows fingerprint");
    }
}
