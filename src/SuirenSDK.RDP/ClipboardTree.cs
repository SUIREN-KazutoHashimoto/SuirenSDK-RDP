using System.Text;

namespace SuirenSDK.RDP;

/// <summary>A virtual name and optional bytes selected by the application. No local path is opened.</summary>
public sealed class RdpClipboardTreeUpload
{
    public string RelativePath { get; }
    public bool IsDirectory { get; }
    public ReadOnlyMemory<byte> Content { get; }

    private RdpClipboardTreeUpload(string relativePath, bool directory, ReadOnlyMemory<byte> content)
    {
        RelativePath = relativePath ?? throw new ArgumentNullException(nameof(relativePath));
        IsDirectory = directory;
        Content = content;
    }

    public static RdpClipboardTreeUpload Directory(string relativePath) => new(relativePath, true, default);
    public static RdpClipboardTreeUpload File(string relativePath, ReadOnlyMemory<byte> content) =>
        new(relativePath, false, content);
}

/// <summary>Untrusted display metadata. Never combine RelativePath with a local filesystem path.</summary>
public sealed class RdpClipboardTreeEntry
{
    public string RelativePath { get; }
    public bool IsDirectory => File is null;
    /// <summary>Null for directories. Pass this exact handle to the range or download APIs.</summary>
    public RdpClipboardFile? File { get; }

    internal RdpClipboardTreeEntry(string relativePath, RdpClipboardFile? file)
    {
        RelativePath = relativePath;
        File = file;
    }
}

/// <summary>Validated metadata in descriptor order. A failed response exposes no entries.</summary>
public sealed record RdpClipboardTreeList : RdpEvent
{
    public bool Success { get; }
    public IReadOnlyList<RdpClipboardTreeEntry> Entries { get; }
    public string? FailureCode { get; internal init; }
    public override string ToString() => nameof(RdpClipboardTreeList);

    internal RdpClipboardTreeList(bool success, IReadOnlyList<RdpClipboardTreeEntry> entries)
    {
        Success = success;
        Entries = entries;
    }
}

public sealed partial class RdpSession
{
    /// <summary>After approval, offer explicit directories and a copy of the selected file bytes.
    /// Use backslash-separated names, each parent before its children. Keep buffers stable until return.
    /// Withdraw with ClearClipboardOfferAsync.</summary>
    public ValueTask OfferClipboardTreeAsync(IReadOnlyList<RdpClipboardTreeUpload> entries,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        int count = entries.Count;
        if (count is < 1 or > RdpClipboardPolicy.MaxEntries) throw new ArgumentOutOfRangeException(nameof(entries));
        var batch = new RdpClipboardTreeUpload[count];
        for (int i = 0; i < count; i++) batch[i] = entries[i];
        return SendPreparedClipboardAsync(() => clipboard.PrepareTree(batch, token), token, deferPreparation: true);
    }

    /// <summary>Request only the current FileGroupDescriptorW as a tree. Await RdpClipboardTreeList
    /// in the existing event loop and obtain user approval before requesting any file bytes.</summary>
    public ValueTask RequestClipboardTreeAsync(CancellationToken token = default) =>
        SendChannelMessageAsync("cliprdr", clipboard.RequestTree, token);
}

internal sealed partial class TextClipboard
{
    private const uint FileContentsId = 0xc004;
    private bool requestingTree;

    // Keep original spelling for display and lindex. Reject aliases instead of normalizing on disk.
    private sealed class TreeValidation(RdpClipboardPolicy.FileBudget budget)
    {
        private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> directories = new(StringComparer.Ordinal);

        internal string? Add(string path, bool directory, long bytes, out string leaf)
        {
            leaf = "";
            if (path.Length is 0 or > 259) return "FileName";
            string normalized;
            try
            {
                _ = Utf16.GetByteCount(path);
                normalized = path.Normalize(NormalizationForm.FormC);
            }
            catch (ArgumentException) { return "FileName"; }

            string[] parts = path.Split('\\');
            if (parts.Length > 16 || !SafeComponent(parts[^1])) return "FileName";
            // An exact parent already passed every segment check, including its own parent.
            if (parts.Length > 1 && !directories.Contains(path[..path.LastIndexOf('\\')])) return "FileName";
            if (!names.Add(normalized)) return "FileName";
            leaf = parts[^1];
            if (directory) directories.Add(path);
            else if (!budget.TryInclude(leaf, bytes)) return "FilePolicy";
            return null;
        }

        private static bool SafeComponent(string name)
        {
            if (!SafeName(name) || name.Any(c => c is >= '\u2066' and <= '\u2069')) return false;
            string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            return stem is not ("CONIN$" or "CONOUT$" or "CLOCK$") &&
                !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is '¹' or '²' or '³');
        }
    }

    internal byte[] OfferTree(RdpClipboardTreeUpload[] batch) => PrepareTree(batch, default)();

    internal Func<byte[]> PrepareTree(RdpClipboardTreeUpload[] batch, CancellationToken token)
    {
        EnsureOffer();
        if (!streamFiles || !CanSend(RdpClipboardKinds.Files)) throw new RdpException(RdpError.Unsupported);
        if (batch.Length is < 1 or > RdpClipboardPolicy.MaxEntries) throw new ArgumentOutOfRangeException(nameof(batch));
        var tree = new TreeValidation(new(options.ClipboardPolicy, sending: true, tree: true, buffered: true));
        foreach (var item in batch)
        {
            if (item is null || tree.Add(item.RelativePath, item.IsDirectory, item.Content.Length, out _) != null)
                throw new ArgumentException("Invalid, duplicate or disallowed tree entry.", nameof(batch));
        }
        return PrepareBuffers(batch, tree: true, token);
    }

    internal byte[] RequestTree()
    {
        var request = RequestData(null);
        requestingTree = true;
        return request;
    }
}
