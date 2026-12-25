namespace SuirenSDK.RDP;

// MS-RDPBCGR 2.2.6.1. One bounded assembly per negotiated channel.
internal sealed class ChannelAssembly(int maxBytes = 65536, TextClipboard? clipboard = null)
{
    private byte[]? buffer;
    private int offset, expected;
    private TextClipboard.ResponseBounds? response;

    internal const int DefaultChunk = 1600, MaxChunk = 16256;
    private static readonly object detailKey = new();
    internal static string? Diagnostic(Exception error) => error.Data[detailKey] as string;

    internal byte[]? Append(ReadOnlyMemory<byte> fragment, int chunkLimit = DefaultChunk)
    {
        var p = new PacketReader(fragment);
        uint length = p.U32(), flags = p.U32();
        InvalidDataException Invalid(string check)
        {
            var error = new InvalidDataException("Invalid virtual channel fragment.");
            error.Data[detailKey] = $"Receive=VirtualChannel Check={check} Size={fragment.Length - 8} " +
                $"Limit={chunkLimit} Total={length} Flags=0x{flags:X8}.";
            return error;
        }
        bool first = (flags & 1) != 0;
        if (first) response = clipboard?.PendingResponse;
        if (length == 0 || (length > maxBytes &&
            (response is null || length > Math.Min(response.Maximum, RdpClipboardPolicy.MaxPayloadBytes) + 12)))
            throw Invalid("MessageSize");
        if (p.Remaining < 1 || p.Remaining > chunkLimit || chunkLimit is < DefaultChunk or > MaxChunk)
            throw Invalid("ChunkSize");
        // MS-RDPBCGR 2.2.6.1.1: ignore CHANNEL_FLAG_SHADOW_PERSISTENT.
        if ((flags & ~0x93u) != 0) throw Invalid("Flags");
        if (first)
        {
            if (buffer is not null) throw Invalid("Overlap");
            expected = (int)length;
            offset = 0;
        }
        if ((!first && buffer is null) || expected != length || p.Remaining > expected - offset)
            throw Invalid("Length");
        int end = offset + p.Remaining;
        if ((end == expected) != ((flags & 2) != 0)) throw Invalid("Boundary");

        // A peer's length declaration must not reserve an entire large payload. Keep a
        // small first window and grow only with actual bytes. Include header/trailer
        // space in each window to avoid an extra copy at power-of-two payload sizes.
        buffer ??= new byte[clipboard is null ? expected : Math.Min(expected, 16384 + 12)];
        if (end > buffer.Length)
            Array.Resize(ref buffer, Math.Min(expected, checked((buffer.Length - 12) * 2 + 12)));
        p.Take(p.Remaining).Span.CopyTo(buffer.AsSpan(offset));
        if (clipboard is not null && offset < 8 && end >= 8)
            TextClipboard.ValidateHeader(buffer, expected, response, maxBytes);
        offset = end;
        if (offset < expected) return null;
        var message = buffer;
        buffer = null;
        response = null;
        return message;
    }
}

public sealed partial class RdpSession
{
    private readonly Dictionary<int, ChannelAssembly> assemblies = new();
    private readonly NetworkMeasurement measurement = new();
    private readonly DisplayControl display;
    private readonly RemoteProgram? remoteProgram;
    private readonly GraphicsChannel? graphicsChannel;

