using System.Runtime.CompilerServices;

namespace SuirenSDK.RDP;

public sealed partial class RdpSession
{
    /// <summary>
    /// Reads events in order without a background queue. Use a single reader per session.
    /// A break leaves the session open. Cancelling a pending read closes the connection.
    /// </summary>
    public async IAsyncEnumerable<RdpEvent> ReadEventsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!IsClosed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return await ReadEventAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// A single-reader, top-down BGRA32 desktop. Apply on one thread and copy pixels
/// before dispatching to a different thread. Existing views change on the next Apply.
/// </summary>
public sealed class RdpDesktopBuffer : IDisposable
{
    private byte[] pixels;
    private bool active = true, disposed;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Stride => Width * 4;
    public bool HasImage { get; private set; }
    public ReadOnlyMemory<byte> Bgra32
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return pixels;
        }
    }

    public RdpDesktopBuffer(RdpSessionInfo info)
    {
        pixels = Allocate(info);
        Width = info.Width;
        Height = info.Height;
    }

    /// <summary>Returns true if the view changed, including a clear or resize. Never treats pixels as a logon.</summary>
    public bool Apply(RdpEvent update)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(update);
        switch (update)
        {
            case RdpSessionDeactivated:
                Array.Clear(pixels);
                HasImage = active = false;
                return true;
            case RdpSessionReactivated resumed:
                var next = Allocate(resumed.Info);
                Array.Clear(pixels);
                pixels = next;
                Width = resumed.Info.Width;
                Height = resumed.Info.Height;
                HasImage = false;
                active = true;
                return true;
            case RdpBitmap bitmap:
                if (!active) throw new InvalidOperationException("The desktop is inactive.");
                if (bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.X < 0 || bitmap.Y < 0 ||
                    bitmap.Width > Width - bitmap.X || bitmap.Height > Height - bitmap.Y ||
                    bitmap.Bgra32.Length != bitmap.Width * bitmap.Height * 4)
                    throw new ArgumentException("Invalid bitmap bounds or length.", nameof(update));
                int rowSize = bitmap.Width * 4;
                for (int y = 0; y < bitmap.Height; y++)
                    bitmap.Bgra32.Span.Slice(y * rowSize, rowSize)
                        .CopyTo(pixels.AsSpan((bitmap.Y + y) * Stride + bitmap.X * 4, rowSize));
                HasImage = true;
                return true;
            default: return false;
        }
    }

    /// <summary>Copy a top-down region into caller-owned storage. Leave destination row padding untouched.</summary>
    public void CopyRegionTo(RdpRegion region, Span<byte> destination, int stride)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0 ||
            region.Width > Width - region.X || region.Height > Height - region.Y)
            throw new ArgumentOutOfRangeException(nameof(region));
        int bytes = region.Width * 4;
        if (stride < bytes || (long)(region.Height - 1) * stride + bytes > destination.Length)
            throw new ArgumentException("Destination does not contain the requested rows.", nameof(destination));
        if (pixels.AsSpan().Overlaps(destination)) throw new ArgumentException("Overlapping desktop memory.", nameof(destination));
        for (int y = 0; y < region.Height; y++)
            pixels.AsSpan((region.Y + y) * Stride + region.X * 4, bytes).CopyTo(destination[(stride * y)..]);
    }

    private static byte[] Allocate(RdpSessionInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!MonitorLayout.Fits(info.Width, info.Height))
            throw new ArgumentOutOfRangeException(nameof(info));
        return new byte[info.Width * info.Height * 4];
    }

    public void Dispose()
    {
        if (disposed) return;
        Array.Clear(pixels);
        pixels = [];
        HasImage = false;
        disposed = true;
    }
}
