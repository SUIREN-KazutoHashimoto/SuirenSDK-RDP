using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SuirenSDK.RDP;

public sealed record RdpLocalMonitor(string Name, RdpMonitor Layout)
{
    public override string ToString() => nameof(RdpLocalMonitor);
}

public static class RdpDisplays
{
    public static IReadOnlyList<RdpLocalMonitor> Enumerate()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var result = new List<RdpLocalMonitor>();
        int error = 0;
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            bool Visit(nint monitor,nint dc,nint rect,nint state)
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfoW(monitor,ref info))
                {
                    error = Marshal.GetLastPInvokeError();
                    return false;
                }
                int scale = GetDpiForMonitor(monitor,0,out var dpi,out _) == 0
                    ? Math.Clamp((int)Math.Round(dpi * 100.0/96),100,500) : 100;
                var mode = new DeviceMode { Size = 220 };
                int angle = EnumDisplaySettingsW(info.Name,-1,ref mode) && mode.Orientation is >= 0 and < 4
                    ? mode.Orientation * 90 : 0;
                result.Add(new(info.Name,new(info.Left,info.Top,info.Right-info.Left,info.Bottom-info.Top,
                    (info.Flags & 1) != 0,scale,scale >= 175 ? 180 : scale >= 125 ? 140 : 100,angle)));
                return true;
            }
            if (!EnumDisplayMonitors(0,0,Visit,0))
                throw new Win32Exception(error != 0 ? error : Marshal.GetLastPInvokeError());
        }
        finally { if (old != 0) SetThreadDpiAwarenessContext(old); }
        return result.OrderByDescending(m=>m.Layout.Primary).ThenBy(m=>m.Name,StringComparer.Ordinal).ToArray();
    }

    public static async IAsyncEnumerable<IReadOnlyList<RdpLocalMonitor>> WatchAsync(TimeSpan interval,
        [EnumeratorCancellation] CancellationToken token=default)
    {
        if (interval < TimeSpan.FromMilliseconds(250) || interval > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(interval));
        RdpLocalMonitor[]? last = null;
        using var timer = new PeriodicTimer(interval);
        do
        {
            token.ThrowIfCancellationRequested();
            var current = Enumerate();
            if (last != null && last.SequenceEqual(current)) continue;
            last = current.ToArray();
            yield return current;
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    public static IReadOnlyList<RdpMonitor> Select(params RdpLocalMonitor[] monitors)
    {
        if (monitors is not { Length: >= 1 and <= 16 } || monitors.Any(m=>m?.Layout==null) ||
            monitors.Select(m=>m.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=monitors.Length)
            throw new ArgumentException("Select distinct monitors.");
        var origin = monitors[0].Layout;
        var list = monitors.Select((m,i)=>m.Layout with
        {
            Primary=i==0,Left=checked(m.Layout.Left-origin.Left),Top=checked(m.Layout.Top-origin.Top)
        }).ToArray();
        MonitorLayout.Validate(list,true);
        return Array.AsReadOnly(list);
    }

    public static void CopyMonitor(RdpDesktopBuffer desktop, IReadOnlyList<RdpMonitorBounds> layout, int index,
        Span<byte> destination, int stride)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        ArgumentNullException.ThrowIfNull(layout);
        if ((uint)index>=layout.Count || layout.Count>16) throw new ArgumentOutOfRangeException(nameof(index));
        var items = layout.Select(m=>new RdpMonitor(m.Left,m.Top,m.Width,m.Height,m.Primary)).ToArray();
        if (MonitorLayout.Validate(items,false)!=(desktop.Width,desktop.Height)) throw new ArgumentException("Stale layout.");
        var selected = items[index];
        desktop.CopyRegionTo(new(selected.Left-items.Min(m=>m.Left), selected.Top-items.Min(m=>m.Top),
            selected.Width,selected.Height),destination,stride);
    }

    private delegate bool Visitor(nint monitor,nint dc,nint rect,nint data);
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size,Left,Top,Right,Bottom,WorkLeft,WorkTop,WorkRight,WorkBottom,Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string Name;
    }
    [StructLayout(LayoutKind.Explicit,Size=220)]
    private struct DeviceMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(84)] public int Orientation;
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("user32.dll",SetLastError=true)]
    private static extern bool EnumDisplayMonitors(nint dc,nint clip,Visitor callback,nint state);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("user32.dll",ExactSpelling=true,SetLastError=true)]
    private static extern bool GetMonitorInfoW(nint monitor,ref MonitorInfo info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern bool EnumDisplaySettingsW(string name,int mode,ref DeviceMode data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor,int kind,out uint x,out uint y);
}
