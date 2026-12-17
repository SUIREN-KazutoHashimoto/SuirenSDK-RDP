using System.Text;

namespace SuirenSDK.RDP;

/// <summary>Explicit opt-ins. No device enumeration, native driver calls or local file system access.</summary>
public sealed record RdpDeviceOptions
{
    public RdpReadOnlyDrive? Drive { get; init; }
    public bool AllowSnapshotEdits { get; init; }
    public int MaximumPrintJobBytes { get; init; } = 4 * 1024 * 1024;
    public bool ReceivePrintJobs { get; init; }
    public bool EnableParallelPort { get; init; }
    public bool EnableSerialPort { get; init; }
    public bool EnableSmartCardRequests { get; init; }
    public bool EnableWebAuthnRequests { get; init; }
    public bool EnableVirtualCamera { get; init; }
    internal bool Static => Drive is not null || ReceivePrintJobs || EnableParallelPort || EnableSerialPort || EnableSmartCardRequests;
    internal bool Dynamic => EnableWebAuthnRequests || EnableVirtualCamera;
    internal uint Policy => (Drive is null ? 0u : 1u) | (ReceivePrintJobs ? 2u : 0u) | (EnableSerialPort || EnableParallelPort ? 4u : 0u) |
        (EnableSmartCardRequests || Dynamic ? 16u : 0u);
    public override string ToString() => nameof(RdpDeviceOptions);
}

public enum RdpDeviceOperation { SerialRead, SerialWrite, SerialControl, SmartCardControl, WebAuthn, CameraSample, ParallelRead, ParallelWrite, ParallelControl }
public sealed record RdpDeviceRequest : RdpEvent
{
    internal RdpDeviceRequest(RdpDeviceOperation operation, uint code, ReadOnlyMemory<byte> body, int maximum)
        => (Operation, Code, Data, MaximumResponseBytes) = (operation, code, body, maximum);
    public RdpDeviceOperation Operation { get; }
    public uint Code { get; }
    public ReadOnlyMemory<byte> Data { get; }
    public int MaximumResponseBytes { get; }
    public override string ToString() => $"{nameof(RdpDeviceRequest)}({Operation})";
}

public sealed record RdpPrintJob(ReadOnlyMemory<byte> Data) : RdpEvent
{
    public override string ToString() => nameof(RdpPrintJob);
}
public sealed record RdpDeviceStatus(string Device, uint Status) : RdpEvent;

public sealed partial class RdpSession
{
    private DeviceChannel? devices;
    private DeviceDynamic? deviceDynamic;

    /// <summary>Answer an outstanding request from this session. Refuse by default. Never forward peer data directly to local devices.</summary>
    public ValueTask RespondToDeviceAsync(RdpDeviceRequest request, bool allow = false,
        ReadOnlyMemory<byte> response = default, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (response.Length > request.MaximumResponseBytes || (!allow && !response.IsEmpty))
            throw new ArgumentException("Invalid device response.");
        return request.Operation is RdpDeviceOperation.WebAuthn or RdpDeviceOperation.CameraSample
            ? SendChannelMessagesAsync("drdynvc", () => deviceDynamic?.Reply(request, allow, response)
                ?? throw new ArgumentException("Unknown device request."), token)
            : SendChannelMessageAsync("rdpdr", () => devices?.Reply(request, allow, response)
                ?? throw new ArgumentException("Unknown device request."), token);
    }
}

// MS-RDPEFS 2.2. Only devices selected by the application and accepted by the server can receive I/O.
internal sealed class DeviceChannel(RdpDeviceOptions settings, string clientName)
{
    internal const uint Denied = 0xc0000022, Unsupported = 0xc00000bb, Invalid = 0xc000000d, InvalidHandle = 0xc0000008;
    private const uint Drive = 1, Printer = 2, Port = 3, Card = 4, ParallelPort = 5;
    private static readonly string[] Names = ["", "SHARE", "PRN1", "COM1", "SCARD", "LPT1"];
    private readonly Dictionary<uint, bool> announced = [];
    private readonly HashSet<uint> acknowledged = [];
    private readonly HashSet<int> caps = [];
    private readonly Dictionary<RdpDeviceRequest, (uint Device, uint Completion, uint Major)> active =
        new(ReferenceEqualityComparer.Instance);
    private readonly DriveHandles? drive = settings.Drive is { } volume ? new(volume,settings.AllowSnapshotEdits) : null;
    private MemoryStream? spool;
    private bool failedPrint;
    private readonly HashSet<uint> openPorts = [];
    internal bool Owns(RdpDeviceRequest request) => active.ContainsKey(request);
    private int minor;
    private uint clientId;
    private bool capabilities, confirmed, waitLogon, loggedOn, sent;

