using System.Buffers;
using System.Security.Cryptography;

namespace SuirenSDK.RDP;

public sealed record RdpClipboardUpload(string Name, ReadOnlyMemory<byte> Content)
{
    public override string ToString() => nameof(RdpClipboardUpload);
}

public sealed partial class RdpSession
{
    public ValueTask OfferClipboardFilesAsync(IReadOnlyList<RdpClipboardUpload> files,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(files);
        int count = files.Count;
        if (count is < 1 or > RdpClipboardPolicy.MaxEntries) throw new ArgumentOutOfRangeException(nameof(files));
        var batch = new RdpClipboardUpload[count];
        for (int i = 0; i < count; i++) batch[i] = files[i];
        return SendPreparedClipboardAsync(() => clipboard.PrepareFiles(batch, token), token, deferPreparation: true);
    }
}

/// <summary>One receive-loop-owned transfer. The destination is borrowed; discard incomplete
/// output on failure. Dispose this operation and cancel any pending range on abandonment.</summary>
public sealed class RdpClipboardDownload : IDisposable
{
    private readonly Stream destination;
    private readonly RdpClipboardFile file;
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly byte[]? expected;
    private bool stopped;
    public long BytesWritten { get; private set; }
    public long Size => file.Size;
    public string? Sha256 { get; private set; }
    public bool Complete => Sha256 != null;
    public double Progress => Complete ? 1 : Size == 0 ? 0 : (double)BytesWritten / Size;
    public RdpClipboardDownload(RdpClipboardFile file, Stream destination, string? expectedSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        this.file = file ?? throw new ArgumentNullException(nameof(file));
        if (!destination.CanWrite) throw new ArgumentException("Writable destination required.");
        this.destination = destination;
        if (expectedSha256 != null)
        {
            if (expectedSha256.Length != 64) throw new ArgumentException("Expected SHA-256.");
            expected = Convert.FromHexString(expectedSha256);
        }
        if (Size == 0) Finish();
    }

    /// <summary>Resume an explicitly selected partial file. Reads and hashes its entire prefix.
    /// The expected hash must come from a trusted source. Discard incomplete or mismatched output.</summary>
    public static async Task<RdpClipboardDownload> ResumeAsync(RdpClipboardFile file, Stream partial,
        string expectedSha256, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(partial);
        ArgumentNullException.ThrowIfNull(expectedSha256);
        if (!partial.CanSeek || !partial.CanRead || !partial.CanWrite || partial.Length > file.Size)
            throw new ArgumentException("Expected a readable, writable, seekable partial file.",nameof(partial));
        token.ThrowIfCancellationRequested();
        var result = new RdpClipboardDownload(file,partial,expectedSha256);
        if (result.Complete) return result;
        long position = partial.Position, length = partial.Length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            partial.Position = 0;
            while (result.BytesWritten < length)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length,length-result.BytesWritten);
                int read = await partial.ReadAsync(buffer.AsMemory(0,count),token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                result.hash.AppendData(buffer,0,read);
                result.BytesWritten += read;
            }
            if (partial.Position != length || partial.Length != length)
                throw new IOException("Partial file changed.");
            if (length == file.Size) result.Finish();
            return result;
        }
        catch
        {
            result.Dispose();
            partial.Position = position;
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer,clearArray:true); }
    }

    public ValueTask RequestNextAsync(RdpSession session,int chunkBytes=65536,CancellationToken token=default)
    {
        if (Complete || stopped) throw new InvalidOperationException("Transfer stopped.");
        return session.RequestClipboardFileChunkAsync(file,BytesWritten,chunkBytes,token);
    }

    public async ValueTask AppendAsync(RdpClipboardFileChunk chunk,CancellationToken token=default)
    {
        if (Complete || stopped) throw new InvalidOperationException("Transfer stopped.");
        if (!ReferenceEquals(chunk.File,file) || chunk.Offset!=BytesWritten)
            throw new ArgumentException("Unexpected file or offset.");
        try
        {
            if (!chunk.Success || chunk.Data.IsEmpty || chunk.Data.Length>Size-BytesWritten || chunk.Data.Length > RdpClipboardPolicy.MaxChunkBytes)
                throw new InvalidDataException("Invalid range response.");
            token.ThrowIfCancellationRequested();
            await destination.WriteAsync(chunk.Data,token).ConfigureAwait(false);
            hash.AppendData(chunk.Data.Span);
            BytesWritten += chunk.Data.Length;
            if (BytesWritten==Size) Finish();
        }
        catch { Dispose(); throw; }
    }
    private void Finish()
    {
        var digest=hash.GetHashAndReset();
        Dispose();
        if (expected!=null && !CryptographicOperations.FixedTimeEquals(digest,expected))
            throw new InvalidDataException("File integrity check failed.");
        Sha256=Convert.ToHexString(digest);
    }
    public void Dispose() { stopped=true; hash.Dispose(); }
}
