using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace SuirenSDK.RDP;

// MS-RDPEUDP v1 reliable mode. The upper layer is always TLS. One unacknowledged
// outbound datagram at a time, with backoff. Missing inbound source datagrams
// are recovered by retransmission, never by interpreting parity as source data.
internal sealed class ReliableUdpStream : Stream
{
    private const int Window = 64, Mtu = 1232, Chunk = 1024;
    private readonly Socket socket;
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<byte[]> input = Channel.CreateBounded<byte[]>(Window);
    private readonly Dictionary<uint, byte[]> reorder = [];
    private TaskCompletionSource<bool> changed = Signal();
    private uint source, coded, contiguous, highest;
    private int buffered, advertised, history = 1, disposed;
    private bool acknowledged = true, cwr, congestion;
    private long transmissions, retransmissions;
    internal (long Data,long Retries) Counters { get { lock(gate) return (transmissions,retransmissions); } }
    private long lastSeen, lastSent;
    private int retry = 500;
    private ReadOnlyMemory<byte> current;

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static IOException Invalid() => new("Invalid reliable UDP transport.");
    private static ushort U16(ReadOnlySpan<byte> p) => BinaryPrimitives.ReadUInt16BigEndian(p);
    private static uint U32(ReadOnlySpan<byte> p) => BinaryPrimitives.ReadUInt32BigEndian(p);
    private static void Short(Span<byte> p, int value) => BinaryPrimitives.WriteUInt16BigEndian(p, checked((ushort)value));
    private static void Word(Span<byte> p, uint value) => BinaryPrimitives.WriteUInt32BigEndian(p, value);

    private ReliableUdpStream(Socket socket) => this.socket = socket;

