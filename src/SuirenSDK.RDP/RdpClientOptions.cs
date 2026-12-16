using System.Text;

namespace SuirenSDK.RDP;

public sealed record RdpClientOptions
{
    public int Width { get; init; } = 1024;
    public int Height { get; init; } = 768;
    public uint KeyboardLayout { get; init; } = 0x0409;
    public string? ClientName { get; init; }
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Invoked before CredSSP only when the leaf's revocation service is offline and
    /// all other certificate checks pass. Prompt for this connection only. Honor the
    /// connection deadline supplied in the token. Leaving this unset rejects the error.
    /// </summary>
    public Func<RdpRevocationWarning, CancellationToken, RdpCertificateDecision>? OnRevocationUnavailable { get; init; }

    /// <summary>
    /// Optional, per-handshake user decision for an otherwise valid self-signed server certificate.
    /// Display any name mismatch explicitly and verify the SHA-256 fingerprint independently.
    /// No approval is retained. Leaving this unset rejects the error before CredSSP.
    /// </summary>
    public Func<RdpSelfSignedWarning, CancellationToken, RdpCertificateDecision>? OnSelfSignedCertificate { get; init; }

    internal string Validate()
    {
        if (Width is < 200 or > 4096 || Height is < 200 or > 2160)
            throw new ArgumentOutOfRangeException(nameof(Width), "Unsupported desktop dimensions.");
        if (KeyboardLayout == 0) throw new ArgumentOutOfRangeException(nameof(KeyboardLayout));
        if (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(ConnectTimeout));
        string name = ClientName ?? Environment.MachineName;
        if (ClientName is null && name.Length > 15)
            name = name[..(char.IsHighSurrogate(name[14]) ? 14 : 15)];
        if (string.IsNullOrWhiteSpace(name) || name.Length > 15 || name.Contains('\0'))
            throw new ArgumentException("Client name must fit the RDP core field.", nameof(ClientName));
        _ = new UnicodeEncoding(false, false, true).GetByteCount(name);
        return name;
    }
}
