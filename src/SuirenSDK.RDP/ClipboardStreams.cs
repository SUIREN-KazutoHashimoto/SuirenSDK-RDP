using System.Buffers.Binary;

namespace SuirenSDK.RDP;

/// <summary>An explicitly selected, virtual clipboard entry. No filesystem path is opened.</summary>
public sealed class RdpClipboardStreamUpload
{
    public string RelativePath { get; }
    public bool IsDirectory => Content is null;
    internal Stream? Content { get; }

    private RdpClipboardStreamUpload(string relativePath, Stream? content)
    {
        RelativePath = relativePath ?? throw new ArgumentNullException(nameof(relativePath));
        Content = content;
    }

    public static RdpClipboardStreamUpload Directory(string relativePath) => new(relativePath, null);

    /// <summary>Borrow a readable, seekable, stable stream positioned at zero. The entire stream
    /// is offered, not a suffix. Never pass a live file that others may modify.</summary>
    public static RdpClipboardStreamUpload File(string relativePath, Stream content) =>
        new(relativePath, content ?? throw new ArgumentNullException(nameof(content)));
}

/// <summary>Exclusive loan of application-owned streams. DisposeAsync revokes new reads, requests
/// cooperative cancellation and waits for active stream access to finish. Bytes already committed
/// to a response may still be sent. Separately clear the offer to withdraw the format advertisement.</summary>
public sealed class RdpClipboardStreamOffer : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Stream?[]? sources;
    private bool reading;
    private Task? stopping;

    internal RdpClipboardStreamOffer(Stream?[] sources) => this.sources = sources;
    internal bool Revoked { get { lock (gate) return sources is null; } }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (stopping is not null) return new(stopping);
            sources = null;
            if (!reading) drained.TrySetResult();
            return new(stopping = StopAsync());
        }
    }

    private async Task StopAsync()
    {
        // A Stream may have registered arbitrary callbacks; never invoke them under the gate.
        try { await cancellation.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { /* Revocation must still drain the borrowed source. */ }
        await drained.Task.ConfigureAwait(false);
        cancellation.Dispose();
    }

    internal async ValueTask<bool> ReadAsync(int index, long length, long offset, Memory<byte> output)
    {
        Stream stream;
        lock (gate)
        {
            if (sources is null || reading || sources[index] is not { } item) return false;
            reading = true;
            stream = item;
        }
        try
        {
            var token = cancellation.Token;
            token.ThrowIfCancellationRequested();
            if (stream.Position != 0 || stream.Length != length) throw new IOException();
            if (!output.IsEmpty)
            {
                try
                {
                    stream.Position = offset;
                    if (stream.Position != offset) throw new IOException();
                    int filled = 0;
                    while (filled < output.Length)
                    {
                        token.ThrowIfCancellationRequested();
                        int read = await stream.ReadAsync(output[filled..], token).ConfigureAwait(false);
                        if (read <= 0 || read > output.Length - filled) throw new IOException();
                        filled += read;
                    }
                    if (stream.Position != offset + output.Length || stream.Length != length)
                        throw new IOException();
                }
                finally { stream.Position = 0; }
            }
            if (stream.Position != 0 || stream.Length != length) throw new IOException();
            return !Revoked;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never include a source exception (which may contain a real path) in a reply.
            // Invalidate the entire snapshot on I/O failure, changed length or early EOF.
            _ = DisposeAsync();
            return false;
        }
        finally
        {
            lock (gate)
            {
                reading = false;
                if (sources is null) drained.TrySetResult();
            }
        }
    }
}

public sealed partial class RdpSession
{
    /// <summary>Offer approved files and optional parent directories in descriptor order.
    /// Use a separate stable stream per file. Do not touch or dispose a stream until the
    /// returned lease has been disposed asynchronously. The token covers advertising only.
    /// No data is read until a peer requests a valid range after accepting the offer.</summary>
    public async ValueTask<RdpClipboardStreamOffer> OfferClipboardStreamsAsync(
        IReadOnlyList<RdpClipboardStreamUpload> entries, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        token.ThrowIfCancellationRequested();
        int count = entries.Count;
        if (count is < 1 or > RdpClipboardPolicy.MaxEntries) throw new ArgumentOutOfRangeException(nameof(entries));
        var batch = new RdpClipboardStreamUpload[count];
        var sources = new Stream?[count];
        for (int i = 0; i < count; i++)
        {
            batch[i] = entries[i] ?? throw new ArgumentException("Missing entry.", nameof(entries));
            sources[i] = batch[i].Content;
        }
        var lease = new RdpClipboardStreamOffer(sources);
        try
        {
            await SendPreparedClipboardAsync(() => clipboard.PrepareStreams(batch, lease, token), token, deferPreparation: true)
                .ConfigureAwait(false);
            return lease;
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

internal sealed partial class TextClipboard
{
    internal void RevokeStreams()
    {
        if (files?.Lease is { } lease) _ = lease.DisposeAsync();
    }

    internal Func<byte[]> PrepareStreams(RdpClipboardStreamUpload[] batch, RdpClipboardStreamOffer lease,
        CancellationToken token)
    {
        EnsureOffer();
        if (!streamFiles || !CanSend(RdpClipboardKinds.Files)) throw new RdpException(RdpError.Unsupported);
        var tree = new TreeValidation(new(options.ClipboardPolicy, sending: true, tree: true));
        var seen = new HashSet<Stream>(ReferenceEqualityComparer.Instance);
        var entries = new FileEntry[batch.Length];
        for (int i = 0; i < batch.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = batch[i];
            long size = 0;
            if (item.Content is { } stream)
            {
                if (!seen.Add(stream) || !stream.CanSeek || !stream.CanRead || stream.Position != 0)
                    throw new ArgumentException("Expected a distinct readable, seekable stream at zero.", nameof(batch));
                size = stream.Length;
            }
            var failure = tree.Add(item.RelativePath, item.IsDirectory, size, out _);
            if (failure == "FilePolicy") throw new ArgumentOutOfRangeException(nameof(batch), "Disallowed file or size.");
            if (failure != null) throw new ArgumentException("Invalid tree entry.", nameof(batch));
            entries[i] = new(item.RelativePath, item.IsDirectory, size);
        }
        return () => PublishFiles(entries, new(null, true, lease, entries));
    }

    private static byte[] FileReply(uint id, bool ok, int bytes)
    {
        var reply = new byte[checked(12 + bytes)];
        BinaryPrimitives.WriteUInt16LittleEndian(reply, 9);
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(2), (ushort)(ok ? 1 : 2));
        BinaryPrimitives.WriteInt32LittleEndian(reply.AsSpan(4), 4 + bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8), id);
        return reply;
    }

    private static async ValueTask<byte[]> StreamReplyAsync(RdpClipboardStreamOffer lease,
        int index, long length, uint id, uint offset, int count, bool querySize)
    {
        var reply = FileReply(id, true, querySize ? 8 : count);
        if (!await lease.ReadAsync(index, length, offset, reply.AsMemory(12, count)).ConfigureAwait(false))
            return FileReply(id, false, 0);
        if (querySize) BinaryPrimitives.WriteInt64LittleEndian(reply.AsSpan(12), length);
        return reply;
    }
}
