using System.Buffers.Binary;
using System.Numerics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SuirenSDK.RDP;

public sealed record RdpLicenseKey(uint Version, string Scope, string Company, string Product)
{
    public override string ToString() => nameof(RdpLicenseKey);
}

/// <summary>Use a protected store local to the licensed device. Never log the contents.
/// Read returns a fresh copy, cleared by the SDK. Write must copy before returning.</summary>
public interface IRdpLicenseStore
{
    byte[]? Read(RdpLicenseKey key);
    void Write(RdpLicenseKey key, ReadOnlyMemory<byte> license);
}

/// <summary>Explicit device licensing. Pin the terminal server's licensing certificate
/// independently of the TLS certificate. Provide the stable 16-byte hardware identity
/// of the licensed device. A new license may be requested only with explicit opt-in.</summary>
public sealed record RdpLicenseOptions(IRdpLicenseStore Store, string CertificateSha256, ReadOnlyMemory<byte> DeviceId)
{
    public bool RequestNewLicense { get; init; }
    public override string ToString() => nameof(RdpLicenseOptions);
    internal void Validate()
    {
        if (Store is null || CertificateSha256 is not { Length: 64 } || !CertificateSha256.All(char.IsAsciiHexDigit) ||
            DeviceId.Length != 16 || DeviceId.Span.IndexOfAnyExcept((byte)0) < 0)
            throw new ArgumentException("Invalid RDS licensing configuration.");
    }
}

// MS-RDPELE 3.3.5 and 5.1. The protocol's legacy primitives are confined to
// the license exchange inside strict RDP TLS. No Standard RDP Security mode.
internal sealed class RdsLicensing : IDisposable
{
    private byte[] mac = [], key = [];
    private readonly byte[] hardware = new byte[20];
    private readonly List<RdpLicenseKey> products = [];
    private bool challenged, completed, existing;
    private const uint Platform = 0x08000000; // Windows 10 or later, no Microsoft ISV identity.
    private static InvalidDataException Bad() => new("Invalid RDS license exchange.");
    private static void Clear(params byte[][] arrays)
    {
        foreach (byte[] bytes in arrays) CryptographicOperations.ZeroMemory(bytes);
    }

    private static byte[] Digest(HashAlgorithmName name, params byte[][] parts)
    {
        using var hash = IncrementalHash.CreateHash(name);
        foreach (var part in parts) hash.AppendData(part);
        return hash.GetHashAndReset();
    }

    internal static (byte[] Mac, byte[] Key) Keys(byte[] premaster, byte[] client, byte[] server)
    {
        static byte[] Expand(byte[] secret, byte[] first, byte[] second)
        {
            var output = new byte[48];
            for (int i = 0; i < 3; i++)
            {
                byte[] prefix = Enumerable.Repeat((byte)('A' + i), i + 1).ToArray();
                byte[] inner = Digest(HashAlgorithmName.SHA1, prefix, secret, first, second);
                byte[] block = Digest(HashAlgorithmName.MD5, secret, inner);
                block.CopyTo(output, i * 16);
                Clear(inner, block);
            }
            return output;
        }
        var master = Expand(premaster, client, server);
        var session = Expand(master, server, client);
        var second = session[16..32];
        try { return (session[..16], Digest(HashAlgorithmName.MD5, second, client, server)); }
        finally { Clear(master, session, second); }
    }

    internal static byte[] Sign(byte[] salt, byte[] bytes)
    {
        byte[] inner = Digest(HashAlgorithmName.SHA1, salt, Enumerable.Repeat((byte)0x36,40).ToArray(),
            BitConverter.GetBytes(bytes.Length), bytes);
        try { return Digest(HashAlgorithmName.MD5, salt, Enumerable.Repeat((byte)0x5c,48).ToArray(), inner); }
        finally { Clear(inner); }
    }

