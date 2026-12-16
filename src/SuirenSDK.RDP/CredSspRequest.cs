using System.Formats.Asn1;
using System.Numerics;
using System.Security.Authentication;

namespace SuirenSDK.RDP;

// MS-CSSP 2.2.1. Tokens and wrapped values are opaque to this codec.
internal sealed class CredSspRequest
{
    internal uint Version { get; init; } = 6;
    internal IReadOnlyList<byte[]> Tokens { get; init; } = [];
    internal byte[]? AuthInfo { get; init; }
    internal byte[]? PublicKeyAuth { get; init; }
    internal uint? ErrorCode { get; init; }
    internal byte[]? ClientNonce { get; init; }
    private const int MaxTokens = 8;

    private static Asn1Tag Tag(int field) => new(TagClass.ContextSpecific, field, isConstructed: true);

    internal static CredSspRequest Decode(ReadOnlyMemory<byte> frame)
    {
        if (frame.Length > CredSspFrame.MaxContentLength + 5)
            throw new InvalidDataException("CredSSP request exceeds the size limit.");
        try
        {
            var reader = new AsnReader(frame, AsnEncodingRules.DER);
            var sequence = reader.ReadSequence();
            uint version = ReadUnsigned(sequence, 0);
            if (version < 2) throw new InvalidDataException("Invalid CredSSP version.");
            var tokens = new List<byte[]>();
            if (Has(sequence, 1))
            {
                var wrap = sequence.ReadSequence(Tag(1));
                var items = wrap.ReadSequence();
                wrap.ThrowIfNotEmpty();
                while (items.HasData)
                {
                    if (tokens.Count == MaxTokens) throw new InvalidDataException("Too many CredSSP tokens.");
                    var item = items.ReadSequence();
                    tokens.Add(ReadOctets(item, 0));
                    item.ThrowIfNotEmpty();
                }
                if (tokens.Count == 0) throw new InvalidDataException("Empty CredSSP token list.");
            }
            byte[]? authInfo = Has(sequence, 2) ? ReadOctets(sequence, 2) : null;
            byte[]? pubKeyAuth = Has(sequence, 3) ? ReadOctets(sequence, 3) : null;
            uint? errorCode = Has(sequence, 4) ? ReadUnsigned(sequence, 4, isStatus: true) : null;
            byte[]? nonce = Has(sequence, 5) ? ReadOctets(sequence, 5) : null;
            sequence.ThrowIfNotEmpty();
            reader.ThrowIfNotEmpty();
            ValidateNonce(version, nonce);
            return new()
            {
                Version = version, Tokens = tokens, AuthInfo = authInfo, PublicKeyAuth = pubKeyAuth,
                ErrorCode = errorCode, ClientNonce = nonce
            };
        }
        catch (AsnContentException error)
        {
            throw new InvalidDataException("Invalid CredSSP DER request.", error);
        }
    }

    internal byte[] Encode()
    {
        if (Version is not (5 or 6))
            throw new InvalidDataException("The client only emits modern CredSSP versions.");
        ValidateNonce(Version, ClientNonce);
        if (Tokens.Count > MaxTokens) throw new InvalidDataException("Too many CredSSP tokens.");
        long dataSize = (AuthInfo?.Length ?? 0L) + (PublicKeyAuth?.Length ?? 0L) + (ClientNonce?.Length ?? 0L);
        foreach (byte[] token in Tokens) dataSize += token.Length;
        if (dataSize > CredSspFrame.MaxContentLength)
            throw new InvalidDataException("CredSSP request exceeds the size limit.");

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(Tag(0))) writer.WriteInteger((long)Version);
            if (Tokens.Count != 0)
                using (writer.PushSequence(Tag(1)))
                using (writer.PushSequence())
                    foreach (byte[] token in Tokens)
                        using (writer.PushSequence()) WriteOctets(writer, 0, token);
            if (AuthInfo is not null) WriteOctets(writer, 2, AuthInfo);
            if (PublicKeyAuth is not null) WriteOctets(writer, 3, PublicKeyAuth);
            if (ErrorCode is uint code)
                using (writer.PushSequence(Tag(4))) writer.WriteInteger((long)code);
            if (ClientNonce is not null) WriteOctets(writer, 5, ClientNonce);
        }
        // Reserve room for the DER header rather than emitting frames the reader would refuse.
        if (writer.GetEncodedLength() > CredSspFrame.MaxContentLength)
            throw new InvalidDataException("CredSSP request exceeds the size limit.");
        return writer.Encode();
    }

    // The client never accepts delegated credentials or a new nonce from its peer.
    internal void RequireServerStage(bool expectBinding)
    {
        if (ErrorCode is uint error)
            throw new AuthenticationException($"CredSSP server rejected authentication (0x{error:X8}).");
        if (Version < 5) throw new AuthenticationException("Legacy CredSSP is disabled.");
        if (AuthInfo is not null || ClientNonce is not null ||
            (expectBinding ? PublicKeyAuth is null || Tokens.Count != 0 :
                PublicKeyAuth is not null || Tokens.Count != 1))
            throw new AuthenticationException("Unexpected CredSSP server message for the current stage.");
    }

    private static bool Has(AsnReader parent, int field) =>
        parent.HasData && parent.PeekTag().HasSameClassAndValue(Tag(field));

    private static uint ReadUnsigned(AsnReader parent, int field, bool isStatus = false)
    {
        var wrapper = parent.ReadSequence(Tag(field));
        ReadOnlyMemory<byte> bytes = wrapper.ReadIntegerBytes();
        wrapper.ThrowIfNotEmpty();
        if (bytes.Length > 5) throw new InvalidDataException("CredSSP integer out of range.");
        var value = new BigInteger(bytes.Span, isUnsigned: false, isBigEndian: true);
        if (value < (isStatus ? int.MinValue : 0) || value > uint.MaxValue)
            throw new InvalidDataException("CredSSP integer out of range.");
        return value < 0 ? unchecked((uint)(int)value) : (uint)value;
    }

    private static byte[] ReadOctets(AsnReader parent, int field)
    {
        var wrapper = parent.ReadSequence(Tag(field));
        byte[] data = wrapper.ReadOctetString();
        wrapper.ThrowIfNotEmpty();
        if (data.Length == 0) throw new InvalidDataException("Empty CredSSP octet string.");
        return data;
    }

    private static void WriteOctets(AsnWriter writer, int field, byte[] data)
    {
        if (data.Length == 0) throw new InvalidDataException("Empty CredSSP octet string.");
        using (writer.PushSequence(Tag(field))) writer.WriteOctetString(data);
    }

    private static void ValidateNonce(uint version, byte[]? nonce)
    {
        if (nonce is not null && (nonce.Length != 32 || version < 5))
            throw new InvalidDataException("Invalid CredSSP nonce.");
    }
}
