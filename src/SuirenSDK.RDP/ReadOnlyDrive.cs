using System.Buffers.Binary;
using System.IO.Enumeration;
using System.Text;
using static SuirenSDK.RDP.DeviceChannel;

namespace SuirenSDK.RDP;

/// <summary>A flat snapshot of at most 128 files and 16 MiB. Never interprets names as host paths.</summary>
public sealed partial class RdpReadOnlyDrive
{
    internal readonly Dictionary<string, byte[]> Files = new(StringComparer.OrdinalIgnoreCase);
    internal readonly long Units;
    public RdpReadOnlyDrive(IReadOnlyDictionary<string, byte[]> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        int remaining = 16 * 1024 * 1024;
        foreach (var (name, bytes) in files)
        {
            if (Files.Count == 128 || bytes is null || bytes.Length > remaining ||
                string.IsNullOrWhiteSpace(name) || name.Length > 120 || name[^1] is '.' or ' ' ||
                name.Any(c => char.IsControl(c) || char.IsSurrogate(c) || "<>:\"/\\|?*".Contains(c)) ||
                !Files.TryAdd(name, bytes.ToArray()))
                throw new ArgumentException("Invalid drive snapshot.", nameof(files));
            remaining -= bytes.Length;
            Units += (bytes.Length + 511L) / 512;
        }
    }
}

internal sealed class DriveHandles(RdpReadOnlyDrive original,bool writable=false)
{
    private readonly RdpReadOnlyDrive drive=writable ? new(original.Files) : original;
    private sealed class Handle(byte[]? file,string name,bool editable)
    {
        internal readonly byte[]? File = file;
        internal readonly bool Writable = editable;
        internal readonly string Name = name;
        internal bool Dirty;
        internal string[]? Matches;
        internal int Index;
    }

    private readonly Dictionary<uint, Handle> handles = [];
    private uint next;
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    private static string Path(PacketReader p, uint length)
    {
        if (length == 0) return "";
        if (length > 512 || (length & 1) != 0) throw new InvalidDataException("Invalid drive path size.");
        var raw = p.Take((int)length).Span;
        if (raw[^2] != 0 || raw[^1] != 0) throw new InvalidDataException("Unterminated drive path.");
        string name;
        try { name = Utf16.GetString(raw[..^2]); }
        catch (DecoderFallbackException) { throw new InvalidDataException("Invalid drive path encoding."); }
        return name.StartsWith('\\') ? name[1..] : name;
    }

