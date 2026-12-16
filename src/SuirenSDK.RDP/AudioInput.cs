namespace SuirenSDK.RDP;

public sealed record RdpAudioInputReady(RdpPcmFormat Format, int FramesPerPacket) : RdpEvent
{
    public int PacketBytes => checked(Format.BytesPerFrame * FramesPerPacket);
}
public sealed record RdpAudioInputClosed : RdpEvent;

// MS-RDPEAI over MS-RDPEDYC v1. Accept only AUDIO_INPUT and user-provided PCM.
internal sealed class AudioInput
{
    private uint? channel;
    internal uint? Channel => channel;
    private bool negotiated;
    private RdpPcmFormat[]? formats;
    private RdpAudioInputReady? active;
    private byte[]? assembly;
    private int cursor;

    internal byte[][]? Route(byte[] data, uint? displayChannel, Queue<RdpEvent> events)
    {
        var p = new PacketReader(data);
        int header = p.Byte(), cmd = header >> 4;
        static uint Number(PacketReader p, int size) => size switch
        {
            0 => (uint)p.Byte(), 1 => (uint)p.U16(), 2 => p.U32(),
            _ => throw new InvalidDataException("Invalid DVC number.")
        };
        uint id = Number(p, header & 3);
        if (cmd == 1)
        {
            if (id == channel || id == displayChannel) throw new InvalidDataException("Duplicate DVC identifier.");
            if (!p.Take(p.Remaining).Span.SequenceEqual("AUDIO_INPUT\0"u8)) return null;
            bool accepted = channel is null;
            if (accepted) channel = id;
            return [RdpWire.Build(w => { DisplayControl.Prefix(w, 1, id); w.Write(accepted ? 0u : 0xc0000001u); })];
        }
        if (id != channel) return null;
        if (cmd == 4)
        {
            p.End();
            channel = null;
            negotiated = false;
            formats = null;
            active = null;
            assembly = null;
            events.Enqueue(new RdpAudioInputClosed());
            return [RdpWire.Build(w => DisplayControl.Prefix(w, 4, id))];
        }
        if (cmd == 2)
        {
            uint length = Number(p, (header >> 2) & 3);
            if (assembly is not null || length is 0 or > 65536 || p.Remaining >= length)
                throw new InvalidDataException("Invalid audio DVC assembly.");
            assembly = new byte[length];
            cursor = 0;
        }
        else if (cmd != 3) throw new RdpUnsupportedException("Unsupported audio DVC command.");
        if (assembly is not null)
        {
            if (p.Remaining == 0 || p.Remaining > assembly.Length - cursor)
                throw new InvalidDataException("Invalid audio DVC fragment.");
            int length = p.Remaining;
            p.Take(length).Span.CopyTo(assembly.AsSpan(cursor));
            cursor += length;
            if (cursor != assembly.Length) return [];
            p = new PacketReader(assembly);
            assembly = null;
        }
        return Wrap(id, Process(p, events));
    }

    private byte[][] Process(PacketReader p, Queue<RdpEvent> events)
    {
        switch (p.Byte())
        {
            case 1 when !negotiated:
                uint version = p.U32();
                p.End();
                if (version == 0) throw new RdpUnsupportedException("Unsupported audio input version.");
                negotiated = true;
                return [Value(1, Math.Min(2u, version))];
            case 2 when negotiated && formats is null:
                uint count = p.U32(); p.U32(); // reserved size, ignore optional trailing data
                formats = RdpPcmFormat.Select(p, count);
                return [[5], RdpWire.Build(w =>
                {
                    w.Write((byte)2); w.Write(formats.Length); w.Write(9 + 18 * formats.Length);
                    foreach (var format in formats) format.Write(w);
                })];
            case 3 when formats is not null && active is null:
                uint frames = p.U32(), selected = p.U32();
                if (p.Remaining > 0) { RdpPcmFormat.Read(p); p.End(); } // optional capture-format hint
                if (selected >= formats.Length || frames == 0 || frames > 65532 / formats[selected].BytesPerFrame)
                    return [Value(4, 0x80070057)];
                active = new(formats[selected], (int)frames);
                events.Enqueue(active);
                return [Value(7, selected), Value(4, 0)];
            case 7 when active is not null && formats is not null:
                uint next = p.U32(); p.End();
                if (next >= formats.Length || active.FramesPerPacket > 65532 / formats[next].BytesPerFrame)
                    throw new InvalidDataException("Invalid audio format change.");
                active = new(formats[next], active.FramesPerPacket);
                events.Enqueue(active);
                return [Value(7, next)];
            default: throw new InvalidDataException("Unexpected audio input PDU.");
        }
    }

    internal void Clear()
    {
        channel = null;
        active = null;
        formats = null;
        negotiated = false;
        if (assembly is not null) Array.Clear(assembly);
        assembly = null;
        cursor = 0;
    }

    internal byte[][] Send(RdpAudioInputReady request, ReadOnlyMemory<byte> pcm)
    {
        if (channel is not uint id || active is null || !ReferenceEquals(active, request))
            throw new InvalidOperationException("Stale audio input format.");
        if (pcm.Length != active.PacketBytes) throw new ArgumentException("Wrong PCM packet size.", nameof(pcm));
        return Wrap(id, [[5], [6, .. pcm.Span]]);
    }

    private static byte[] Value(byte type, uint value) => RdpWire.Build(w => { w.Write(type); w.Write(value); });

    private static byte[][] Wrap(uint id, byte[][] messages)
    {
        var parts = new List<byte[]>();
        foreach (var data in messages)
        for (int offset = 0; offset < data.Length; offset += 1590)
        {
            parts.Add(RdpWire.Build(w =>
            {
                if (offset == 0 && data.Length > 1590)
                {
                    // DATA_FIRST with a two-byte total length.
                    DisplayControl.Prefix(w, 2, id, 4);
                    w.U16(data.Length);
                }
                else DisplayControl.Prefix(w, 3, id);
                w.Write(data, offset, Math.Min(data.Length - offset, 1590));
            }));
        }
        return parts.ToArray();
    }
}
