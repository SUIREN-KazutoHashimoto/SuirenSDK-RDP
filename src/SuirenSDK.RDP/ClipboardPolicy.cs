namespace SuirenSDK.RDP;

[Flags]
public enum RdpClipboardKinds { None=0, Text=1, Image=2, Html=4, RichText=8, Files=16, All=31 }

public sealed record RdpClipboardPolicy
{
    public RdpClipboardKinds Send { get; init; } = RdpClipboardKinds.All;
    public RdpClipboardKinds Receive { get; init; } = RdpClipboardKinds.All;
    /// <summary>Additional per-file limit in both directions. Zero allows empty files only.</summary>
    public long MaximumFileBytes { get; init; } = uint.MaxValue;
    /// <summary>Additional total limit for each tree in either direction. Zero allows empty contents only.</summary>
    public long MaximumTreeBytes { get; init; } = uint.MaxValue;

    internal const int DefaultDataBytes = 4 * 1024 * 1024;
    internal const int MaxPayloadBytes = 100 * 1024 * 1024;
    internal const int MaxBufferedBytes = 64 * 1024 * 1024;
    internal const int MaxChunkBytes = 1024 * 1024;
    internal const int MaxEntries = 128;
    internal const long MaxListBytes = MaxEntries * (long)uint.MaxValue;

    /// <summary>Send up to this many CF_UNICODETEXT bytes including the two-byte terminator (even sizes only), 2 through 100 MiB.</summary>
    public int MaximumSendTextBytes { get; init; } = 2 * (16384 + 1);
    /// <summary>Receive up to this many CF_UNICODETEXT bytes including the two-byte terminator (even sizes only), 2 through 100 MiB.</summary>
    public int MaximumReceiveTextBytes { get; init; } = 2 * (16384 + 1);
    /// <summary>Send up to this many HTML Format wire bytes, 1 through 100 MiB.</summary>
    public int MaximumSendHtmlBytes { get; init; } = DefaultDataBytes;
    /// <summary>Receive up to this many HTML Format wire bytes, 1 through 100 MiB.</summary>
    public int MaximumReceiveHtmlBytes { get; init; } = DefaultDataBytes;
    /// <summary>Send up to this many Rich Text Format wire bytes, 1 through 100 MiB.</summary>
    public int MaximumSendRichTextBytes { get; init; } = DefaultDataBytes;
    /// <summary>Receive up to this many Rich Text Format wire bytes, 1 through 100 MiB.</summary>
    public int MaximumReceiveRichTextBytes { get; init; } = DefaultDataBytes;
    /// <summary>CF_DIB payload bytes offered by the SDK, 12 through 100 MiB. Default 4 MiB.</summary>
    public int MaximumSendImageBytes { get; init; } = DefaultDataBytes;
    /// <summary>CF_DIB payload bytes requested by the SDK, 12 through 100 MiB. Default 4 MiB.</summary>
    public int MaximumReceiveImageBytes { get; init; } = DefaultDataBytes;
    /// <summary>Per offered file, 1 through 4 GiB minus one byte. Default 64 MiB. The total limit also applies.</summary>
    public long MaximumSendFileBytes { get; init; } = MaxBufferedBytes;
    /// <summary>Combined offered bytes, 1 through 4 GiB minus one byte. Default 16 MiB. Buffer APIs also cap copies at 64 MiB.</summary>
    public long MaximumSendTotalFileBytes { get; init; } = 16 * 1024 * 1024;
    /// <summary>Bytes per remote file, 1 through 4 GiB minus one byte. Huge files are not negotiated.</summary>
    public long MaximumReceiveFileBytes { get; init; } = uint.MaxValue;
    /// <summary>Combined bytes declared by one remote list. Default 128 times (4 GiB minus one byte).
    /// MaximumTreeBytes also applies to trees. This is not a cumulative network traffic quota.</summary>
    public long MaximumReceiveTotalFileBytes { get; init; } = MaxListBytes;

