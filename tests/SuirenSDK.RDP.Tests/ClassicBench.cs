using System.Diagnostics;
using SuirenSDK.RDP;

internal static class ClassicBench
{
    // Shared by the pinned baseline and candidate. Artificial BGRA and planar tiles only.
    internal static async Task RunAsync(bool trace)
    {
        foreach (bool planar in new[] { false, true })
        {
            const int width = 64, height = 64, count = 2000;
            byte[] body = Build(width, height, planar);
            int length = body.Length + 8;
            byte[] packet = [0, (byte)(0x80 | length >> 8), (byte)length, 1, (byte)(body.Length + 2),
                (byte)((body.Length + 2) >> 8), 1, 0, .. body];
            using var stream = new EndlessTile(packet);
            var wire = new McsConnection(stream, 1010, 1007);
            var options = new RdpClientOptions { BitsPerPixel = 32 };
            // TRACE_OPTIONS
            await using var session = new RdpSession(new(wire, 1, 1002, new(1920, 1080, 32)), new(wire), options: options);
            for (int i = 0; i < 3000; ++i) _ = await session.ReadEventAsync();
            long[] times = new long[count];
            for (int sample = 0; sample < 5; ++sample)
            {
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < count; ++i)
                {
                    long before = Stopwatch.GetTimestamp();
                    _ = await session.ReadEventAsync();
                    times[i] = Stopwatch.GetTimestamp() - before;
                }
                long allocated = (GC.GetAllocatedBytesForCurrentThread() - start) / count;
                Array.Sort(times);
                Console.WriteLine($"Classic planar={planar} trace={trace} p50ns={times[count/2]*1000000000L/Stopwatch.Frequency} p95ns={times[count*95/100]*1000000000L/Stopwatch.Frequency} bytes={allocated}");
            }
        }
    }

    internal static byte[] Build(int width, int height, bool planar, int clip = 0)
    {
        var pixels = new byte[width * height * 4];
        new Random(37).NextBytes(pixels);
        return RdpWire.Build(w =>
        {
            foreach (int n in new[] { 1, 0, 0, width - clip - 1, height - 1, width, height, 32,
                planar ? 0x401 : 0, planar ? width * height * 3 + 1 : pixels.Length }) w.U16(n);
            if (!planar) w.Write(pixels);
            else
            {
                w.Write((byte)0x20);
                for (int c = 2; c >= 0; c--)
                    for (int i = c; i < pixels.Length; i += 4) w.Write(pixels[i]);
            }
        });
    }

    internal static void Verify()
    {
        var info = new RdpSessionInfo(1920, 1080, 32);
        foreach (var width in new[] { 1, 3, 4, 7, 8, 15, 16, 17, 31, 64, 1172, 1912 })
        foreach (var clip in new[] { 0, Math.Min(3, width - 1) })
        {
            int height = Math.Min(13, 16000 / width);
            var source = new byte[width * height * 4];
            new Random(37).NextBytes(source);
            foreach (bool planar in new[] { false, true })
            {
                var image = BitmapUpdate.Decode(new(Build(width, height, planar, clip)), info).Single();
                var bytes = image.Bgra32.Span;
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width - clip; x++)
                {
                    int index = (y * (width - clip) + x) * 4;
                    int input = ((height - y - 1) * width + x) * 4;
                    if (bytes[index + 3] != 255 || !bytes.Slice(index, 3).SequenceEqual(source.AsSpan(input, 3)))
                        throw new Exception("Classic BGRA mismatch.");
                }
            }
        }
        McsTests.Check(true, "Classic raw and planar pixels match across strides, clipping and vector tails");
    }

    private sealed class EndlessTile(byte[] tile) : MemoryStream(tile)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => ValueTask.CompletedTask;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == Length) Position = 0;
            return base.ReadAsync(buffer, token);
        }
    }
}
