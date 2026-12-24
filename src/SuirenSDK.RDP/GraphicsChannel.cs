namespace SuirenSDK.RDP;

/// <summary>Server accepted the negotiated graphics pipeline. No frame is implied.</summary>
public sealed record RdpGraphicsPipelineReady(uint Version) : RdpEvent
{
    public RdpGraphicsMode Mode { get; init; }
}
public sealed record RdpGraphicsPipelineClosed : RdpEvent;

// MS-RDPEDYC version 1 transport and MS-RDPEGFX 2.1. The server compresses messages;
// outbound commands consist only of the graphics PDU and dynamic channel header.
internal sealed class GraphicsChannel(RdpGraphicsMode mode, Func<bool>? canDecode = null)
{
    private uint? id;
    internal uint? Channel => id;
    private GraphicsCompression? bulk;
    private GraphicsSurfaces? graphics;
    private byte[]? assembly;
    private int position;
    private readonly List<(uint Version, uint Flags)> offered = [];

    private byte[] Offer(RdpSessionInfo info)
    {
        offered.Clear();
        offered.Add(mode == RdpGraphicsMode.RemoteFx ? (0x80004u, 1u) :
            (0x80004u, 2u));
        if (mode is RdpGraphicsMode.Avc420 or RdpGraphicsMode.Avc444 or RdpGraphicsMode.Avc444V2 &&
            info.Width <= 4096 && info.Height <= 4096 &&
            ((info.Width + 15) & ~15) * ((info.Height + 15) & ~15) <= 4096 * 2304 &&
            (canDecode ?? MediaFoundationAvc.Available)())
        {
            offered.Add((0x80105, 0x12));
            if (mode is RdpGraphicsMode.Avc444 or RdpGraphicsMode.Avc444V2)
                offered.Add((0xa0002, 2));
            if (mode == RdpGraphicsMode.Avc444V2) offered.Add((0xa0100, 0));
        }
        return Send(0x12, 2 + offered.Sum(c => c.Version == 0xa0100 ? 24 : 12), w =>
        {
            w.U16(offered.Count);
            foreach (var item in offered)
            {
                w.Write(item.Version);
                if (item.Version == 0xa0100) { w.Write(16u); w.Write(new byte[16]); }
                else { w.Write(4u); w.Write(item.Flags); }
            }
        });
    }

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
            return [result, Offer(info)];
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
            if (assembly is not null || length is 0 or > GraphicsCompression.MaxMessage || p.Remaining > length)
                throw new InvalidDataException("Invalid graphics message size.");
            // MS-RDPEDYC 3.1.5.2.3 allows DATA_FIRST without a following
            // DATA packet when the declared message fits in this PDU.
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
        string check = "ZGFX";
        int? commandId = null, codecId = null;
        try
        {
            int size = p.Remaining;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            var stream = new PacketReader(bulk!.Decode(p));
            check = "Header";
            var send = new List<byte[]>();
            int countPdu = 0, pixels = 0;
            while (stream.Remaining > 0)
            {
                check = "Header";
                commandId = null;
                codecId = null;
                int type = stream.U16();
                commandId = type;
                int flags = stream.U16();
                uint bytes = stream.U32();
                if (flags != 0 || bytes < 8 || bytes - 8 > stream.Remaining || ++countPdu > 8192)
                    throw new InvalidDataException("Invalid graphics command header.");
                check = "Command";
                var content = stream.Take((int)bytes - 8);
                if (type is 1 or 2 && content.Length >= 4)
                    codecId = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(content.Span[2..]);
                var body = new PacketReader(content);
                if (graphics is null)
                {
                    if (type != 0x13 || body.Remaining is not (12 or 24)) throw new InvalidDataException("Expected graphics capabilities.");
                    uint version = body.U32(), length = body.U32();
                    if (length != body.Remaining || length != (version == 0xa0100 ? 16 : 4))
                        throw new InvalidDataException("Invalid capability size.");
                    uint bits = body.U32();
                    if (length == 16 && body.Take(12).Span.IndexOfAnyExcept((byte)0) >= 0)
                        throw new InvalidDataException("Reserved capability data.");
                    // MS-RDPEGFX 1.7, 2.2.3.1-4: use the server's confirmed
                    // flags only for a version offered by this client.
                    const uint thin = 1, small = 2, avc420 = 0x10, avcDisabled = 0x20;
                    RdpUnsupportedException Unsupported() => new("Unexpected graphics capability selection. " +
                        $"Receive=Graphics Check=Capabilities Version=0x{version:X8} Flags=0x{bits:X8}.");
                    if (!offered.Any(c => c.Version == version)) throw Unsupported();
                    var fallback = (bits & thin) != 0 ? RdpGraphicsMode.RemoteFx : RdpGraphicsMode.Progressive;
                    var selected = version switch
                    {
                        0x80004 when (bits & ~(thin | small)) == 0 => fallback,
                        0x80105 when (bits & ~(thin | small | avc420)) == 0 =>
                            (bits & avc420) != 0 ? RdpGraphicsMode.Avc420 : fallback,
                        0xa0002 when (bits & ~(small | avcDisabled)) == 0 =>
                            (bits & avcDisabled) == 0 ? RdpGraphicsMode.Avc444 : fallback,
                        0xa0100 when bits == 0 => RdpGraphicsMode.Avc444V2,
                        _ => throw Unsupported()
                    };
                    graphics = new(selected, smallCache: (bits & (thin | small)) != 0);
                    events.Enqueue(new RdpGraphicsPipelineReady(version) { Mode = selected });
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
        catch (RdpUnsupportedException error) when (error.Message == "AVC codec not negotiated.")
        {
            error.Data[metadataKey] = (commandId, codecId, "AvcNegotiation");
            throw;
        }
        catch (InvalidDataException error)
        {
            // Map only fixed local categories and protocol identifiers. Never
            // forward a decoder exception message, packet bytes or coordinates.
            check = RemoteFx.ProgressiveDiagnostic(error) ?? ClearBitmap.Diagnostic(error) ?? error.Message switch
            {
                "Invalid NSCodec bitmap." => "NSCodec",
                "Invalid ClearCodec stream." => "ClearCodec",
                "Invalid AVC picture header." => "H264",
                "Invalid AVC graphics update." => "AvcRegions",
                "Invalid graphics surface operation." => "Surface",
                "Unexpected trailing RDP data." => "TrailingData",
                _ => check
            };
            error.Data[metadataKey] = (commandId, codecId, check);
            error.Data[detailKey] = $"Receive=Graphics Check={check}" +
                (commandId.HasValue ? $" Command={commandId}" : "") +
                (codecId.HasValue ? $" Codec={codecId}" : "") + ".";
            throw;
        }
    }

    private static readonly object metadataKey = new();
    internal static (int? Command, int? Codec, string Check)? Metadata(Exception error) =>
        error.Data[metadataKey] as (int?, int?, string)?;

    private static readonly object detailKey = new();
    internal static string? Diagnostic(Exception error) => error.Data[detailKey] as string;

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
