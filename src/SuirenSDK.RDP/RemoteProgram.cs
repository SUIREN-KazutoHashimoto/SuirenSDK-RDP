using System.Text;

namespace SuirenSDK.RDP;

public sealed record RdpRemoteAppResult(ushort Result, uint SystemCode) : RdpEvent
{
    public bool Launched => Result == 0;
}

/// <summary>Window metadata. Display titles as untrusted text. Missing fields retain prior values.</summary>
public sealed record RdpRemoteWindow(uint Id, bool Created, bool Deleted) : RdpEvent
{
    public string? Title { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public byte? ShowState { get; init; }
    public override string ToString() => nameof(RdpRemoteWindow);
}

// MS-RDPERP. One published alias per session. Do not accept shell paths,
// arguments or working directories from endpoint messages.
internal sealed partial class RemoteProgram(string alias)
{
    private bool started, result;
    private static InvalidDataException Bad() => new("Invalid RemoteApp message.");
    private static byte[] Order(int type, byte[] body) => RdpWire.Build(w =>
    {
        w.U16(type); w.U16(body.Length + 4); w.Write(body);
    });

    internal List<byte[]> Process(byte[] data, RdpSessionInfo info, Queue<RdpEvent> events)
    {
        var replies = new List<byte[]>();
        var p = new PacketReader(data);
        if (p.Remaining == 0) throw Bad();
        int count = 0;
        while (p.Remaining > 0)
        {
            int type = p.U16();
            var body = new PacketReader(p.Take(p.U16() - 4));
            if (++count > 256) throw Bad();
            byte[] program = Encoding.Unicode.GetBytes("||" + alias);
            if (!started)
            {
                if (type != 5) throw Bad();
                body.U32(); body.End();
                started = true;
                replies.Add(Order(5, BitConverter.GetBytes(7601u)));
                replies.Add(Order(11, BitConverter.GetBytes(0x400u))); // suppress icons
                replies.Add(Order(3, RdpWire.Build(w =>
                {
                    w.Write(0x2fu); w.U16(0); w.U16(0); w.U16(info.Width); w.U16(info.Height);
                })));
                replies.Add(Order(1, RdpWire.Build(w =>
                {
                    w.U16(0); w.U16(program.Length); w.U16(0); w.U16(0); w.Write(program);
                })));
                continue;
            }
            // Execution success is meaningful only after a correlated response
            // on a subsequent receive, never when merely queuing EXEC.
            if (type == 5) throw Bad();
            if (type == 0x80)
            {
                if (result || replies.Count > 0 || body.U16() != 0) throw Bad();
                ushort status = (ushort)body.U16();
                uint error = body.U32();
                body.U16();
                if (!body.Take(body.U16()).Span.SequenceEqual(program)) throw Bad();
                body.End();
                result = true;
                events.Enqueue(new RdpRemoteAppResult(status, error));
            }
            else if (type is 3 or 0xa or 0x24 or 0x2a or 0x2f)
            {
                // The viewer has one remote canvas and no local shell integration.
                body.Take(body.Remaining);
            }
            else throw new RdpUnsupportedException("Unsupported RemoteApp order.");
        }
        return replies;
    }

    internal static void Window(PacketReader packet, Queue<RdpEvent> events)
    {
        int length = packet.U16();
        var p = new PacketReader(packet.Take(length - 3));
        uint flags = p.U32();
        if ((flags & 0x07000000) is 0x02000000 or 0x04000000) return; // notification/desktop metadata
        if ((flags & 0x07000000) != 0x01000000) throw Bad();
        uint id = p.U32();
        if ((flags & 0xc0000000) != 0) return; // icon data not displayed on the shared canvas
        bool created = (flags & 0x10000000) != 0, deleted = (flags & 0x20000000) != 0;
        if (deleted)
        {
            if (created || p.Remaining != 0) throw Bad();
            events.Enqueue(new RdpRemoteWindow(id, false, true));
            return;
        }
        bool Has(uint field) => (flags & field) != 0;
        if (Has(2)) p.U32();
        if (Has(8)) p.Take(8);
        byte? show = Has(16) ? (byte)p.Byte() : null;
        string? title = null;
        if (Has(4))
        {
            int n = p.U16();
            if (n > 4096 || (n & 1) != 0) throw Bad();
            title = Encoding.Unicode.GetString(p.Take(n).Span);
        }
        if (Has(0x4000)) p.Take(8);
        if (Has(0x10000)) p.Take(8);
        if (Has(0x80)) p.Take(8);
        if (Has(0x8000000)) p.Take(8);
        if (Has(0x20000)) p.Byte();
        if (Has(0x40000)) p.U32();
        int? x = null, y = null, width = null, height = null;
        if (Has(0x800)) { x = unchecked((int)p.U32()); y = unchecked((int)p.U32()); }
        if (Has(0x8000)) p.Take(8);
        if (Has(0x400))
        {
            uint w = p.U32(), h = p.U32();
            if (w > 65535 || h > 65535) throw Bad();
            width = (int)w; height = (int)h;
        }
        if (Has(0x100)) p.Take(8 * p.U16());
        if (Has(0x1000)) p.Take(8);
        if (Has(0x200)) p.Take(8 * p.U16());
        p.End();
        events.Enqueue(new RdpRemoteWindow(id, created, false)
        {
            Title = title, ShowState = show, X = x, Y = y, Width = width, Height = height
        });
    }
}
