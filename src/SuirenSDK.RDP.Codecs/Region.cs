namespace SuirenSDK.RDP;

/// <summary>Rectangle in desktop pixels. A zero-sized rectangle denotes a non-display event.</summary>
public readonly record struct RdpRegion(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width == 0 || Height == 0;
}

internal static class DecodeLimits
{
    internal const int MaxPixels = 2 * 3840 * 2160;
}