    private static byte[] Core(int type, Action<BinaryWriter> body) =>
        RdpWire.Build(w => { w.U16(0x4472); w.U16(type); body(w); });
    private static InvalidDataException Bad() => new("Invalid device redirection message.");
    private static byte[] Wide(string name) => Encoding.Unicode.GetBytes(name + "\0");
    internal List<byte[]> Process(byte[] data, Queue<RdpEvent> events)
    {
        var p = new PacketReader(data);
        int component = p.U16(), command = p.U16();
        if (component == 0x5052 && settings.ReceivePrintJobs && sent) return []; // No printer cache or XPS mode.
        if (component != 0x4472) throw Bad();
        var result = new List<byte[]>();
        switch (command)
        {
            case 0x496e when minor == 0:
                if (p.U16() != 1 || (minor = p.U16()) is not (10 or 12 or 13)) throw Bad();
                clientId = p.U32();
                result.Add(Core(0x4343, w => { w.U16(1); w.U16(minor); w.Write(clientId); }));
                var name = Wide(clientName);
                result.Add(Core(0x434e, w => { w.Write(1); w.Write(0); w.Write(name.Length); w.Write(name); }));
                break;
            case 0x5350 when minor != 0 && !capabilities:
                result.Add(Capabilities(p));
                capabilities = true;
                break;
            case 0x4343 when minor != 0 && !confirmed:
                if (p.U16() != 1 || p.U16() != minor || p.U32() != clientId) throw Bad();
                confirmed = true;
                break;
            case 0x554c when confirmed && capabilities:
                loggedOn = true;
                break;
            case 0x6472 when sent:
                uint id = p.U32(), status = p.U32();
                if (!announced.ContainsKey(id) || !acknowledged.Add(id)) throw Bad();
                announced[id] = status == 0;
                events.Enqueue(new RdpDeviceStatus(Names[id], status));
                break;
            case 0x4952 when sent:
                if (Request(p, events) is { } reply) result.Add(reply);
                break;
            default: throw Bad();
        }
        p.End();
        if (confirmed && capabilities && !sent && (!waitLogon || loggedOn))
        {
            sent = true;
            result.Add(Announce());
        }
        return result;
    }

    private byte[] Capabilities(PacketReader p)
    {
        int count = p.U16(); p.U16();
        if (count is 0 or > 32) throw Bad();
        for (int i = 0; i < count; i++)
        {
            int type = p.U16(), length = p.U16();
            var cap = new PacketReader(p.Take(length - 4));
            uint version = cap.U32();
            if (!caps.Add(type)) throw Bad();
            if (type != 1) continue;
            if (version is not (1 or 2)) throw Bad();
            cap.Take(20);
            waitLogon = (cap.U32() & 4) != 0;
            cap.Take(version == 2 ? 12 : 8);
            cap.End();
        }
        if (!caps.Contains(1)) throw Bad();
        if (settings.Drive is null) caps.Remove(4);
        if (!settings.ReceivePrintJobs) caps.Remove(2);
        if (!settings.EnableSerialPort && !settings.EnableParallelPort) caps.Remove(3);
        if (!settings.EnableSmartCardRequests) caps.Remove(5);
        caps.RemoveWhere(n => n is < 1 or > 5);
        return Core(0x4350, w =>
        {
            w.U16(caps.Count); w.U16(0);
            w.U16(1); w.U16(44); w.Write(2); w.Write(0L); w.U16(1); w.U16(minor);
            w.Write(0x3fff); w.Write(0); w.Write(waitLogon ? 6 : 2); w.Write(0L); w.Write(0);
            foreach (int n in caps.Order().Skip(1)) { w.U16(n); w.U16(8); w.Write(1); }
        });
    }

    private byte[] Announce()
    {
        if (caps.Contains(4)) announced.Add(Drive, false);
        if (caps.Contains(2)) announced.Add(Printer, false);
        if (caps.Contains(3) && settings.EnableSerialPort) announced.Add(Port, false);
        if (caps.Contains(3) && settings.EnableParallelPort) announced.Add(ParallelPort, false);
        if (caps.Contains(5)) announced.Add(Card, false);
        return Core(0x4441, w =>
        {
            w.Write(announced.Count);
            foreach (uint id in announced.Keys)
            {
                w.Write(id switch { Drive => 8, Printer => 4, Port => 1, ParallelPort => 2, _ => 32 });
                w.Write(id); w.Write(Encoding.ASCII.GetBytes(Names[id].PadRight(8, '\0')));
                if (id != Printer) { w.Write(0); continue; }
                byte[] driver = Wide("Generic / Text Only"), queue = Wide("Suiren Text");
                w.Write(26 + driver.Length + queue.Length);
                w.Write(0L); w.Write(2); w.Write(driver.Length); w.Write(queue.Length); w.Write(0);
                w.U16(0); w.Write(driver); w.Write(queue);
            }
        });
    }

