using System.Runtime.InteropServices;

namespace SuirenSDK.RDP;

public enum RdpGpuBackend { Unavailable, Direct3D11, Warp, Direct3D11On12 }

/// <summary>Single-threaded BGRA upload surface. Borrowed COM pointers may be used only
/// during the synchronous callback. The callback must not release them or dispose the surface.</summary>
public sealed class RdpGpuSurface : IDisposable
{
    private nint device, context, texture;
    private int width, height;
    private bool disposed, busy;
    public RdpGpuBackend Backend { get; private set; }
    private RdpGpuSurface() { }

    public static RdpGpuSurface Create(bool softwareOnly = false)
    {
        var result = new RdpGpuSurface();
        if (!OperatingSystem.IsWindows()) return result;
        try
        {
            if (!softwareOnly && result.Open(1)) result.Backend = RdpGpuBackend.Direct3D11;
            else if (result.Open(5)) result.Backend = RdpGpuBackend.Warp;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { result.Reset(); }
        return result;
    }

    /// <summary>Supply valid borrowed ID3D12Device and DIRECT ID3D12CommandQueue pointers
    /// from the same device. Synchronization with native D3D12 work belongs to the caller.</summary>
    public static RdpGpuSurface CreateOn12(nint device12, nint directQueue)
    {
        if (device12 == 0 || directQueue == 0) throw new ArgumentException("A device and queue are required.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var result = new RdpGpuSurface();
        if (D3D11On12CreateDevice(device12,32,0,0,ref directQueue,1,0,out result.device,out result.context,out _) < 0)
            result.Reset();
        else result.Backend = RdpGpuBackend.Direct3D11On12;
        return result;
    }

    private bool Open(int driver)
    {
        if (D3D11CreateDevice(0,driver,0,32,0,0,7,out device,out _,out context) >= 0) return true;
        Reset();
        return false;
    }

    public bool TryPresent(RdpDesktopBuffer desktop, RdpRegion dirty, Action<nint,nint> render)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        ArgumentNullException.ThrowIfNull(render);
        ObjectDisposedException.ThrowIf(disposed,this);
        if (busy) throw new InvalidOperationException("Nested GPU presentation.");
        int w = desktop.Width, h = desktop.Height;
        if (dirty.X < 0 || dirty.Y < 0 || dirty.Width < 0 || dirty.Height < 0 ||
            dirty.Width > w-dirty.X || dirty.Height > h-dirty.Y) throw new ArgumentOutOfRangeException(nameof(dirty));
        var pixels = desktop.Bgra32;
        if (device == 0) return false;
        busy = true;
        try
        {
            if (texture == 0 || w != width || h != height)
            {
                Release(ref texture);
                var desc = new Description { Width=w,Height=h,Mips=1,Layers=1,Format=87,Count=1,Bind=8 };
                if (Call<CreateTexture>(device,5)(device,ref desc,0,out texture) < 0) { Reset(); return false; }
                width = w; height = h;
                dirty = new(0,0,w,h);
            }
            if (!dirty.IsEmpty)
            {
                if (!MemoryMarshal.TryGetArray(pixels,out var data)) throw new InvalidOperationException();
                var box = new Box { X=dirty.X,Y=dirty.Y,Right=dirty.X+dirty.Width,Bottom=dirty.Y+dirty.Height,Back=1 };
                var pin = GCHandle.Alloc(data.Array!,GCHandleType.Pinned);
                try
                {
                    nint source = pin.AddrOfPinnedObject()+data.Offset+dirty.Y*desktop.Stride+dirty.X*4;
                    Call<Update>(context,48)(context,texture,0,ref box,source,desktop.Stride,0);
                }
                finally { pin.Free(); }
            }
            if (Call<DeviceStatus>(device,39)(device) < 0) { Reset(); return false; }
            render(device,texture);
            if (Backend == RdpGpuBackend.Direct3D11On12) Call<Flush>(context,111)(context);
            return true;
        }
        finally { busy = false; }
    }

    public void Dispose()
    {
        if (busy) throw new InvalidOperationException("Presentation in progress.");
        disposed = true;
        Reset();
        GC.SuppressFinalize(this);
    }
    ~RdpGpuSurface() => Reset();

    private void Reset()
    {
        Release(ref texture); Release(ref context); Release(ref device);
        Backend = RdpGpuBackend.Unavailable;
    }
    private static void Release(ref nint p) { if (p != 0) Marshal.Release(Interlocked.Exchange(ref p,0)); }
    private static T Call<T>(nint p, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(p),slot*IntPtr.Size));

    [StructLayout(LayoutKind.Sequential)]
    private struct Description { public int Width,Height,Mips,Layers,Format,Count,Quality,Usage,Bind,Cpu,Misc; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Box { public int X,Y,Front,Right,Bottom,Back; }
    private delegate int CreateTexture(nint self,ref Description desc,nint data,out nint texture);
    private delegate void Update(nint self,nint resource,int index,ref Box bounds,nint data,int pitch,int depth);
    private delegate int DeviceStatus(nint self);
    private delegate void Flush(nint self);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("d3d11.dll", ExactSpelling=true)]
    private static extern int D3D11CreateDevice(nint adapter,int driver,nint module,int flags,nint levels,
        int count,int sdk,out nint device,out int selected,out nint context);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32),DllImport("d3d11.dll", ExactSpelling=true)]
    private static extern int D3D11On12CreateDevice(nint device12,int flags,nint levels,int count,ref nint queue,
        int queues,int mask,out nint device,out nint context,out int selected);
}
