using System.Text;

namespace SuirenSDK.RDP;

/// <summary>Names are case-sensitive. The registry copies the supplied names.</summary>
public sealed class RdpApplicationChannels
{
    public IReadOnlyList<string> Names { get; }
    public RdpApplicationChannels(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Length is < 1 or > 8) throw new ArgumentException("Specify one to eight application channels.");
        var copy = names.ToArray();
        if (copy.Any(n => n is null || n.Length is < 5 or > 63 || !n.StartsWith("APP.",StringComparison.Ordinal) ||
            n.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))) ||
            copy.Distinct(StringComparer.OrdinalIgnoreCase).Count() != copy.Length)
            throw new ArgumentException("Expected unique APP. channel names.");
        Names = Array.AsReadOnly(copy);
    }
}

public sealed record RdpApplicationChannelOpened(string Name) : RdpEvent;
public sealed record RdpApplicationChannelClosed(RdpApplicationChannelOpened Channel) : RdpEvent;
public sealed record RdpApplicationData(RdpApplicationChannelOpened Channel, ReadOnlyMemory<byte> Data) : RdpEvent
{
    public override string ToString() => nameof(RdpApplicationData);
}

public sealed partial class RdpSession
{
    private readonly ApplicationChannels? applications;

    /// <summary>Reply to the exact open instance. A reopen invalidates the previous handle.</summary>
    public ValueTask SendApplicationDataAsync(RdpApplicationChannelOpened channel, ReadOnlyMemory<byte> data,
        CancellationToken token = default) =>
        SendChannelMessagesAsync("drdynvc", () =>
            (applications ?? throw new RdpException(RdpError.Unsupported)).Send(channel,data), token);
}

// All methods run under the session write gate. No callbacks while routing messages.
internal sealed class ApplicationChannels(RdpApplicationChannels allowed)
{
    private sealed class State(string name)
    {
        internal readonly RdpApplicationChannelOpened Handle = new(name);
        internal byte[]? Buffer;
        internal int Offset;
    }
    private readonly Dictionary<uint,State> open = [];
    private static InvalidDataException Bad() => new("Invalid application channel frame.");
    private static uint Number(PacketReader p,int width) => width switch
    {
        0 => (uint)p.Byte(), 1 => (uint)p.U16(), 2 => p.U32(), _ => throw Bad()
    };

    internal byte[][] Send(RdpApplicationChannelOpened handle, ReadOnlyMemory<byte> data)
    {
        if (data.Length is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(data));
        foreach (var pair in open)
            if (ReferenceEquals(pair.Value.Handle,handle)) return DeviceDynamic.Packetize(pair.Key,data.ToArray());
        throw new InvalidOperationException("Application channel is not open.");
    }

    internal byte[][]? Route(byte[] data, Queue<RdpEvent> events, uint? display = null,
        uint? touch = null, uint? audio = null, uint? graphics = null)
    {
        var p = new PacketReader(data);
        int header = p.Byte(), command = header >> 4;
        uint id = Number(p,header & 3);
        if (command == 1)
        {
            if (open.ContainsKey(id) || id == display || id == touch || id == audio || id == graphics) throw Bad();
            var bytes = p.Take(p.Remaining).Span;
            if (!bytes.StartsWith("APP."u8)) return null;
            string? name = null;
            foreach (var candidate in allowed.Names)
                if (bytes.SequenceEqual(Encoding.ASCII.GetBytes(candidate + "\0"))) { name = candidate; break; }
            bool accept = name != null && !open.Values.Any(v => v.Handle.Name == name);
            if (accept)
            {
                var created = new State(name!);
                open.Add(id,created);
                events.Enqueue(created.Handle);
            }
            return [RdpWire.Build(w => { DisplayControl.Prefix(w,1,id); w.Write(accept ? 0u : 0xc0000001u); })];
        }
        if (!open.TryGetValue(id,out var state)) return null;
        if (command == 4)
        {
            p.End();
            open.Remove(id);
            if (state.Buffer != null) Array.Clear(state.Buffer);
            events.Enqueue(new RdpApplicationChannelClosed(state.Handle));
            return [RdpWire.Build(w => DisplayControl.Prefix(w,4,id))];
        }
        if (command == 2)
        {
            uint total = Number(p,(header >> 2) & 3);
            if (state.Buffer != null || total > 65536 || total <= p.Remaining) throw Bad();
            state.Buffer = new byte[total];
            state.Offset = 0;
        }
        else if (command != 3) throw Bad();
        if (p.Remaining is < 1 or > 65536) throw Bad();
        var payload = p.Take(p.Remaining);
        if (state.Buffer != null)
        {
            if (payload.Length > state.Buffer.Length - state.Offset) throw Bad();
            payload.CopyTo(state.Buffer.AsMemory(state.Offset));
            state.Offset += payload.Length;
            if (state.Offset != state.Buffer.Length) return [];
            payload = state.Buffer;
            state.Buffer = null;
        }
        events.Enqueue(new RdpApplicationData(state.Handle,payload));
        return [];
    }
}