    internal static byte[] Complete(uint id, uint completion, uint major, uint status, byte[]? body = null, uint number = 0) =>
        Core(0x4943, w =>
        {
            w.Write(id); w.Write(completion); w.Write(status);
            if (major == 0 || major == 4)
            {
                w.Write(number);
                if (major == 4 || id != Printer) w.Write((byte)0);
            }
            else if (major == 2) { w.Write(0); if (id == Drive) w.Write((byte)0); }
            else { w.Write(body?.Length ?? 0); if (body is not null) w.Write(body); }
        });

    private byte[]? Request(PacketReader p, Queue<RdpEvent> events)
    {
        uint id = p.U32(), file = p.U32(), completion = p.U32(), major = p.U32(), sub = p.U32();
        if (!announced.GetValueOrDefault(id) || active.Values.Any(x => x.Completion == completion)) throw Bad();
        byte[] Finish(uint status, uint number = 0)
        {
            p.Take(p.Remaining);
            return Complete(id, completion, major, status, number: number);
        }
        byte[]? Defer(RdpDeviceOperation operation, uint code, ReadOnlyMemory<byte> data, uint max)
        {
            if (max > 65536 || data.Length > 65536 || active.Count >= 16) return Finish(Invalid);
            p.End();
            var request = new RdpDeviceRequest(operation, code, data, (int)max);
            active.Add(request, (id, completion, major));
            events.Enqueue(request);
            return null;
        }
        if (id == Drive) return drive!.Process(p, file, completion, major, sub,events);
        if (major == 0 && id is Printer or Port or ParallelPort)
        {
            p.Take(28); p.Take(checked((int)p.U32())); p.End();
            if (id == Printer)
            {
                if (spool is not null) return Finish(Denied);
                spool = new(); failedPrint = false;
            }
            else
            {
                if (!openPorts.Add(id)) return Finish(Denied);
            }
            return Finish(0, 1);
        }
        if (id == Printer && (spool is null || file != 1) || (id is Port or ParallelPort) && (!openPorts.Contains(id) || file != 1))
            return Finish(InvalidHandle);
        if (major == 2 && id is Printer or Port or ParallelPort)
        {
            p.Take(32); p.End();
            if (id == Printer)
            {
                if (!failedPrint) events.Enqueue(new RdpPrintJob(spool!.ToArray()));
                spool!.Dispose(); spool = null;
                if (failedPrint) return Finish(Denied);
            }
            else
            {
                if (active.Values.Any(x => x.Device == id)) return Finish(Denied);
                openPorts.Remove(id);
            }
            return Finish(0);
        }
        if (major == 4 && id is Printer or Port or ParallelPort)
        {
            uint size = p.U32(); p.Take(28);
            var bytes = p.Take(checked((int)size)); p.End();
            if (id is Port or ParallelPort) return Defer(id == Port ? RdpDeviceOperation.SerialWrite : RdpDeviceOperation.ParallelWrite, 0, bytes, 0);
            if (failedPrint || spool!.Length + size > settings.MaximumPrintJobBytes)
            {
                failedPrint = true;
                return Finish(Denied);
            }
            spool.Write(bytes.Span);
            return Finish(0, size);
        }
        if (major == 3 && id is Port or ParallelPort)
        {
            uint size = p.U32(); p.Take(28);
            return Defer(id == Port ? RdpDeviceOperation.SerialRead : RdpDeviceOperation.ParallelRead, 0, default, size);
        }
        if (major == 14 && id is Port or ParallelPort or Card)
        {
            uint max = p.U32(), size = p.U32(), code = p.U32();
            p.Take(20);
            return Defer(id == Port ? RdpDeviceOperation.SerialControl : id == ParallelPort ? RdpDeviceOperation.ParallelControl : RdpDeviceOperation.SmartCardControl,
                code, p.Take(checked((int)size)), max);
        }
        return Finish(Unsupported);
    }

    internal byte[] Reply(RdpDeviceRequest request, bool allow, ReadOnlyMemory<byte> response)
    {
        if (!active.Remove(request, out var io)) throw new ArgumentException("Unknown or expired device request.");
        return Complete(io.Device, io.Completion, io.Major, allow ? 0 : Denied, allow ? response.ToArray() : null,
            allow && io.Major == 4 ? (uint)request.Data.Length : 0);
    }
}
