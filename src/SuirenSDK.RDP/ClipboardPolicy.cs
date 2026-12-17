namespace SuirenSDK.RDP;

[Flags]
public enum RdpClipboardKinds { None=0, Text=1, Image=2, Html=4, RichText=8, Files=16, All=31 }

public sealed record RdpClipboardPolicy
{
    public RdpClipboardKinds Send { get; init; } = RdpClipboardKinds.All;
    public RdpClipboardKinds Receive { get; init; } = RdpClipboardKinds.All;
    public long MaximumFileBytes { get; init; } = uint.MaxValue;
    /// <summary>Semicolon-separated extensions, including the dot. Null allows all valid extensions.</summary>
    public string? FileExtensions { get; init; }
    public override string ToString() => nameof(RdpClipboardPolicy);
    internal void Validate()
    {
        if (((Send | Receive) & ~RdpClipboardKinds.All)!=0 || MaximumFileBytes is < 0 or > uint.MaxValue ||
            FileExtensions is { } s && (s.Length>512 || s.Split(';').Any(e=>e.Length<2 || e[0]!='.' ||
                e.Skip(1).Any(c=>!char.IsAsciiLetterOrDigit(c)))))
            throw new ArgumentException("Invalid clipboard policy.");
    }
    internal bool Allows(string name,long size) =>
        size <= MaximumFileBytes && (FileExtensions==null ||
        FileExtensions.Split(';').Contains(Path.GetExtension(name),StringComparer.OrdinalIgnoreCase));
}

internal sealed partial class TextClipboard
{
    private bool CanSend(RdpClipboardKinds kind) => (options.ClipboardPolicy.Send & kind)==kind;
    private bool CanReceive(RdpClipboardKinds kind) => (options.ClipboardPolicy.Receive & kind)==kind;
}
