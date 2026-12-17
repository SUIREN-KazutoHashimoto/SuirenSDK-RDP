using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace SuirenSDK.RDP;

public static class RdpScreenCapture
{
    /// <summary>Copy an independent top-down image. Downscale with nearest-neighbor sampling if requested.</summary>
    public static RdpBitmap Copy(RdpDesktopBuffer desktop, RdpRegion region, int? maximumWidth = null)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        var source = desktop.Bgra32.Span;
        if (!desktop.HasImage) throw new InvalidOperationException("No desktop image.");
        if (region.X < 0 || region.Y < 0 || region.Width < 1 || region.Height < 1 ||
            region.Width > desktop.Width - region.X || region.Height > desktop.Height - region.Y)
            throw new ArgumentOutOfRangeException(nameof(region));
        if (maximumWidth is < 1) throw new ArgumentOutOfRangeException(nameof(maximumWidth));
        int w = Math.Min(region.Width,maximumWidth ?? region.Width);
        int h = Math.Max(1,region.Height * w / region.Width);
        var result = new byte[w * h * 4];
        if (w == region.Width) desktop.CopyRegionTo(region,result,w * 4);
        else
            for (int y = 0; y < h; y++)
            {
                int row = (region.Y + y * region.Height / h) * desktop.Stride;
                for (int x = 0; x < w; x++)
                    source.Slice(row + (region.X + x * region.Width / w) * 4,4).CopyTo(result.AsSpan((y*w+x)*4));
            }
        return new(0,0,w,h,result);
    }
}

/// <summary>Single-writer raw images. No input events, no automatic capture, no encryption.
/// Only use protected storage with consent. The caller owns and flushes the stream.</summary>
public sealed class RdpFrameRecorder
{
    private readonly Stream output;
    private readonly long maximumBytes;
    private long written;
    private long last = -1;
    internal static ReadOnlySpan<byte> Magic => "SRDPFR01"u8;

    public RdpFrameRecorder(Stream destination, bool consentGranted, long maximumBytes = 512L * 1024 * 1024)
    {
        if (!consentGranted) throw new InvalidOperationException("Recording needs explicit consent.");
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanSeek || !destination.CanWrite || destination.Length != 0 || destination.Position != 0)
            throw new ArgumentException("Expected an empty seekable output stream.",nameof(destination));
        if (maximumBytes < 60) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        this.maximumBytes = maximumBytes;
        output = destination;
    }

    public void Write(TimeSpan elapsed, RdpBitmap image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (elapsed < TimeSpan.Zero || elapsed.Ticks < last || elapsed > TimeSpan.FromDays(30))
            throw new ArgumentOutOfRangeException(nameof(elapsed));
        if (!Valid(image.Width,image.Height) || image.X != 0 || image.Y != 0 ||
            image.Bgra32.Length != image.Width*image.Height*4) throw new ArgumentException("Expected one standalone image.");
        if (output.Length != written || output.Position != written || maximumBytes - written < 56 + image.Bgra32.Length)
            throw new InvalidOperationException("Recording storage limit reached or destination changed.");
        Span<byte> header = stackalloc byte[24];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header[8..],elapsed.Ticks);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..],image.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..],image.Height);
        byte[] digest = Digest(header,image.Bgra32.Span);
        output.Write(header);
        output.Write(image.Bgra32.Span);
        output.Write(digest);
        written += 56 + image.Bgra32.Length;
        last = elapsed.Ticks;
    }

    internal static bool Valid(int w,int h) => w is >=1 and <=8192 && h is >=1 and <=8192 && (long)w*h<=MonitorLayout.MaxPixels;
    internal static byte[] Digest(ReadOnlySpan<byte> header,ReadOnlySpan<byte> pixels)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(header); sha.AppendData(pixels);
        return sha.GetHashAndReset();
    }
}

public sealed record RdpRecordedFrame(TimeSpan Elapsed, RdpBitmap Image);

public static class RdpFramePlayback
{
    /// <summary>Reads sequentially from the current stream position. SHA-256 detects corruption, not origin.</summary>
    public static RdpRecordedFrame? Read(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Span<byte> header = stackalloc byte[24];
        int first = source.ReadByte();
        if (first == -1) return null;
        header[0] = (byte)first;
        source.ReadExactly(header[1..]);
        var time = TimeSpan.FromTicks(BinaryPrimitives.ReadInt64LittleEndian(header[8..]));
        int w = BinaryPrimitives.ReadInt32LittleEndian(header[16..]), h = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
        if (!header[..8].SequenceEqual(RdpFrameRecorder.Magic) || time < TimeSpan.Zero ||
            time > TimeSpan.FromDays(30) || !RdpFrameRecorder.Valid(w,h)) throw new InvalidDataException("Invalid frame.");
        if (source.CanSeek && source.Length-source.Position < w*h*4+32) throw new EndOfStreamException();
        byte[] pixels = new byte[w*h*4];
        source.ReadExactly(pixels);
        Span<byte> digest = stackalloc byte[32];
        source.ReadExactly(digest);
        if (!digest.SequenceEqual(RdpFrameRecorder.Digest(header,pixels))) throw new InvalidDataException("Frame checksum mismatch.");
        return new(time,new(0,0,w,h,pixels));
    }

    /// <summary>Read a local seekable stream from the start, validating skipped frames. Provide a dedicated reader.</summary>
    public static async Task PlayAsync(Stream source, Func<RdpRecordedFrame,CancellationToken,ValueTask> display,
        TimeSpan start = default, double speed = 1, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(display);
        if (!double.IsFinite(speed) || speed is < 0.25 or > 8) throw new ArgumentOutOfRangeException(nameof(speed));
        if (start < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(start));
        token.ThrowIfCancellationRequested();
        source.Position = 0;
        var clock = Stopwatch.StartNew();
        var previous = TimeSpan.Zero;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Read(source) is not { } frame) return;
            if (frame.Elapsed < previous) throw new InvalidDataException("Frame time moved backwards.");
            previous = frame.Elapsed;
            if (frame.Elapsed < start) continue;
            TimeSpan due = (frame.Elapsed-start)/speed;
            while (due-clock.Elapsed is var wait && wait > TimeSpan.Zero)
                await Task.Delay(wait > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : wait, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await display(frame,token).ConfigureAwait(false);
        }
    }
}
