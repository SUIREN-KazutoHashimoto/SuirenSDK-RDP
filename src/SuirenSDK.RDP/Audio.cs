using System.Diagnostics;

namespace SuirenSDK.RDP;

/// <summary>Interleaved signed 16-bit PCM in little-endian order.</summary>
public sealed record RdpPcmFormat(int SampleRate, int Channels)
{
    public int BytesPerFrame => Channels * 2;

    internal static RdpPcmFormat? Read(PacketReader p)
    {
        int tag = p.U16(), channels = p.U16();
        uint rate = p.U32(), average = p.U32();
        int align = p.U16(), bits = p.U16(), extra = p.U16();
        p.Take(extra);
        if (tag != 1 || channels is not (1 or 2) || rate is < 8000 or > 48000 ||
            align != 2 * channels || average != rate * align || bits != 16 || extra != 0) return null;
        return new((int)rate, channels);
    }

    internal void Write(BinaryWriter w)
    {
        w.U16(1); w.U16(Channels); w.Write(SampleRate); w.Write(SampleRate * BytesPerFrame);
        w.U16(BytesPerFrame); w.U16(16); w.U16(0);
    }

    internal static RdpPcmFormat[] Select(PacketReader p, uint count)
    {
        if (count > 256) throw new InvalidDataException("Invalid audio format count.");
        var formats = new List<RdpPcmFormat>();
        for (int i = 0; i < count; i++)
            if (Read(p) is { } format && formats.Count < 32 && !formats.Contains(format)) formats.Add(format);
        return formats.ToArray();
    }
}

public sealed record RdpAudioOutputReady(IReadOnlyList<RdpPcmFormat> Formats) : RdpEvent;
public sealed record RdpAudioOutputClosed : RdpEvent;
public sealed record RdpAudioBlock : RdpEvent
{
    public RdpPcmFormat Format { get; }
    public ReadOnlyMemory<byte> Pcm { get; }
    internal RdpAudioBlock(RdpPcmFormat format, ReadOnlyMemory<byte> data) { Format = format; Pcm = data; }
    public override string ToString() => nameof(RdpAudioBlock);
}

public sealed partial class RdpSession
{
    private readonly AudioOutput? outputAudio;
    private readonly AudioInput? inputAudio;

    /// <summary>Confirm a played or deliberately discarded block in receive order.</summary>
    public ValueTask ConfirmAudioAsync(RdpAudioBlock block, CancellationToken token = default) =>
        SendChannelMessageAsync("rdpsnd", () => outputAudio?.Confirm(block) ?? throw new RdpException(RdpError.Unsupported), token);

    /// <summary>Submit exactly one PCM packet for the active input request. No samples are captured by this SDK.</summary>
    public ValueTask SendAudioAsync(RdpAudioInputReady request, ReadOnlyMemory<byte> pcm, CancellationToken token = default) =>
        SendChannelMessagesAsync("drdynvc", () => inputAudio?.Send(request, pcm) ?? throw new RdpException(RdpError.Unsupported), token);
}

// MS-RDPEA. Use the reliable static channel only. No UDP, volume control or pitch changes.
internal sealed class AudioOutput
{
    private RdpPcmFormat[]? formats;
    private sealed record Wave(int Timestamp, int Index, int Number, int Length, ReadOnlyMemory<byte> First);
    private Wave? continuation;
    private readonly Queue<(RdpAudioBlock Block, int Time, int Id, long Start)> pending = new();

    internal byte[][] Process(byte[] message, Queue<RdpEvent> events)
    {
        if (continuation is { } wave)
        {
            continuation = null;
            if (message.Length != wave.Length) throw new InvalidDataException("Invalid Wave data length.");
            wave.First.Span.CopyTo(message);
            Emit(wave, message, events);
            return [];
        }

        var p = new PacketReader(message);
        int type = p.Byte(); p.Byte();
        int size = p.U16();
        if (type != 2 && p.Remaining != size) throw new InvalidDataException("Invalid audio PDU length.");
        if (type == 7)
        {
            p.Take(14);
            uint count = (uint)p.U16();
            p.Byte();
            int version = Math.Min(8, p.U16()); p.Byte();
            if (version < 2) throw new RdpUnsupportedException("Unsupported audio protocol.");
            formats = RdpPcmFormat.Select(p, count);
            p.End();
            pending.Clear();
            events.Enqueue(new RdpAudioOutputReady(Array.AsReadOnly(formats)));
            var reply = Pdu(7, w =>
            {
                w.Write(1u); w.Write(uint.MaxValue); w.Write(0u); w.U16(0);
                w.U16(formats.Length); w.Write((byte)0); w.U16(version); w.Write((byte)0);
                foreach (var format in formats) format.Write(w);
            });
            return version < 6 ? [reply] : [reply, Pdu(12, w => { w.U16(2); w.U16(0); })];
        }
        if (formats is null) throw new InvalidDataException("Missing audio negotiation.");
        switch (type)
        {
            case 6:
                int timestamp = p.U16(), bytes = p.U16();
                return [Pdu(6, w => { w.U16(timestamp); w.U16(bytes); })];
            case 2 or 13:
                int time = p.U16(), index = p.U16(), number = p.Byte();
                p.Take(3);
                if (index >= formats.Length) throw new InvalidDataException("Invalid audio format index.");
                if (type == 2)
                {
                    if (size < 12 || p.Remaining != 4) throw new InvalidDataException("Invalid Wave Info.");
                    continuation = new(time, index, number, size - 8, p.Take(4));
                }
                else
                {
                    p.U32();
                    Emit(new(time, index, number, p.Remaining, default), p.Take(p.Remaining), events);
                }
                return [];
            case 1 when size == 0:
                pending.Clear();
                events.Enqueue(new RdpAudioOutputClosed());
                return [];
            case 3 or 4 when size == 4: return []; // never change local volume or pitch
            default: throw new RdpUnsupportedException("Unsupported audio output PDU.");
        }
    }

    private void Emit(Wave wave, ReadOnlyMemory<byte> pcm, Queue<RdpEvent> events)
    {
        var format = formats![wave.Index];
        if (pcm.IsEmpty || pcm.Length % format.BytesPerFrame != 0 || pending.Count >= 64)
            throw new InvalidDataException("Invalid or unacknowledged audio block.");
        var block = new RdpAudioBlock(format, pcm);
        pending.Enqueue((block, wave.Timestamp, wave.Number, Stopwatch.GetTimestamp()));
        events.Enqueue(block);
    }

    internal void Clear()
    {
        pending.Clear();
        continuation = null;
    }

    internal byte[] Confirm(RdpAudioBlock block)
    {
        if (!pending.TryPeek(out var next) || !ReferenceEquals(block, next.Block))
            throw new InvalidOperationException("Confirm the next received audio block.");
        pending.Dequeue();
        int timestamp = (next.Time + (int)Stopwatch.GetElapsedTime(next.Start).TotalMilliseconds) & 65535;
        return Pdu(5, w => { w.U16(timestamp); w.Write((byte)next.Id); w.Write((byte)0); });
    }

    private static byte[] Pdu(int type, Action<BinaryWriter> encode)
    {
        var data = RdpWire.Build(encode);
        return RdpWire.Build(w => { w.Write((byte)type); w.Write((byte)0); w.U16(data.Length); w.Write(data); });
    }
}
