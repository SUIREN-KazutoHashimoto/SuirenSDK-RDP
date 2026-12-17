using System.Text;

namespace SuirenSDK.RDP;

// MS-RDPECAM v2, MS-RDPEWA. WebAuthn CBOR belongs to an explicitly trusted application provider.
// The SDK never invokes a platform authenticator or opens a capture device.
internal sealed class DeviceDynamic(RdpDeviceOptions settings)
{
    private const string Camera = "RDCamera_Device_0";
    private uint? enumeration, camera, web;
    private bool selected, activated, streaming;
    private RdpDeviceRequest? assertion, sample;
    internal bool Owns(RdpDeviceRequest request) => ReferenceEquals(request,assertion) || ReferenceEquals(request,sample);
    private byte[]? fragment;
    private int offset;
    private static readonly byte[] Format = RdpWire.Build(w =>
    {
        w.Write((byte)1); w.Write(640); w.Write(480); w.Write(30); w.Write(1);
        w.Write(1); w.Write(1); w.Write((byte)1);
    });

    private static InvalidDataException Bad() => new("Invalid device channel frame.");
    private static uint Number(PacketReader p, int width) => width switch
    {
        0 => (uint)p.Byte(), 1 => (uint)p.U16(), 2 => p.U32(), _ => throw Bad()
    };

    internal void CheckCreate(byte[] data)
    {
        if (data.Length == 0 || data[0] >> 4 != 1) return;
        var p = new PacketReader(data);
        uint id = Number(p, p.Byte() & 3);
        if (id == enumeration || id == camera || id == web) throw Bad();
    }

    internal List<byte[]>? Route(byte[] data, Queue<RdpEvent> events, uint? display = null)
    {
        var p = new PacketReader(data);
        int header = p.Byte(), command = header >> 4;
        uint id = Number(p, header & 3);
        bool known = id == enumeration || id == camera || id == web;
        List<byte[]> Send(byte[] bytes) => [.. Packetize(id, bytes)];
        if (command == 1)
        {
            if (known || id == display) throw Bad();
            var name = p.Take(p.Remaining).Span;
            if (settings.EnableWebAuthnRequests && web is null && name.SequenceEqual("WebAuthN_Channel\0"u8)) web = id;
            else if (settings.EnableVirtualCamera && enumeration is null && name.SequenceEqual("RDCamera_Device_Enumerator\0"u8))
                enumeration = id;
            else if (selected && camera is null && name.SequenceEqual(Encoding.ASCII.GetBytes(Camera + "\0"))) camera = id;
            else return null;
            var ok = RdpWire.Build(w => { DisplayControl.Prefix(w, 1, id); w.Write(0); });
            return id == enumeration ? [ok, .. Packetize(id, [2, 3])] : [ok];
        }
        if (!known) return null;
        if (command == 4)
        {
            p.End();
            if (id == web) { web = null; fragment = null; assertion = null; }
            else
            {
                if (id == enumeration) { enumeration = null; selected = false; }
                if (id == camera) camera = null;
                activated = streaming = false;
                sample = null;
            }
            return [RdpWire.Build(w => DisplayControl.Prefix(w, 4, id))];
        }
        if (id == web)
        {
            if (command == 2)
            {
                uint size = Number(p, (header >> 2) & 3);
                if (fragment is not null || size > 65536 || size <= p.Remaining) throw Bad();
                fragment = new byte[size]; offset = 0;
            }
            else if (command != 3) throw Bad();
            var payload = p.Take(p.Remaining);
            if (payload.IsEmpty || payload.Length > 65536 || assertion is not null) throw Bad();
            if (fragment is not null)
            {
                if (payload.Length > fragment.Length - offset) throw Bad();
                payload.CopyTo(fragment.AsMemory(offset)); offset += payload.Length;
                if (offset < fragment.Length) return [];
                payload = fragment; fragment = null;
            }
            if (payload.Span[0] >> 5 != 5) return Send([0x57, 0, 7, 0x80]); // E_INVALIDARG
            events.Enqueue(assertion = new(RdpDeviceOperation.WebAuthn, 0, payload, 65536));
            return [];
        }
        if (command != 3) throw Bad();
        var message = p.Take(p.Remaining).Span;
        if (id == enumeration)
        {
            if (selected || !message.SequenceEqual(new byte[] { 2, 4 })) throw Bad();
            selected = true;
            return Send([2, 5, .. Encoding.Unicode.GetBytes("Suiren Virtual Camera\0"), .. Encoding.ASCII.GetBytes(Camera + "\0")]);
        }
        if (!selected) throw Bad();
        switch (message)
        {
            case [2, 7] when !activated: activated = true; return Send([2, 1]);
            case [2, 8] when activated: activated = streaming = false; sample = null; return Send([2, 1]);
            case [2, 9] when activated: return Send([2, 10, 1, 0, 1, 1, 0]);
            case [2, 11, 0] when activated: return Send([2, 12, .. Format]);
            case [2, 13, 0] when activated: return Send([2, 14, .. Format]);
            case [2, 15, 0, .. var description] when activated && !streaming && description.SequenceEqual(Format):
                streaming = true; return Send([2, 1]);
            case [2, 16] when streaming: streaming = false; sample = null; return Send([2, 1]);
            case [2, 17, 0] when streaming && sample is null:
                events.Enqueue(sample = new(RdpDeviceOperation.CameraSample, 0, default, 1024 * 1024));
                return [];
            case [2, 17, 0]: return Send([2, 19, 0, 4, 0, 0, 0]);
            default: return Send([2, 2, 10, 0, 0, 0]); // OperationNotSupported
        }
    }

    internal byte[][] Reply(RdpDeviceRequest request, bool allow, ReadOnlyMemory<byte> bytes)
    {
        if (ReferenceEquals(request, assertion) && web is uint id)
        {
            assertion = null;
            return Packetize(id, allow ? [0, 0, 0, 0, .. bytes.Span] : [5, 0, 7, 0x80]);
        }
        if (ReferenceEquals(request, sample) && camera is uint channel && streaming)
        {
            if (allow && bytes.IsEmpty) throw new ArgumentException("Expected a camera sample.");
            sample = null;
            return Packetize(channel, allow ? [2, 18, 0, .. bytes.Span] : [2, 19, 0, 1, 0, 0, 0]);
        }
        throw new ArgumentException("Unknown or expired device request.");
    }

    internal static byte[][] Packetize(uint id, byte[] bytes)
    {
        var packets = new List<byte[]>();
        const int chunk = 1500;
        for (int i = 0; i < bytes.Length; i += chunk)
            packets.Add(RdpWire.Build(w =>
            {
                if (i == 0 && bytes.Length > chunk)
                {
                    DisplayControl.Prefix(w, 2, id, 8); w.Write(bytes.Length);
                }
                else DisplayControl.Prefix(w, 3, id);
                w.Write(bytes, i, Math.Min(chunk, bytes.Length - i));
            }));
        return packets.ToArray();
    }
}
