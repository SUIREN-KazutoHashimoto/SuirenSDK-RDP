using System.Buffers.Binary;

namespace SuirenSDK.RDP;

public sealed partial class RdpSession
{
    // Lazily allocated on first clipboard use. At most one outbound clipboard PDU may
    // be active. The next clipboard operation waits; neither input nor graphics uses
    // this semaphore. The only lock ordering is clipboard -> transport writer.
    private SemaphoreSlim? clipboardGate;
    // Only bounded, read-only FILECONTENTS_REQUEST packets can follow a deferred
    // reply. A single worker serves them in wire order against the very same offer.
    private Queue<byte[]>? clipboardRanges;
    private int admittedRanges;
    private SemaphoreSlim ClipboardGate =>
        LazyInitializer.EnsureInitialized(ref clipboardGate, static () => new SemaphoreSlim(1, 1));

    private async ValueTask SendPreparedClipboardAsync(Func<Func<byte[]>> prepare, CancellationToken token,
        bool deferPreparation = false)
    {
        var expected = share;
        var gate = ClipboardGate;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            if (!expected.Mcs.Channels.TryGetValue("cliprdr", out int id)) throw new RdpException(RdpError.Unsupported);
            if (deactivated || !ReferenceEquals(expected, share)) throw new InactiveSessionException();
            token.ThrowIfCancellationRequested();
            // Expensive copies, encoders and borrowed stream property getters must
            // also yield to a UI caller even if the clipboard was immediately available.
            if (deferPreparation)
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                ThrowIfClosed();
                token.ThrowIfCancellationRequested();
            }
            var commit = prepare();
            token.ThrowIfCancellationRequested();
            // Advertisements and requests fit a single short packet. Never publish
            // pending state (or abort) if cancellation wins while waiting for the writer.
            await writeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ThrowIfClosed();
                if (deactivated || !ReferenceEquals(expected, share)) throw new InactiveSessionException();
                token.ThrowIfCancellationRequested();
                var message = commit();
                try
                {
                    if (message.Length != 0)
                        await WriteChannelAsync(id, message, token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    Abort(error);
                    if (RdpClient.Classify(error) is RdpError category) throw WithReport(new RdpException(category));
                    throw;
                }
            }
            finally { ReleaseWriter(); }
        }
        finally
        {
            if (IsClosed) clipboard.Clear();
            gate.Release();
        }
    }

    private async ValueTask HandleClipboardAsync(int id, byte[] data, CancellationToken token)
    {
        var gate = ClipboardGate;
        if (data.Length >= 8)
        {
            int type = BinaryPrimitives.ReadUInt16LittleEndian(data);
            // Ownership change must interrupt a cooperative read before waiting on it.
            if (type == 2) clipboard.RevokeStreams();
            if (type == 8 && data.Length is 32 or 36 or 40)
            {
                lock (gate)
                {
                    if (clipboardRanges is not null && admittedRanges < 8)
                    {
                        clipboardRanges.Enqueue(data);
                        admittedRanges++;
                        return;
                    }
                }
            }
        }
        await gate.WaitAsync(token).ConfigureAwait(false);
        bool transferred = false;
        try
        {
            ThrowIfClosed();
            var replies = clipboard.Process(data, pending, out var read);
            // Do not stall the receive loop on application I/O or a large response.
            // Apply backpressure after one bounded burst or on any state change.
            if (read is not null || replies is [{ Length: > ChannelAssembly.DefaultChunk }])
            {
                if (read is not null)
                {
                    lock (gate)
                    {
                        clipboardRanges = new();
                        admittedRanges = 0;
                    }
                }
                _ = CompleteClipboardReplyAsync(share, id, gate, replies, read);
                transferred = true;
                return;
            }
            foreach (var reply in replies)
                await WriteClipboardAsync(share, id, reply, token).ConfigureAwait(false);
        }
        finally
        {
            if (!transferred) gate.Release();
        }
    }

    private async Task CompleteClipboardReplyAsync(ActiveShare expected, int id, SemaphoreSlim gate,
        byte[][] replies, Func<ValueTask<byte[]>>? read)
    {
        try
        {
            // Even synchronous streams can stall. Do not run their callbacks on the reader.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            while (true)
            {
                ThrowIfClosed();
                byte[] message = read is null ? replies[0] : await read().ConfigureAwait(false);
                // A read-event token no longer belongs to us once that event has returned.
                // A response in flight must finish or close the connection, never truncate.
                await WriteClipboardAsync(expected, id, message, CancellationToken.None).ConfigureAwait(false);
                byte[]? next;
                lock (gate)
                {
                    if (clipboardRanges is null || !clipboardRanges.TryDequeue(out next))
                    {
                        clipboardRanges = null;
                        break;
                    }
                }
                // Only type 8 is queued. It does not access the session event queue.
                replies = clipboard.Process(next, new(), out read);
            }
        }
        catch (Exception error)
        {
            if (!IsClosed) Abort(error, channel: "Clipboard");
        }
        finally
        {
            lock (gate) clipboardRanges = null;
            gate.Release();
        }
    }

    private async ValueTask WriteClipboardAsync(ActiveShare expected, int id, byte[] message, CancellationToken token)
    {
        const int chunk = ChannelAssembly.DefaultChunk;
        for (int offset = 0; offset < message.Length; offset += chunk)
        {
            int count = Math.Min(chunk, message.Length - offset);
            var fragment = new byte[8 + count];
            BinaryPrimitives.WriteInt32LittleEndian(fragment, message.Length);
            fragment[4] = (byte)(0x10 | (offset == 0 ? 1 : 0) | (offset + count == message.Length ? 2 : 0));
            message.AsSpan(offset, count).CopyTo(fragment.AsSpan(8));
            // Never interleave CLIPRDR replies. Other channels and input can write
            // between complete MCS packets, not in the middle of a TPKT.
            await writeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ThrowIfClosed();
                // Static channels belong to the MCS connection. An in-flight reply
                // survives desktop reactivation but never crosses connections.
                if (!ReferenceEquals(share.Mcs, expected.Mcs)) throw new InactiveSessionException();
                await expected.Mcs.SendChannelAsync(id, fragment, token).ConfigureAwait(false);
            }
            finally { ReleaseWriter(); }
        }
    }
}
