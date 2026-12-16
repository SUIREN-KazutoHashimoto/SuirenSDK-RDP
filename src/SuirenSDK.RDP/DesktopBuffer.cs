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

    private static byte[] Allocate(RdpSessionInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.Width is < 200 or > 4096 || info.Height is < 200 or > 2160)
            throw new ArgumentOutOfRangeException(nameof(info));
        return new byte[info.Width * info.Height * 4];
    }

    public void Dispose()
    {
        if (disposed) return;
        Array.Clear(pixels);
        HasImage = false;
        disposed = true;
    }
}