    internal static async Task<ReliableUdpStream> ConnectAsync(IPEndPoint peer, CancellationToken token)
    {
        var stream = new ReliableUdpStream(new Socket(peer.AddressFamily, SocketType.Dgram, ProtocolType.Udp));
        try
        {
            await stream.socket.ConnectAsync(peer, token).ConfigureAwait(false);
            await stream.Handshake(token).ConfigureAwait(false);
            stream.Start();
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static ReliableUdpStream FromHandshake(Socket socket, uint localInitial, uint peerInitial, int peerWindow)
    {
        var stream = new ReliableUdpStream(socket)
        {
            source = localInitial, coded = localInitial, contiguous = peerInitial, highest = peerInitial,
            advertised = peerWindow, lastSeen = Environment.TickCount64, lastSent = Environment.TickCount64
        };
        stream.Start();
        return stream;
    }

    private void Start()
    {
        _ = Receive();
        _ = Watch();
    }

    private async Task Handshake(CancellationToken token)
    {
        var syn = new byte[Mtu];
        Word(syn, uint.MaxValue);
        Short(syn.AsSpan(4), Window);
        Short(syn.AsSpan(6), 1);
        RandomNumberGenerator.Fill(syn.AsSpan(8, 4));
        source = coded = U32(syn.AsSpan(8));
        Short(syn.AsSpan(12), Mtu);
        Short(syn.AsSpan(14), Mtu);
        var reply = new byte[4096];
        for (int n = 0; n < 4; n++)
        {
            long start = Environment.TickCount64;
            await Send(syn, token).ConfigureAwait(false);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
            timer.CancelAfter(500);
            int size;
            try { size = await socket.ReceiveAsync(reply, SocketFlags.None, timer.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }
            if (size < 16 || U32(reply) != source || U16(reply.AsSpan(6)) != 5 ||
                U16(reply.AsSpan(12)) is < 1132 or > Mtu || U16(reply.AsSpan(14)) is < 1132 or > Mtu ||
                size != Math.Min(U16(reply.AsSpan(12)), U16(reply.AsSpan(14)))) throw Invalid();
            highest = contiguous = U32(reply.AsSpan(8));
            advertised = U16(reply.AsSpan(4));
            lastSeen = Environment.TickCount64;
            retry = (int)Math.Clamp(2 * (lastSeen - start), 500, 2000);
            await Send(Packet(default), token).ConfigureAwait(false);
            return;
        }
        throw new TimeoutException("Reliable UDP handshake timed out.");
    }

    private async ValueTask Send(byte[] packet, CancellationToken token)
    {
        if (await socket.SendAsync(packet, SocketFlags.None, token).ConfigureAwait(false) != packet.Length) throw Invalid();
        Interlocked.Exchange(ref lastSent, Environment.TickCount64);
    }

    // The vector starts at the largest source number, runs backwards, and
    // includes gaps. Retain a tail for duplicate/retransmitted packets.
    private byte[] Packet(ReadOnlySpan<byte> data)
    {
        lock (gate)
        {
            Span<byte> vector = stackalloc byte[Window + 2];
            int count = 0;
            int ahead = (int)(highest - contiguous);
            for (int i = 0; i < ahead + history; i++)
            {
                int state = i >= ahead || reorder.ContainsKey(highest - (uint)i) ? 0 : 0xc0;
                if (count == 0 || (vector[count - 1] & 0xc0) != state || (vector[count - 1] & 63) == 63)
                    vector[count++] = (byte)(state + 1);
                else vector[count - 1]++;
            }
            int offset = (10 + count + 3) & ~3;
            var bytes = new byte[offset + (data.IsEmpty ? 0 : 8 + data.Length)];
            Word(bytes, highest);
            Short(bytes.AsSpan(4), Window - buffered);
            Short(bytes.AsSpan(6), 4 | (congestion ? 32 : 0) | (data.IsEmpty ? 0 : 8 | (cwr ? 64 : 0)));
            Short(bytes.AsSpan(8), count);
            vector[..count].CopyTo(bytes.AsSpan(10));
            if (!data.IsEmpty)
            {
                Word(bytes.AsSpan(offset), ++coded);
                Word(bytes.AsSpan(offset + 4), source);
                data.CopyTo(bytes.AsSpan(offset + 8));
                cwr = false;
            }
            return bytes;
        }
    }

    private bool Accept(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10) return false;
        int flags = U16(data[6..]);
        if (flags == 5 && data.Length >= 16 && U32(data[8..]) == contiguous) return true;
        if ((flags & 4) == 0 || (flags & ~0x57c) != 0) return false;
        int size = U16(data[8..]);
        int offset = ((size + 13) & ~3) + ((flags & 256) == 0 ? 0 : 4);
        if (size > 2048 || data.Length < offset) return false;
        uint ack = U32(data);
        bool received = false;
        int distance = 0;
        foreach (byte run in data.Slice(10, size))
        {
            int length = run & 63;
            if (length == 0 || (run >> 6) is 1 or 2) return false;
            if (ack - source - (uint)distance < length && run < 64) received = true;
            distance += length;
        }
        if ((flags & 8) != 0 && (data.Length <= offset + 8 || data.Length > offset + 12 + Mtu)) return false;
        if ((flags & 8) == 0 && data.Length != offset) return false;
        Interlocked.Exchange(ref lastSeen, Environment.TickCount64);
        if ((flags & 32) != 0) cwr = true;
        if ((flags & 64) != 0) congestion = false;
        if (ack == source)
        {
            advertised = U16(data[4..]);
            if (received) acknowledged = true;
            if (acknowledged && (received || advertised != 0)) Wake();
        }
        if ((flags & 8) == 0 || (flags & 16) != 0) return false;
        uint sequence = U32(data[(offset + 4)..]);
        uint step = sequence - contiguous;
        if (step == 0 || step > Window - buffered || reorder.ContainsKey(sequence)) return true;
        reorder.Add(sequence, data[(offset + 8)..].ToArray());
        if (step > highest - contiguous) highest = sequence;
        while (reorder.Remove(contiguous + 1, out var item))
        {
            contiguous++;
            history = Math.Min(history + 1, 63);
            buffered++;
            if (!input.Writer.TryWrite(item)) throw Invalid();
        }
        if (reorder.Count >= 3) congestion = true;
        return true;
    }

    private void Wake()
    {
        changed.TrySetResult(true);
        changed = Signal();
    }

    private async Task Receive()
    {
        var data = new byte[4096];
        try
        {
            while (true)
            {
                int size = await socket.ReceiveAsync(data, SocketFlags.None, stop.Token).ConfigureAwait(false);
                bool reply;
                lock (gate) reply = Accept(data.AsSpan(0, size));
                if (reply) await Send(Packet(default), stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) { Fail(e); }
    }

    private async Task Watch()
    {
        try
        {
            while (true)
            {
                await Task.Delay(5000, stop.Token).ConfigureAwait(false);
                long now = Environment.TickCount64;
                if (now - Interlocked.Read(ref lastSeen) >= 65000) throw new TimeoutException();
                if (now - Interlocked.Read(ref lastSent) >= 15000) await Send(Packet(default), stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) { Fail(e); }
    }

    private void Fail(Exception e)
    {
        input.Writer.TryComplete(new IOException("Reliable UDP channel closed.", e));
        Dispose();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token = default)
    {
        if (destination.IsEmpty) return 0;
        if (current.IsEmpty)
        {
            try { current = await input.Reader.ReadAsync(token).ConfigureAwait(false); }
            catch (ChannelClosedException e) { throw new IOException("Reliable UDP receive failed.", e); }
            bool update;
            lock (gate) update = buffered-- == Window;
            if (update) await Send(Packet(default), token).ConfigureAwait(false);
        }
        int count = Math.Min(destination.Length, current.Length);
        current[..count].CopyTo(destination);
        current = current[count..];
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, token);
        while (!buffer.IsEmpty)
        {
            Task signal;
            while (true)
            {
                lock (gate)
                {
                    if (advertised > 0) { source++; acknowledged = false; break; }
                    signal = changed.Task;
                }
                await signal.WaitAsync(TimeSpan.FromSeconds(65), lifetime.Token).ConfigureAwait(false);
            }
            var chunk = buffer[..Math.Min(Chunk, buffer.Length)];
            long start = Environment.TickCount64;
            for (int attempt = 0; ; attempt++)
            {
                lock (gate)
                {
                    if (acknowledged) break;
                    signal = changed.Task;
                }
                if (attempt >= 5) throw new TimeoutException("Reliable UDP acknowledgement timed out.");
                await Send(Packet(chunk.Span), lifetime.Token).ConfigureAwait(false);
                lock (gate) { transmissions++; if (attempt > 0) retransmissions++; }
                try
                {
                    await signal.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(4000, retry << attempt)), lifetime.Token)
                        .ConfigureAwait(false);
                    if (attempt == 0) retry = (int)Math.Clamp(2 * (Environment.TickCount64 - start), 500, 2000);
                }
                catch (TimeoutException) { }
            }
            buffer = buffer[chunk.Length..];
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
        {
            stop.Cancel();
            socket.Dispose();
            input.Writer.TryComplete();
        }
        base.Dispose(disposing);
    }
    public override bool CanRead => disposed == 0;
    public override bool CanWrite => disposed == 0;
    public override bool CanSeek => false;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
