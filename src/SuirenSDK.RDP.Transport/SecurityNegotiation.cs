using System.Buffers.Binary;

namespace SuirenSDK.RDP;

public readonly record struct SecuritySelection(byte ServerFlags);

public sealed class RdpNegotiationException : IOException
{
    public uint? ServerFailureCode { get; }
    internal RdpNegotiationException(string message, uint? serverFailureCode = null)
        : base(message) => ServerFailureCode = serverFailureCode;
}

/// <summary>X.224 security negotiation only. Success is not an authenticated RDP session.</summary>
public static class SecurityNegotiation
{
    private const byte Request = 1, Response = 2, Failure = 3;
    private const uint Tls = 1, Hybrid = 2;
    private const int FrameLength = 19;

    public static byte[] CreateRequest()
    {
        byte[] data = [3, 0, 0, FrameLength, 14, 0xE0, 0, 0, 0, 0, 0,
                       Request, 0, 8, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(15), Tls | Hybrid);
        return data;
    }

    public static SecuritySelection ParseConfirm(ReadOnlySpan<byte> data)
    {
        if (data.Length != FrameLength || data[0] != 3 || data[1] != 0 ||
            BinaryPrimitives.ReadUInt16BigEndian(data[2..]) != FrameLength ||
            data[4] != 14 || data[5] != 0xD0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[13..]) != 8)
            throw new RdpNegotiationException("Unsupported or invalid X.224 connection confirmation.");

        uint value = BinaryPrimitives.ReadUInt32LittleEndian(data[15..]);
        if (data[11] == Failure)
            throw new RdpNegotiationException("The server rejected RDP security negotiation.", value);
        if (data[11] != Response || value != Hybrid)
            throw new RdpNegotiationException("An explicit NLA/CredSSP selection is required.");

        return new SecuritySelection(data[12]);
    }

    /// <summary>Reads one confirmation, leaving any subsequent data in the caller's stream.</summary>
    public static async ValueTask<SecuritySelection> ReadConfirmAsync(
        Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] data = new byte[FrameLength];
        await stream.ReadExactlyAsync(data.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
        if (data[0] != 3 || data[1] != 0 ||
            BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2)) != FrameLength)
            throw new RdpNegotiationException("Unsupported or invalid TPKT confirmation header.");
        await stream.ReadExactlyAsync(data.AsMemory(4), cancellationToken).ConfigureAwait(false);
        return ParseConfirm(data);
    }
}
