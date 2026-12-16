namespace SuirenSDK.RDP;

/// <summary>Server accepted the negotiated graphics pipeline. No frame is implied.</summary>
public sealed record RdpGraphicsPipelineReady(uint Version) : RdpEvent;
public sealed record RdpGraphicsPipelineClosed : RdpEvent;

// MS-RDPEDYC version 1 transport and MS-RDPEGFX 2.1. The server compresses messages;
// outbound commands consist only of the graphics PDU and dynamic channel header.
internal sealed class GraphicsChannel(RdpGraphicsMode mode)
{
    private uint? id;
    private GraphicsCompression? bulk;
    private GraphicsSurfaces? graphics;
    private byte[]? assembly;
    private int position;
    private const uint Version = 0x80004;
    private readonly uint profile = mode == RdpGraphicsMode.RemoteFx ? 1u : 2u; // thin client or small cache

    internal List<byte[]>? Route(byte[] data, uint? display, uint? audio, RdpSessionInfo info, Queue<RdpEvent> events,
        Action<IReadOnlyList<RdpBitmap>, int, long> emit)
    {
        var p = new PacketReader(data);
        int header = p.Byte(), command = header >> 4;
        static uint Number(PacketReader p, int size) => size switch
        {
            0 => (uint)p.Byte(), 1 => (uint)p.U16(), 2 => p.U32(),
            _ => throw new InvalidDataException("Invalid DVC field width.")
        };
        uint channel = Number(p, header & 3);
        if (command == 1)
        {
            if (channel == id || channel == display || channel == audio)
                throw new InvalidDataException("Duplicate graphics channel identifier.");
            if (!p.Take(p.Remaining).Span.SequenceEqual("Microsoft::Windows::RDS::Graphics\0"u8)) return null;
            byte[] result = RdpWire.Build(w =>
            {
                DisplayControl.Prefix(w, 1, channel);
                w.Write(id is null ? 0u : 0xc0000001u);
            });
            if (id is not null) return [result];
            id = channel;
            bulk = new();
            return [result, Send(0x12, 14, w =>
            {
                w.U16(1); w.Write(Version); w.Write(4u); w.Write(profile);
            })];
        }
        if (channel != id) return null;
        if (command == 4)
        {
            p.End();
            Clear();
            events.Enqueue(new RdpGraphicsPipelineClosed());
            return [RdpWire.Build(w => DisplayControl.Prefix(w, 4, channel))];
        }
        if (command == 2)
        {
            uint length = Number(p, (header >> 2) & 3);
            if (assembly is not null || length is 0 or > GraphicsCompression.MaxMessage || p.Remaining >= length)
                throw new InvalidDataException("Invalid graphics message size.");
            assembly = new byte[length];
            position = 0;
        }
        else if (command != 3) throw new RdpUnsupportedException("Unsupported graphics channel command.");
        if (assembly is not null)
        {
            int count = p.Remaining;
            if (count == 0 || count > assembly.Length - position) throw new InvalidDataException("Invalid graphics fragment.");
            p.Take(count).Span.CopyTo(assembly.AsSpan(position));
            position += count;
            if (position < assembly.Length) return [];
            p = new PacketReader(assembly);
            assembly = null;
        }
        int size = p.Remaining;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        var stream = new PacketReader(bulk!.Decode(p));
        var send = new List<byte[]>();
        int countPdu = 0, pixels = 0;
        while (stream.Remaining > 0)
        {
            int type = stream.U16();
            int flags = stream.U16();
            uint bytes = stream.U32();
            if (flags != 0 || bytes < 8 || bytes - 8 > stream.Remaining || ++countPdu > 8192)
                throw new InvalidDataException("Invalid graphics command header.");
            var body = new PacketReader(stream.Take((int)bytes - 8));
            if (graphics is null)
            {
                if (type != 0x13 || body.U32() != Version || body.U32() != 4 || body.U32() != profile)
                    throw new RdpUnsupportedException("Unexpected graphics capability selection.");
                graphics = new();
                events.Enqueue(new RdpGraphicsPipelineReady(Version));
            }
            else if (graphics.Process(type, body, info, ref pixels) is { } frame)
            {
                if (send.Count >= 256) throw new InvalidDataException("Too many graphics frames.");
                emit(frame.Pixels, size, start);
                size = 0;
                start = System.Diagnostics.Stopwatch.GetTimestamp();
                send.Add(Send(0x0d, 12, w => { w.Write(0u); w.Write(frame.Id); w.Write(frame.Count); }));
            }
            body.End();
        }
        if (countPdu == 0) throw new InvalidDataException("Empty graphics stream.");
        if (size != 0) emit(Array.Empty<RdpBitmap>(), size, start);
        return send;
    }

    private byte[] Send(int type, int length, Action<BinaryWriter> write) => RdpWire.Build(w =>
    {
        DisplayControl.Prefix(w, 3, id!.Value);
        w.U16(type); w.U16(0); w.Write(8 + length);
        write(w);
    });

    internal void Clear()
    {
        if (assembly is not null) Array.Clear(assembly);
        assembly = null;
        bulk?.Clear(); bulk = null;
        graphics?.Clear(); graphics = null;
        id = null;
    }
}
