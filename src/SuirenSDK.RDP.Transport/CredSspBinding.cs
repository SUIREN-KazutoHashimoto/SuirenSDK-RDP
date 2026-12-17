using System.Security.Cryptography;

namespace SuirenSDK.RDP;

// MS-CSSP 3.1.5. Hash the SubjectPublicKey bits, not the entire SPKI or certificate.
internal static class CredSspBinding
{
    internal static byte[] Compute(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> subjectPublicKey,
        bool serverToClient)
    {
        if (nonce.Length != 32) throw new ArgumentException("Expected a 32-byte nonce.", nameof(nonce));
        if (subjectPublicKey.IsEmpty) throw new ArgumentException("Missing public key.", nameof(subjectPublicKey));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(serverToClient ? "CredSSP Server-To-Client Binding Hash\0"u8 :
            "CredSSP Client-To-Server Binding Hash\0"u8);
        hash.AppendData(nonce);
        hash.AppendData(subjectPublicKey);
        return hash.GetHashAndReset();
    }

    internal static bool VerifyServer(ReadOnlySpan<byte> authenticatedPlaintext, ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> subjectPublicKey)
        => CryptographicOperations.FixedTimeEquals(authenticatedPlaintext,
            Compute(nonce, subjectPublicKey, serverToClient: true));
}