    internal static byte[] Crypt(byte[] secret, ReadOnlySpan<byte> bytes)
    {
        Span<byte> table = stackalloc byte[256];
        for (int i = 0; i < 256; i++) table[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + table[i] + secret[i % secret.Length]) & 255;
            (table[i], table[j]) = (table[j], table[i]);
        }
        byte[] result = new byte[bytes.Length];
        j = 0;
        for (int n = 0; n < bytes.Length; n++)
        {
            int i = (n + 1) & 255;
            j = (j + table[i]) & 255;
            (table[i], table[j]) = (table[j], table[i]);
            result[n] = (byte)(bytes[n] ^ table[(table[i] + table[j]) & 255]);
        }
        CryptographicOperations.ZeroMemory(table);
        return result;
    }

    private static ReadOnlyMemory<byte> Blob(PacketReader p, int type)
    {
        int actual = p.U16();
        if (type >= 0 && type != actual) throw Bad();
        return p.Take(p.U16());
    }
    private static ReadOnlyMemory<byte> Field(PacketReader p, int limit)
    {
        uint len = p.U32();
        if (len == 0 || len > limit) throw Bad();
        return p.Take((int)len);
    }
    private static string Unicode(PacketReader p)
    {
        var value = Field(p, 1024).Span;
        if (value.Length < 4 || value.Length % 2 != 0 || value[^1] != 0 || value[^2] != 0) throw Bad();
        string result = new UnicodeEncoding(false, false, true).GetString(value[..^2]);
        if (result.Any(char.IsControl)) throw Bad();
        return result;
    }
    private static string Scope(ReadOnlyMemory<byte> field)
    {
        var bytes = field.Span;
        if (bytes.Length is < 2 or > 256 || bytes[^1] != 0 || bytes[..^1].IndexOfAnyExceptInRange((byte)32,(byte)126) >= 0)
            throw Bad();
        return Encoding.ASCII.GetString(bytes[..^1]);
    }
    private static void WriteBlob(BinaryWriter w, int type, byte[] value)
    {
        w.U16(type); w.U16(value.Length); w.Write(value);
    }

    private static byte[] Packet(int type, Action<BinaryWriter> body) => RdpWire.Build(w =>
    {
        w.Write(0x80u); w.Write((byte)type); w.Write((byte)3); w.U16(0);
        body(w);
        if (w.BaseStream.Length > 16383) throw Bad();
        w.BaseStream.Position = 6;
        w.U16((int)w.BaseStream.Length - 4);
    });

    private static PacketReader Read(ReadOnlyMemory<byte> packet, out int kind)
    {
        var p = new PacketReader(packet);
        if ((p.U16() & ~0x200) != 0x80 || p.U16() != 0) throw Bad();
        kind = p.Byte();
        if ((p.Byte() & 15) != 3 || p.U16() != packet.Length - 4) throw Bad();
        return p;
    }

    private static RSAParameters ServerKey(ReadOnlyMemory<byte> bytes, string fingerprint)
    {
        // X.509 v2, root first. An independently provisioned exact leaf pin
        // authenticates this protocol-specific key in addition to the outer TLS.
        var certs = new PacketReader(bytes);
        if ((certs.U32() & 0x7fffffff) != 2) throw new RdpUnsupportedException("X.509 licensing certificate required.");
        uint count = certs.U32();
        if (count is < 2 or > 200) throw Bad();
        ReadOnlyMemory<byte> leaf = default;
        for (int i = 0; i < count; i++) leaf = Field(certs, 16383);
        certs.Take(8 + (int)count * 4);
        certs.End();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(leaf.Span), Convert.FromHexString(fingerprint)))
            throw new AuthenticationException("Licensing certificate mismatch.");
        using var certificate = X509CertificateLoader.LoadCertificate(leaf.Span);
        var now = DateTime.UtcNow;
        using var rsa = certificate.GetRSAPublicKey();
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime() ||
            rsa is null || rsa.KeySize is < 2048 or > 4096) throw new AuthenticationException("Invalid licensing certificate.");
        return rsa.ExportParameters(false);
    }

    internal byte[] Begin(ReadOnlyMemory<byte> message, RdpLicenseOptions options, string user, string machine)
    {
        if (key.Length != 0 || completed) throw Bad();
        options.Validate();
        var p = Read(message,out int kind);
        if (kind != 1) throw Bad();
        byte[] server = p.Take(32).ToArray();
        uint version = p.U32();
        string company = Unicode(p), product = Unicode(p);
        if (!Blob(p,13).Span.SequenceEqual(new byte[] {1,0,0,0})) throw Bad();
        var rsa = ServerKey(Blob(p,3), options.CertificateSha256);
        uint count = p.U32();
        if (count is 0 or > 32) throw Bad();
        for (int i = 0; i < count; i++) products.Add(new(version, Scope(Blob(p,14)), company, product));
        p.End();
        byte[]? license = null;
        foreach (var item in products)
        {
            license = options.Store.Read(item);
            if (license is not null) break;
        }
        existing = license is not null;
        if (!existing && !options.RequestNewLicense) throw new RdpUnsupportedException("No matching device license.");
        byte[] premaster = RandomNumberGenerator.GetBytes(48);
        try
        {
            if (license is { Length: 0 or > 12000 }) throw Bad();
            var client = RandomNumberGenerator.GetBytes(32);
            (mac,key) = Keys(premaster,client,server);
            BinaryPrimitives.WriteUInt32LittleEndian(hardware,Platform);
            options.DeviceId.CopyTo(hardware.AsMemory(4));
            // MS-RDPBCGR 5.3.4.1: little endian, modulus size plus eight zero bytes.
            var encrypted = new byte[rsa.Modulus!.Length + 8];
            var value = BigInteger.ModPow(new BigInteger(premaster,true,false),
                new BigInteger(rsa.Exponent!,true,true),new BigInteger(rsa.Modulus,true,true));
            if (!value.TryWriteBytes(encrypted,out _,true,false)) throw Bad();
            return Packet(existing ? 0x12 : 0x13, w =>
            {
                w.Write(1u); w.Write(Platform); w.Write(client); WriteBlob(w,2,encrypted);
                if (license is not null)
                {
                    WriteBlob(w,1,license); WriteBlob(w,9,Crypt(key,hardware)); w.Write(Sign(mac,hardware));
                }
                else
                {
                    static byte[] Name(string s)
                    {
                        if (s.Length is 0 or > 256 || s.Any(c => c is < ' ' or > '~'))
                            throw new RdpUnsupportedException("Licensing requires an ASCII user and machine name.");
                        return Encoding.ASCII.GetBytes(s + "\0");
                    }
                    WriteBlob(w,15,Name(user)); WriteBlob(w,16,Name(machine));
                }
            });
        }
        finally { Clear(premaster); if (license is not null) Clear(license); }
    }

    internal byte[]? Continue(ReadOnlyMemory<byte> message, IRdpLicenseStore store)
    {
        if (key.Length == 0 || completed) throw Bad();
        var p = Read(message,out int kind);
        if (kind == 0xff)
        {
            SessionActivation.RequireValidLicense(message);
            completed = true;
            return null;
        }
        if (kind is not (2 or 3 or 4) || (kind == 2 && challenged) || (kind == 4 && !existing)) throw Bad();
        if (kind == 2) p.U32();
        var data = Blob(p,kind == 2 ? -1 : 9);
        if (data.IsEmpty || (kind == 2 && data.Length > 256)) throw Bad();
        var check = p.Take(16);
        p.End();
        var clear = Crypt(key,data.Span);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(check.Span,Sign(mac,clear)))
                throw new AuthenticationException("Invalid licensing integrity check.");
            if (kind == 2)
            {
                challenged = true;
                var response = RdpWire.Build(w =>
                {
                    w.U16(0x100); w.U16(0x100); w.U16(3); w.U16(clear.Length); w.Write(clear);
                });
                byte[] combined = [.. response, .. hardware];
                try
                {
                    return Packet(0x15, w =>
                    {
                        WriteBlob(w,9,Crypt(key,response)); WriteBlob(w,9,Crypt(key,hardware)); w.Write(Sign(mac,combined));
                    });
                }
                finally { Clear(response,combined); }
            }
            var info = new PacketReader(clear);
            var product = new RdpLicenseKey(info.U32(), Scope(Field(info,256)), Unicode(info), Unicode(info));
            var cal = Field(info,12000);
            info.End();
            if (!products.Contains(product)) throw Bad();
            store.Write(product,cal);
            completed = true;
            return null;
        }
        finally { Clear(clear); }
    }

    internal static async Task ExchangeAsync(McsConnection mcs, ReadOnlyMemory<byte> first, RdpClientOptions options,
        string user, CancellationToken token)
    {
        var settings = options.Licensing!;
        using var exchange = new RdsLicensing();
        byte[]? reply;
        try { reply = exchange.Begin(first, settings, user, options.Validate()); }
        catch (Exception e) when (e is CryptographicException or AuthenticationException or RdpUnsupportedException)
        {
            // ST_TOTAL_ABORT. An invalid certificate or missing license is never a success.
            uint reason = e is RdpUnsupportedException ? 2u : 1u;
            await mcs.SendAsync(Packet(255,w => { w.Write(reason); w.Write(1u); WriteBlob(w,4,[]); }), token)
                .ConfigureAwait(false);
            throw new RdpNegotiationException("RDS licensing unavailable.");
        }
        while (reply is not null)
        {
            try { await mcs.SendAsync(reply,token).ConfigureAwait(false); }
            finally { Clear(reply); }
            reply = exchange.Continue(await mcs.ReceiveAsync(token).ConfigureAwait(false), settings.Store);
        }
    }

    public void Dispose()
    {
        completed = true;
        Clear(key,mac,hardware);
    }
}
