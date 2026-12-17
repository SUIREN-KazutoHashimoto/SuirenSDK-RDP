using System.Buffers.Binary;
using System.Text;

namespace SuirenSDK.RDP;

/// <summary>An untrusted broker referral. The failed connection is closed.
/// Verify the FQDN independently before starting a new connection with fresh credentials.</summary>
public sealed class RdpBrokerReferralException : IOException
{
    public string TargetFqdn { get; }
    public uint SessionId { get; }
    internal RdpBrokerReferralException(string fqdn, uint id) : base("RDS broker requested redirection. Verify the new destination.")
    { TargetFqdn = fqdn; SessionId = id; }
}

// MS-RDPBCGR 2.2.13. No redirect is followed internally. Never retain server-
// supplied usernames, passwords, certificates, cookies or addresses.
internal static class ConnectionBroker
{
    internal static bool ValidName(string value, int limit) => value.Length > 0 && value.Length <= limit &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
        char.IsAsciiLetterOrDigit(value[0]) && char.IsAsciiLetterOrDigit(value[^1]);

    internal static byte[] ConnectionRequest(string? collection)
    {
        var standard = SecurityNegotiation.CreateRequest();
        if (collection is null) return standard;
        if (!ValidName(collection, 64)) throw new ArgumentException("Invalid RDS collection.");
        var route = Encoding.ASCII.GetBytes("tsv://MS Terminal Services Plugin.1." + collection + "\r\n");
        byte[] result = [.. standard[..11], .. route, .. standard[11..]];
        result[3] = checked((byte)result.Length);
        result[4] = checked((byte)(result.Length - 5));
        return result;
    }

    internal static bool IsReferral(ReadOnlyMemory<byte> data) =>
        data.Length >= 6 && BinaryPrimitives.ReadUInt16LittleEndian(data.Span[2..]) == 0x1a;

    internal static void Parse(ReadOnlyMemory<byte> data)
    {
        var p = new PacketReader(data);
        if (p.U16() != data.Length || p.U16() != 0x1a) throw Bad();
        p.Take(4); // source and padding
        int bytes = p.Remaining;
        if (p.U16() != 0x400) throw Bad();
        int size = p.U16();
        if (bytes - size is not (0 or 1)) throw Bad();
        var fields = new PacketReader(p.Take(size - 4));
        uint id = fields.U32(), flags = fields.U32();
        if ((flags & ~0x1fbffu) != 0) throw Bad();
        string? fqdn = null;
        foreach (uint flag in new uint[] { 1,2,4,8,16,0x100,0x200,0x1000,0x8000,0x10000,0x800 })
        {
            if ((flags & flag) == 0) continue;
            uint len = fields.U32();
            if (len > fields.Remaining) throw Bad();
            var field = fields.Take((int)len);
            if (flag != 0x100) continue;
            if (len is < 4 or > 510 || len % 2 != 0 || field.Span[^1] != 0 || field.Span[^2] != 0) throw Bad();
            fqdn = Encoding.Unicode.GetString(field.Span[..^2]);
            if (!fqdn.Contains('.') || !ValidName(fqdn,253) || Uri.CheckHostName(fqdn) != UriHostNameType.Dns ||
                fqdn.Split('.').Any(label => !ValidName(label,63) || label.Contains('_'))) throw Bad();
        }
        if (fields.Remaining is not (0 or 8)) throw Bad();
        if ((flags & 128) != 0) return;
        if (fqdn is null || (flags & 0x40) != 0)
            throw new RdpUnsupportedException("Broker referral requires an unsupported target or authentication method.");
        throw new RdpBrokerReferralException(fqdn, id);
    }

    private static InvalidDataException Bad() => new("Invalid broker redirection.");
}
