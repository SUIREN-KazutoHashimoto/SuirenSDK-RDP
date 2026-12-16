namespace SuirenSDK.RDP;

/// <summary>Reads one DER TSRequest envelope from the already validated TLS transport.
/// This is framing only; no credential, ASN.1 field or SPNEGO processing occurs here.</summary>
internal static class CredSspFrame
{
    internal const int MaxContentLength = 128 * 1024;

    internal static async ValueTask<byte[]> ReadAsync(Stream tls, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(tls);
        byte[] header = new byte[2];
        await tls.ReadExactlyAsync(header.AsMemory(0, 2), token).ConfigureAwait(false);
        if (header[0] != 0x30) throw new InvalidDataException("Expected a CredSSP DER sequence.");

        return await ReadBodyAsync(tls, header, token).ConfigureAwait(false);
    }

    internal static async ValueTask<byte[]> ReadBodyAsync(Stream tls, byte[] prefix, CancellationToken token)
    {
        byte[] header = new byte[5];
        prefix.AsSpan(0, 2).CopyTo(header);
        int size = header[1];
        int headerSize = 2;
        if (size >= 0x80)
        {
            int lengthBytes = size & 0x7f;
            if (lengthBytes is < 1 or > 3)
                throw new InvalidDataException("Unsupported CredSSP DER length.");
            await tls.ReadExactlyAsync(header.AsMemory(2, lengthBytes), token).ConfigureAwait(false);
            headerSize += lengthBytes;
            size = 0;
            for (int i = 2; i < headerSize; i++) size = (size << 8) | header[i];
            if (header[2] == 0 || size < 128)
                throw new InvalidDataException("Non-minimal CredSSP DER length.");
        }

        if (size is < 1 or > MaxContentLength)
            throw new InvalidDataException("CredSSP frame size is outside the SDK limit.");
        byte[] frame = new byte[headerSize + size];
        header.AsSpan(0, headerSize).CopyTo(frame);
        await tls.ReadExactlyAsync(frame.AsMemory(headerSize), token).ConfigureAwait(false);
        return frame;
    }
}