    /// <summary>Semicolon-separated extensions, including the dot. Null allows all valid extensions.</summary>
    public string? FileExtensions { get; init; }
    public override string ToString() => nameof(RdpClipboardPolicy);
    internal void Validate()
    {
        static void Range(long value, long minimum, long maximum, string name)
        {
            if (value < minimum || value > maximum)
                throw new ArgumentOutOfRangeException(name, $"Expected {minimum} to {maximum} bytes.");
        }
        Range(MaximumSendTextBytes, 2, MaxPayloadBytes, nameof(MaximumSendTextBytes));
        if ((MaximumSendTextBytes & 1) != 0) throw new ArgumentOutOfRangeException(nameof(MaximumSendTextBytes));
        Range(MaximumReceiveTextBytes, 2, MaxPayloadBytes, nameof(MaximumReceiveTextBytes));
        if ((MaximumReceiveTextBytes & 1) != 0) throw new ArgumentOutOfRangeException(nameof(MaximumReceiveTextBytes));
        Range(MaximumSendHtmlBytes, 1, MaxPayloadBytes, nameof(MaximumSendHtmlBytes));
        Range(MaximumReceiveHtmlBytes, 1, MaxPayloadBytes, nameof(MaximumReceiveHtmlBytes));
        Range(MaximumSendRichTextBytes, 1, MaxPayloadBytes, nameof(MaximumSendRichTextBytes));
        Range(MaximumReceiveRichTextBytes, 1, MaxPayloadBytes, nameof(MaximumReceiveRichTextBytes));
        Range(MaximumSendImageBytes, 12, MaxPayloadBytes, nameof(MaximumSendImageBytes));
        Range(MaximumReceiveImageBytes, 12, MaxPayloadBytes, nameof(MaximumReceiveImageBytes));
        Range(MaximumSendFileBytes, 1, uint.MaxValue, nameof(MaximumSendFileBytes));
        Range(MaximumSendTotalFileBytes, 1, uint.MaxValue, nameof(MaximumSendTotalFileBytes));
        Range(MaximumReceiveFileBytes, 1, uint.MaxValue, nameof(MaximumReceiveFileBytes));
        Range(MaximumReceiveTotalFileBytes, 1, MaxListBytes, nameof(MaximumReceiveTotalFileBytes));
        if (((Send | Receive) & ~RdpClipboardKinds.All)!=0 || MaximumFileBytes is < 0 or > uint.MaxValue ||
            MaximumTreeBytes is < 0 or > uint.MaxValue ||
            FileExtensions is { } s && (s.Length>512 || s.Split(';').Any(e=>e.Length<2 || e[0]!='.' ||
                e.Skip(1).Any(c=>!char.IsAsciiLetterOrDigit(c)))))
            throw new ArgumentException("Invalid clipboard policy.");
    }

    // One budget per descriptor list. Preserve the 5.0 flat receive limit (128 known uint sizes)
    // and the tighter aggregate limit of the tree API. Never add untrusted sizes before the check.
    internal sealed class FileBudget(RdpClipboardPolicy policy, bool sending, bool tree, bool buffered = false)
    {
        private readonly long single = Math.Min(policy.MaximumFileBytes,
            sending ? policy.MaximumSendFileBytes : policy.MaximumReceiveFileBytes);
        private long remaining = Math.Min(tree ? policy.MaximumTreeBytes : MaxListBytes,
            sending ? Math.Min(policy.MaximumSendTotalFileBytes, buffered ? MaxBufferedBytes : uint.MaxValue)
                    : policy.MaximumReceiveTotalFileBytes);

        internal bool TryInclude(string name, long size)
        {
            if (size < 0 || size > single || size > remaining ||
                (policy.FileExtensions is { } extensions &&
                 !extensions.Split(';').Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase)))
                return false;
            remaining -= size;
            return true;
        }
    }
}

internal sealed partial class TextClipboard
{
    private bool CanSend(RdpClipboardKinds kind) => (options.ClipboardPolicy.Send & kind)==kind;
    private bool CanReceive(RdpClipboardKinds kind) => (options.ClipboardPolicy.Receive & kind)==kind;
}