    internal byte[] Process(PacketReader p, uint file, uint completion, uint major, uint sub, Queue<RdpEvent>? events=null)
    {
        byte[] Finish(uint status = 0, byte[]? body = null, uint number = 0)
        {
            p.Take(p.Remaining);
            return Complete(1, completion, major, status, body, number);
        }
        if (major == 0)
        {
            uint access = p.U32(); p.Take(16);
            uint disposition = p.U32(), flags = p.U32();
            string name = Path(p, p.U32()); p.End();
            // Existing files only. Never create, delete, rename or reach a local filesystem.
            bool edit=writable && name.Length!=0 && (access & 0x40000002u)!=0;
            if ((access & ~(edit ? 0xe01201bfu : 0xa01200a9u)) != 0 || disposition != 1 || (flags & 0x1000) != 0 ||
                name.IndexOfAny(['\\', '/', ':', '\0']) >= 0 || handles.Count >= 64) return Finish(Denied);
            byte[]? contents = null;
            if (name.Length != 0 && !drive.Files.TryGetValue(name, out contents)) return Finish(0xc0000034);
            if ((flags & 1) != 0 && contents is not null || (flags & 64) != 0 && contents is null) return Finish(Invalid);
            do { next++; } while (next == 0 || handles.ContainsKey(next));
            handles.Add(next, new(contents,name,edit));
            return Finish(number: next);
        }
        if (!handles.TryGetValue(file, out var handle)) return Finish(InvalidHandle);
        switch (major)
        {
            case 2:
                p.Take(32); p.End(); handles.Remove(file);
                if (handle.Dirty) events?.Enqueue(new RdpDriveEdit(handle.Name,handle.File!.ToArray()));
                return Finish();
            case 4 when handle.Writable && handle.File is { } target:
                uint n=p.U32();
                ulong start=BinaryPrimitives.ReadUInt64LittleEndian(p.Take(8).Span);
                p.Take(20);
                if (n>1048576 || n!=p.Remaining || start>(ulong)target.Length || n>(ulong)target.Length-start)
                    return Finish(Invalid);
                p.Take((int)n).Span.CopyTo(target.AsSpan((int)start));
                handle.Dirty |= n>0;
                return Finish(number:n);
            case 3 when handle.File is { } bytes:
                uint count = p.U32();
                ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(p.Take(8).Span);
                p.Take(20); p.End();
                if (count > 1024 * 1024) return Finish(Invalid);
                if (offset >= (ulong)bytes.Length) return Finish();
                return Finish(body: bytes.AsSpan((int)offset, Math.Min((int)count, bytes.Length - (int)offset)).ToArray());
            case 4 or 6 or 11: return Finish(Denied);
            case 5 or 10:
                uint info = p.U32(), length = p.U32(); p.Take(24); p.Take(checked((int)length)); p.End();
                var answer = major == 5 ? Info(info, handle.File) : Volume(info);
                return answer is null ? Finish(Unsupported) : Finish(body: answer);
            case 12 when sub == 1 && handle.File is null:
                uint type = p.U32();
                int first = p.Byte(); uint size = p.U32(); p.Take(23);
                if (type is not (1 or 2 or 3 or 12)) return Finish(Unsupported);
                if (first != 0)
                {
                    string mask = Path(p, size); p.End();
                    if (mask.IndexOfAny(['\\', '/', ':', '\0']) >= 0) return Finish(Denied);
                    if (mask is "" or "*.*") mask = "*";
                    handle.Matches = drive.Files.Keys.Where(n => FileSystemName.MatchesWin32Expression(mask, n)).ToArray();
                    handle.Index = 0;
                }
                if (handle.Matches is null) return Finish(Invalid);
                if (handle.Index >= handle.Matches.Length) return Finish(0x80000006);
                string match = handle.Matches[handle.Index++];
                return Finish(body: Entry(type, match, drive.Files[match].Length));
            default: return Finish(Unsupported);
        }
    }

    private byte[]? Info(uint info, byte[]? data)
    {
        if (info is not (4 or 5 or 35)) return null;
        return RdpWire.Build(w =>
        {
            if (info == 5)
            {
                long size = data?.Length ?? 0;
                w.Write((size + 511) & ~511L); w.Write(size); w.Write(1); w.Write(false); w.Write(data is null);
            }
            else
            {
                if (info == 4) w.Write(new byte[32]);
                w.Write(data is null ? 0x11 : writable ? 0x80 : 1);
                if (info == 35) w.Write(0);
            }
        });
    }

    private byte[]? Volume(uint info)
    {
        if (info is not (1 or 3 or 4 or 5 or 7)) return null;
        return RdpWire.Build(w =>
        {
            var label = Encoding.Unicode.GetBytes("SHARE");
            switch (info)
            {
                case 1: w.Write(0L); w.Write(1); w.Write(label.Length); w.Write(false); w.Write(label); break;
                case 3 or 7:
                    w.Write(Math.Max(1, drive.Units)); w.Write(0L);
                    if (info == 7) w.Write(0L);
                    w.Write(1); w.Write(512); break;
                case 4: w.Write(7); w.Write(writable ? 0 : 2); break;
                case 5: w.Write(writable ? 6 : 0x80006); w.Write(120); w.Write(label.Length); w.Write(label); break;
            }
        });
    }

    private byte[] Entry(uint type, string name, long size) => RdpWire.Build(w =>
    {
        var encoded = Encoding.Unicode.GetBytes(name);
        w.Write(0L); // One entry, no next offset.
        if (type != 12)
        {
            w.Write(new byte[32]); w.Write(size); w.Write((size + 511) & ~511L); w.Write(writable ? 0x80 : 1);
        }
        w.Write(encoded.Length);
        if (type is 2 or 3) w.Write(0);
        if (type == 3) w.Write(new byte[25]); // MS-RDPEFS omits the reserved byte.
        w.Write(encoded);
    });
}
