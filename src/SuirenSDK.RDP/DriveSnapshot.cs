namespace SuirenSDK.RDP;

public sealed record RdpDriveEdit(string Name,ReadOnlyMemory<byte> Content) : RdpEvent
{
    public override string ToString() => nameof(RdpDriveEdit);
}

public sealed partial class RdpReadOnlyDrive
{
    /// <summary>Copy from each selected stream's current position. Streams belong to the caller.
    /// Keys are single file names. No local paths are accepted by the remote peer.</summary>
    public static async Task<RdpReadOnlyDrive> FromStreamsAsync(IReadOnlyDictionary<string,Stream> selected,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(selected);
        if (selected.Count>128) throw new ArgumentException("Too many files.");
        var files=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
        int remaining=16*1024*1024;
        var buffer=new byte[65536];
        try
        {
            token.ThrowIfCancellationRequested();
            foreach (var (name,stream) in selected)
            {
                if (!stream.CanRead || files.Count==128) throw new ArgumentException("Invalid drive source.");
                using var copy=new MemoryStream();
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int read=await stream.ReadAsync(buffer.AsMemory(0,Math.Min(remaining+1,buffer.Length)),token).ConfigureAwait(false);
                    if (read==0) break;
                    if (read>remaining) throw new ArgumentException("Snapshot byte limit exceeded.");
                    copy.Write(buffer,0,read);
                    remaining-=read;
                }
                files.Add(name,copy.ToArray());
            }
            return new(files);
        }
        finally
        {
            Array.Clear(buffer);
            foreach (var file in files.Values) Array.Clear(file);
        }
    }
}
