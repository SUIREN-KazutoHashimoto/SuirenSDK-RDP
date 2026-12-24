using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SuirenSDK.RDP;

// Application code. The SDK does not open paths. See README.md for the approval
// boundary, local NTFS requirements, and error handling.
internal static class ClipboardStorage
{
    // Validate the selected path without resolving dot components, aliases or separators.
    internal static string[] Components(string selectedDirectory)
    {
        if (selectedDirectory.Length is < 4 or > 32767 || !char.IsAsciiLetter(selectedDirectory[0]) ||
            selectedDirectory[1..3] != @":\" || selectedDirectory.Contains('/'))
            throw new InvalidDataException("Select a local directory below a drive root.");
        string suffix = selectedDirectory[3..];
        if (suffix.EndsWith('\\')) suffix = suffix[..^1];
        string[] parts = suffix.Split('\\');
        if (parts.Length > 128) throw new InvalidDataException("Selected path too deep.");
        foreach (string part in parts) CheckComponent(part);
        return parts;
    }

    private static string FinalName(SafeFileHandle handle, int flags)
    {
        var buffer = new char[32768];
        uint count = GetFinalPathNameByHandleW(handle, buffer, buffer.Length, flags);
        if (count == 0) throw NativeFailure();
        if (count >= buffer.Length) throw new IOException("Destination name too long.");
        return new string(buffer, 0, (int)count);
    }

    private static string FixedNtfsVolume(SafeFileHandle handle)
    {
        const string prefix = @"\\?\Volume";
        string volume = FinalName(handle, 1); // VOLUME_NAME_GUID, normalized
        if (!volume.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !volume.EndsWith('\\') ||
            !Guid.TryParseExact(volume[prefix.Length..^1], "B", out _) || GetDriveTypeW(volume) != 3)
            throw new IOException("Expected a fixed volume root.");
        var fs = new char[32];
        if (!GetVolumeInformationByHandleW(handle, 0, 0, 0, 0, 0, fs, fs.Length)) throw NativeFailure();
        if (!fs.AsSpan(0, 5).SequenceEqual("NTFS\0")) throw new IOException("NTFS required.");
        return volume;
    }

    private static void CloseChain(List<SafeFileHandle>? handles)
    {
        if (handles == null) return;
        for (int i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
    }

    // Only this factory can issue a root. Never accept an arbitrary handle that might have
    // followed a link, or a path reopened after the user approved a different directory.
    internal sealed class PinnedRoot : IDisposable
    {
        private List<SafeFileHandle>? chain;
        internal string CanonicalPath { get; }

        private PinnedRoot(List<SafeFileHandle> handles, string canonical)
        {
            chain = handles;
            CanonicalPath = canonical;
        }

        internal static PinnedRoot Open(string selectedDirectory)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            string[] parts = Components(selectedDirectory);
            var handles = new List<SafeFileHandle>(parts.Length + 1);
            try
            {
                const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000, openExisting = 3;
                // Reject non-fixed mappings before opening. Recheck the actual volume by handle.
                if (GetDriveTypeW(selectedDirectory[..3]) != 3) throw new IOException("Select a local fixed drive.");
                var drive = CreateFileW(selectedDirectory[..3], DirectoryAccess,
                    FileShare.ReadWrite | FileShare.Delete, 0, openExisting, backupSemantics | openReparsePoint, 0);
                if (drive.IsInvalid) throw NativeFailure();
                handles.Add(drive);
                CheckDirectory(drive);
                string volume = FixedNtfsVolume(drive);
                foreach (string part in parts)
                {
                    var next = OpenComponent(handles[^1], part, directory: true, create: false);
                    handles.Add(next);
                    CheckDirectory(next);
                }
                string canonical = FinalName(handles[^1], 1);
                if (!string.Equals(canonical, volume + string.Join('\\', parts), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Destination alias or path mismatch.");
                return new PinnedRoot(handles, canonical);
            }
            catch { CloseChain(handles); throw; }
        }

        // One approval, one use. An overlapping Dispose cannot close a handle mid-transfer.
        internal async Task SaveApprovedAsync(string newFolderName, RdpClipboardTreeList approved,
            Func<RdpClipboardDownload, CancellationToken, Task> receive, CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(receive);
            token.ThrowIfCancellationRequested();
            var entries = ValidateOffer(newFolderName, approved);
            var owned = Interlocked.Exchange(ref chain, null) ?? throw new ObjectDisposedException(nameof(PinnedRoot));
            try
            {
                foreach (var handle in owned) CheckDirectory(handle);
                if (!string.Equals(CanonicalPath, FinalName(owned[^1], 1), StringComparison.Ordinal))
                    throw new IOException("Destination changed after approval.");
                token.ThrowIfCancellationRequested();
                await SaveCoreAsync(owned[^1], newFolderName, entries, receive, token).ConfigureAwait(false);
            }
            finally { CloseChain(owned); }
        }

        public void Dispose() => CloseChain(Interlocked.Exchange(ref chain, null));
    }

    internal static PinnedRoot PinLocalRoot(string selectedDirectory) => PinnedRoot.Open(selectedDirectory);

    internal static RdpClipboardTreeEntry[] ValidateOffer(string newFolderName, RdpClipboardTreeList approved)
    {
        if (!approved.Success || approved.Entries.Count is < 1 or > 128)
            throw new InvalidDataException("Expected a complete offer.");
        var entries = approved.Entries.ToArray();
        Validate(newFolderName, entries);
        return entries;
    }

    private static async Task SaveCoreAsync(SafeFileHandle selectedRoot, string newFolderName,
        RdpClipboardTreeEntry[] entries, Func<RdpClipboardDownload, CancellationToken, Task> receive,
        CancellationToken token)
    {
        var created = new List<SafeFileHandle>(entries.Length + 1);
        SafeFileHandle Create(SafeFileHandle parent, string name, bool directory)
        {
            var handle = OpenComponent(parent, name, directory, create: true);
            created.Add(handle);
            if (directory) CheckDirectory(handle);
            return handle;
        }

        try
        {
            var directories = new Dictionary<string, SafeFileHandle>(StringComparer.Ordinal)
            {
                [""] = Create(selectedRoot, newFolderName, directory: true)
            };
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var (parent, name) = Split(entry.RelativePath);
                var handle = Create(directories[parent], name, entry.IsDirectory);
                if (entry.File is not { } file)
                {
                    directories.Add(entry.RelativePath, handle);
                    continue;
                }

                // Only a borrowed handle goes to FileStream. Keep the exclusive
                // original in created until all transfers have finished.
                bool held = false;
                try
                {
                    handle.DangerousAddRef(ref held);
                    using var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
                    using var output = new FileStream(borrowed, FileAccess.Write, bufferSize: 1);
                    using var download = new RdpClipboardDownload(file, output);
                    if (!download.Complete) await receive(download, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (!download.Complete || output.Length != file.Size)
                        throw new EndOfStreamException("Incomplete file.");
                    output.Flush(flushToDisk: true);
                }
                finally { if (held) handle.DangerousRelease(); }
            }
            token.ThrowIfCancellationRequested();
        }
        catch (Exception transfer)
        {
            // Delete only the objects we created. Never reopen by name, enumerate
            // untrusted additions or fall back to recursive directory deletion.
            IOException? cleanup = null;
            for (int i = created.Count - 1; i >= 0; i--)
            {
                const int fileDispositionInfo = 4;
                byte delete = 1;
                if (!SetFileInformationByHandle(created[i], fileDispositionInfo, ref delete, 1))
                    cleanup ??= NativeFailure();
                created[i].Dispose();
            }
            if (cleanup != null)
                throw new AggregateException("Rollback incomplete. Quarantine this folder.", transfer, cleanup);
            throw;
        }
        finally
        {
            foreach (var handle in created) handle.Dispose();
        }
    }

    private static (string Parent, string Name) Split(string path)
    {
        int index = path.LastIndexOf('\\');
        return index < 0 ? ("", path) : (path[..index], path[(index + 1)..]);
    }

    private static void Validate(string newFolder, RdpClipboardTreeEntry[] entries)
    {
        CheckComponent(newFolder);
        var directories = new HashSet<string>(StringComparer.Ordinal) { "" };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = uint.MaxValue;
        foreach (var entry in entries)
        {
            string path = entry.RelativePath;
            var (parent, name) = Split(path);
            CheckComponent(name);
            if (path.Length > 259 || path.StartsWith('\\') || path.Count(c => c == '\\') >= 16 ||
                !directories.Contains(parent) || !names.Add(path.Normalize(NormalizationForm.FormC)))
                throw new InvalidDataException("Invalid hierarchy.");
            if (entry.File is { } file)
            {
                if (file.Name != name || file.Size < 0 || file.Size > remaining)
                    throw new InvalidDataException("Invalid file metadata.");
                remaining -= file.Size;
            }
            else directories.Add(path);
        }
    }

    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    private static void CheckComponent(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ||
                c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
            throw new InvalidDataException("Invalid name.");
        // Reject unpaired surrogates. Never let replacement characters alias another name.
        try { _ = Utf16.GetByteCount(name); }
        catch (EncoderFallbackException) { throw new InvalidDataException("Invalid UTF-16 name."); }
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && (char.IsDigit(stem[3]) || "¹²³".Contains(stem[3]))))
            throw new InvalidDataException("Reserved name.");
    }

    private const uint Synchronize = 0x100000, ReadAttributes = 0x80, Traverse = 0x20;
    private const uint DirectoryAccess = Synchronize | ReadAttributes | Traverse;

    internal sealed class RelativeOpenException(int status)
        : IOException($"Directory-relative open failed (NTSTATUS 0x{status:X8}).")
    {
        internal uint Status { get; } = unchecked((uint)status);
    }

    internal sealed class ReparsePointException() : IOException("Unexpected reparse point.");

    private static SafeFileHandle OpenComponent(SafeFileHandle parent, string name, bool directory, bool create)
    {
        CheckComponent(name);
        const uint caseInsensitive = 0x40, dontReparse = 0x1000;
        const uint directoryFile = 1, nonDirectoryFile = 0x40, synchronous = 0x20, openReparsePoint = 0x200000;
        const uint delete = 0x10000, genericWrite = 0x40000000, fileOpen = 1, fileCreate = 2;
        bool held = false;
        GCHandle text = default, descriptor = default;
        try
        {
            parent.DangerousAddRef(ref held);
            CheckDirectory(parent);
            text = GCHandle.Alloc(name, GCHandleType.Pinned);
            var bytes = checked((ushort)(name.Length * 2));
            descriptor = GCHandle.Alloc(new UnicodeString(bytes, bytes, text.AddrOfPinnedObject()), GCHandleType.Pinned);
            var attributes = new ObjectAttributes(Marshal.SizeOf<ObjectAttributes>(), parent.DangerousGetHandle(),
                descriptor.AddrOfPinnedObject(), caseInsensitive | dontReparse, 0, 0);
            uint access = directory ? DirectoryAccess : Synchronize | ReadAttributes | genericWrite;
            int status = NtCreateFile(out var result, access | (create ? delete : 0), in attributes,
                out _, 0, 0, create ? FileShare.None : FileShare.Read, create ? fileCreate : fileOpen,
                synchronous | openReparsePoint | (directory ? directoryFile : nonDirectoryFile), 0, 0);
            if (status != 0) throw new RelativeOpenException(status);
            return new SafeFileHandle(result, ownsHandle: true);
        }
        finally
        {
            if (descriptor.IsAllocated) descriptor.Free();
            if (text.IsAllocated) text.Free();
            if (held) parent.DangerousRelease();
        }
    }

    private static void CheckDirectory(SafeFileHandle directory)
    {
        const int fileAttributeTagInfo = 9;
        if (!GetFileInformationByHandleEx(directory, fileAttributeTagInfo, out var tag, Marshal.SizeOf<AttributeTag>()))
            throw NativeFailure();
        if ((tag.Attributes & FileAttributes.ReparsePoint) != 0) throw new ReparsePointException();
        if ((tag.Attributes & FileAttributes.Directory) == 0)
            throw new IOException("Expected a directory without a reparse point.");
    }

    private static IOException NativeFailure() =>
        new("Windows file operation failed.", new Win32Exception(Marshal.GetLastPInvokeError()));

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct UnicodeString(ushort Length, ushort MaximumLength, nint Buffer);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ObjectAttributes(int Length, nint Root, nint Name, uint Flags, nint Security, nint Qos);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct IoStatusBlock(nint Status, nuint Information);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct AttributeTag(FileAttributes Attributes, uint Tag);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out nint handle, uint access, in ObjectAttributes attributes,
        out IoStatusBlock status, nint allocationSize, uint fileAttributes, FileShare share, uint disposition,
        uint options, nint eaBuffer, uint eaLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, nint volumeName, int volumeChars,
        nint serial, nint componentLength, nint flags, [Out] char[] fileSystem, int fileSystemChars);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string volumeRoot);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, int length, int flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out AttributeTag info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref byte info, int size);
}