    private async ValueTask HandleChannelAsync(int id, ReadOnlyMemory<byte> fragment, CancellationToken token)
    {
        bool side = id == -1;
        byte[] data;
        if (side)
        {
            if (share.Mcs.Tunnel is not { Ready: true } || !share.Mcs.Channels.TryGetValue("drdynvc", out id))
                throw new InvalidDataException("Unexpected side channel data.");
            data = fragment.ToArray();
        }
        else if (id == share.Mcs.MessageChannel)
        {
            // Route by the Basic Security Header before attempting to parse
            // an Initiate Multitransport Request. Never reopen a failed tunnel.
            uint flags = new PacketReader(fragment).U32();
            byte[]? reply;
            if (flags is 0x1000 or 0x4000)
                reply = measurement.Process(fragment);
            else
            {
                if (flags != 2 || share.Mcs.Tunnel is not { } tunnel)
                    throw new InvalidDataException("Unexpected transport request.");
                reply = await tunnel.InitiateAsync(fragment, false, false, token).ConfigureAwait(false);
            }
            if (reply == null) return;
            await writeGate.WaitAsync(token).ConfigureAwait(false);
            try { ThrowIfClosed(); await share.Mcs.SendChannelAsync(id, reply, token).ConfigureAwait(false); }
            finally { ReleaseWriter(); }
            return;
        }
        else
        {
            if (!assemblies.TryGetValue(id, out var assembly))
            {
                bool isClipboard = share.Mcs.Channels.TryGetValue("cliprdr", out int channel) && channel == id;
                bool device = devices is not null && share.Mcs.Channels.TryGetValue("rdpdr", out int deviceId) && deviceId == id;
                assemblies[id] = assembly = isClipboard ? new(clipboard.NormalMessageLimit, clipboard)
                                                        : new(device ? 65536 + 56 : 65536);
            }
            if (assembly.Append(fragment,share.ChannelChunkSize) is not { } complete) return;
            data = complete;
            if (share.Mcs.Channels.TryGetValue("cliprdr", out int clip) && id == clip)
            {
                await HandleClipboardAsync(id, data, token).ConfigureAwait(false);
                return;
            }
        }
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            if (share.Mcs.Channels.TryGetValue("drdynvc", out int dvc) && id == dvc)
            {
                if (share.Mcs.Tunnel is { Ready: true } tunnel) tunnel.Arrived(data, side);
                if (display.Negotiated && share.Mcs.Guard is { } guard &&
                    await guard.RouteAsync(data,display.Channel,token).ConfigureAwait(false) is { } guarded)
                {
                    foreach (var reply in guarded) await WriteChannelAsync(id,reply,token).ConfigureAwait(false);
                    return;
                }
                if (display.Negotiated) deviceDynamic?.CheckCreate(data);
                if (display.Negotiated && applications?.Route(data,pending,display.Channel,touch?.Channel,
                    inputAudio?.Channel,graphicsChannel?.Channel) is { } appReplies)
                {
                    foreach (var reply in appReplies) await WriteChannelAsync(id,reply,token).ConfigureAwait(false);
                    return;
                }
                if (display.Negotiated && touch?.Route(data,pending,display.Channel,inputAudio?.Channel,graphicsChannel?.Channel) is { } touchReplies)
                {
                    foreach (var reply in touchReplies) await WriteChannelAsync(id,reply,token).ConfigureAwait(false);
                    return;
                }
                if (graphicsChannel is not null && display.Negotiated &&
                    graphicsChannel.Route(data, display.Channel, inputAudio?.Channel, Info, pending, EmitRectangles) is { } graphicsReplies)
                {
                    foreach (var reply in graphicsReplies) await WriteChannelAsync(id, reply, token).ConfigureAwait(false);
                    return;
                }
                if (inputAudio is not null && display.Negotiated && inputAudio.Route(data, display.Channel, pending) is { } messages)
                {
                    foreach (var message in messages) await WriteChannelAsync(id, message, token).ConfigureAwait(false);
                    return;
                }
                if (display.Negotiated && deviceDynamic?.Route(data, pending, display.Channel) is { } deviceReplies)
                {
                    foreach (var reply in deviceReplies) await WriteChannelAsync(id, reply, token).ConfigureAwait(false);
                    return;
                }
                if (display.Process(data, pending) is { } response)
                    await WriteChannelAsync(id, response, token).ConfigureAwait(false);
                return;
            }
            if (devices is not null && share.Mcs.Channels.TryGetValue("rdpdr", out int deviceId) && id == deviceId)
            {
                foreach (var reply in devices.Process(data, pending))
                    await WriteChannelAsync(id, reply, token).ConfigureAwait(false);
                return;
            }
            if (remoteProgram is not null && share.Mcs.Channels.TryGetValue("rail", out int rail) && id == rail)
            {
                foreach (var reply in remoteProgram.Process(data, Info, pending))
                    await WriteChannelAsync(id, reply, token).ConfigureAwait(false);
                return;
            }
            if (outputAudio is not null && share.Mcs.Channels.TryGetValue("rdpsnd", out int sound) && id == sound)
            {
                foreach (var reply in outputAudio.Process(data, pending))
                    await WriteChannelAsync(id, reply, token).ConfigureAwait(false);
                return;
            }
            throw new InvalidDataException("Unknown virtual channel.");
        }
        finally { ReleaseWriter(); }
    }

    // Called only under writeGate. Fragment writes cannot interleave with disconnect or input.
    private async ValueTask WriteChannelAsync(int id, byte[] message, CancellationToken token)
    {
        if (share.Mcs.Tunnel is { Ready: true } tunnel && share.Mcs.Channels.TryGetValue("drdynvc", out int dvc) &&
            dvc == id && await tunnel.TrySendAsync(message, token).ConfigureAwait(false))
        {
            share.Mcs.Traffic.Send(message.Length);
            return;
        }
        for (int i = 0; i < message.Length; i += 1600)
        {
            int count = Math.Min(1600, message.Length - i);
            uint flags = (i == 0 ? 1u : 0) | (i + count == message.Length ? 2u : 0);
            if (share.Mcs.Channels.TryGetValue("cliprdr", out int clip) && id == clip)
                flags |= 0x10; // CHANNEL_FLAG_SHOW_PROTOCOL
            var data = RdpWire.Build(w =>
            {
                w.Write((uint)message.Length); w.Write(flags); w.Write(message, i, count);
            });
            await share.Mcs.SendChannelAsync(id, data, token).ConfigureAwait(false);
        }
    }

    private ValueTask SendChannelMessageAsync(string name, Func<byte[]> encode, CancellationToken token) =>
        name == "cliprdr" ? SendPreparedClipboardAsync(() => encode, token) :
        SendChannelMessagesAsync(name, () => [encode()], token);

    private async ValueTask SendChannelMessagesAsync(string name, Func<byte[][]> encode, CancellationToken token)
    {
        var expected = share;
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            if (deactivated || !ReferenceEquals(expected, share)) throw new InactiveSessionException();
            if (!share.Mcs.Channels.TryGetValue(name, out int id)) throw new RdpException(RdpError.Unsupported);
            token.ThrowIfCancellationRequested();
            var messages = encode(); // Local validation must not close the session.
            try
            {
                foreach (var message in messages) await WriteChannelAsync(id, message, token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Abort(error);
                if (RdpClient.Classify(error) is RdpError category) throw WithReport(new RdpException(category));
                throw;
            }
        }
        finally
        {
            if (IsClosed) clipboard.Clear();
            ReleaseWriter();
        }
    }
}
