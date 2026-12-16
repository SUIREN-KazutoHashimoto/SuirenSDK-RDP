using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SuirenSDK.RDP;

internal static class SelfSignedCertificate
{
    // Equal issuer and subject alone can also describe a certificate signed by a different key.
    // A root's signature is not necessarily checked by the platform chain builder.
    internal static bool Verify(X509Certificate2 certificate)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime() ||
                !certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData) ||
                certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority))
                return false;

            var der = new AsnReader(certificate.RawDataMemory, AsnEncodingRules.DER);
            var signed = der.ReadSequence();
            der.ThrowIfNotEmpty();
            var tbs = signed.ReadEncodedValue();
            var algorithm = signed.ReadEncodedValue();
            byte[] signature = signed.ReadBitString(out int unused);
            signed.ThrowIfNotEmpty();
            if (unused != 0) return false;

            // RFC 5280 section 4.1.1.2 requires matching signature algorithms.
            var fields = new AsnReader(tbs, AsnEncodingRules.DER).ReadSequence();
            if (fields.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
                fields.ReadEncodedValue(); // optional explicit version
            fields.ReadIntegerBytes(); // serial
            if (!fields.ReadEncodedValue().Span.SequenceEqual(algorithm.Span)) return false;

            var id = new AsnReader(algorithm, AsnEncodingRules.DER).ReadSequence();
            string oid = id.ReadObjectIdentifier();
            var hash = oid switch
            {
                "1.2.840.113549.1.1.11" or "1.2.840.10045.4.3.2" => HashAlgorithmName.SHA256,
                "1.2.840.113549.1.1.12" or "1.2.840.10045.4.3.3" => HashAlgorithmName.SHA384,
                "1.2.840.113549.1.1.13" or "1.2.840.10045.4.3.4" => HashAlgorithmName.SHA512,
                _ => default
            };
            if (hash.Name is null) return false;
            if (oid.StartsWith("1.2.840.113549.1.1.", StringComparison.Ordinal))
            {
                if (id.HasData) id.ReadNull();
                id.ThrowIfNotEmpty();
                using var rsa = certificate.GetRSAPublicKey();
                return rsa is { KeySize: >= 2048 } &&
                    rsa.VerifyData(tbs.Span, signature, hash, RSASignaturePadding.Pkcs1);
            }

            id.ThrowIfNotEmpty();
            using var ec = certificate.GetECDsaPublicKey();
            return ec is { KeySize: >= 256 } &&
                ec.VerifyData(tbs.Span, signature, hash, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is AsnContentException or CryptographicException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
