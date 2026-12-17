namespace SuirenSDK.RDP;

/// <summary>One pointer per desktop. Recreate or reset on a desktop size change.</summary>
public sealed class RdpPointerTracker
{
    private double x,y,vertical,horizontal;
    public RdpPointerPosition Position => new((int)Math.Round(x),(int)Math.Round(y));

    public RdpPointerPosition Move(double deltaX,double deltaY,RdpSessionInfo desktop)
    {
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY) || !MonitorLayout.Fits(desktop.Width,desktop.Height))
            throw new ArgumentOutOfRangeException(nameof(deltaX));
        x = Math.Clamp(x+deltaX,0,desktop.Width-1);
        y = Math.Clamp(y+deltaY,0,desktop.Height-1);
        return Position;
    }

    public void Reset(RdpPointerPosition position,RdpSessionInfo desktop)
    {
        if ((uint)position.X >= desktop.Width || (uint)position.Y >= desktop.Height)
            throw new ArgumentOutOfRangeException(nameof(position));
        x=position.X; y=position.Y; horizontal=vertical=0;
    }

    /// <summary>Accumulate fractions of Windows wheel units (120 units per notch) per axis.
    /// Send only a nonzero result with SendScrollAsync.</summary>
    public short AccumulateScroll(double units,bool horizontalAxis=false)
    {
        ref double remainder = ref (horizontalAxis ? ref horizontal : ref vertical);
        if (!double.IsFinite(units) || Math.Abs(units)>32767) throw new ArgumentOutOfRangeException(nameof(units));
        double sum = remainder+units;
        short step = (short)Math.Truncate(sum);
        remainder = sum-step;
        return step;
    }
}

public sealed partial class RdpSession
{
    public bool ViewOnly => options.ViewOnly;
    private void CheckScan(byte code,bool extended)
    {
        if (options.BlockWindowsKeys && extended && code is 0x5b or 0x5c)
            throw new InvalidOperationException("Windows key forwarding disabled.");
    }
}
