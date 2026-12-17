using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SuirenSDK.RDP;

// Keep the transform, D3D device and MF lifecycle on one MTA thread. No COM
// apartment changes on the caller's GUI thread. Only one frame is outstanding.
internal sealed class MediaFoundationAvc : IAvcDecoder
{
    private readonly BlockingCollection<Action> queue = new(1);
    private readonly Thread worker;
    private Transform? transform;
    private readonly int width, height;
    private bool first = true, disposed;

    internal static bool Available()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var probe = new MediaFoundationAvc(64, 64, false);
            return true;
        }
        catch (RdpUnsupportedException) { return false; }
    }

    internal MediaFoundationAvc(int width, int height, bool preferHardware = true)
    {
        if (!OperatingSystem.IsWindows() || width is < 16 or > 4096 || height is < 16 or > 4096 ||
            (width | height) % 16 != 0 || width * height > 4096 * 2304) throw Unsupported();
        this.width = width;
        this.height = height;
        worker = new Thread(() =>
        {
            foreach (var work in queue.GetConsumingEnumerable()) work();
        }) { IsBackground = true, Name = "RDP AVC decoder" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        try { Invoke(() => { Open(preferHardware); return true; }); }
        catch { Dispose(); throw; }
    }

    private void Open(bool hardware)
    {
        transform = new(width, height);
        try { transform.Open(hardware); }
        catch (Exception e) when (hardware && NativeFailure(e))
        {
            transform.Dispose();
            Open(false);
        }
    }

    public byte[] Decode(ReadOnlyMemory<byte> picture)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        AvcStream.Validate(picture.Span, width, height, first);
        var result = Invoke(() =>
        {
            try { return transform!.Decode(picture); }
            catch (Exception e) when (first && transform!.Hardware && NativeFailure(e))
            {
                // Only replay the initial intra picture. The CPU cannot resume
                // a predictive stream without the GPU's reference pictures.
                transform!.Dispose();
                Open(false);
                return transform!.Decode(picture);
            }
        });
        first = false;
        return result;
    }

    private static bool NativeFailure(Exception e) => e is COMException or EntryPointNotFoundException
        or DllNotFoundException or BadImageFormatException or RdpUnsupportedException;
    private static RdpUnsupportedException Unsupported() => new("Windows AVC decoder unavailable or unsupported stream.");

    private T Invoke<T>(Func<T> action)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Add(() =>
        {
            try { done.SetResult(action()); }
            catch (Exception e) { done.SetException(NativeFailure(e) ? Unsupported() : e); }
        });
        return done.Task.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { Invoke(() => { transform?.Dispose(); return true; }); }
        finally
        {
            queue.CompleteAdding();
            worker.Join();
            queue.Dispose();
        }
    }

    // ABI definitions for the synchronous Microsoft H.264 Decoder MFT.
    // Each obtained pointer owns one reference, except the caller-provided
    // sample returned unchanged by ProcessOutput.
    private sealed class Transform(int width, int height) : IDisposable
    {
        private nint decoder, manager, device;
        private bool started, initialized;
        private long time;
        private int bufferSize, alignment;
        private bool provides;
        internal bool Hardware => manager != 0;

        private static readonly Guid SizeKey = new("1652C33D-D6B2-4012-B834-72030849A37D");
        private static readonly Guid Subtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
        private static readonly Guid Nv12 = new("3231564E-0000-0010-8000-00AA00389B71");
        private long Size => ((long)width << 32) | (uint)height;
        private int Length => width * height * 3 / 2;

        internal void Open(bool hardware)
        {
            Check(CoInitializeEx(0, 0));
            initialized = true;
            Check(MFStartup(0x20070, 0));
            started = true;
            Check(CoCreateInstance(new("62CE7E72-4C71-4D20-B15D-452831A87D9D"), 0, 1,
                new("BF94C121-5B05-4E6F-8000-BA598961414D"), out decoder));
            Check(Call<PointerOut>(decoder, 8)(decoder, out var attributes));
            try
            {
                Check(Call<SetInt>(attributes, 21)(attributes, new("9C27891A-ED7A-40E1-88E8-B22727A024EE"), 1));
                if (hardware)
                {
                    Check(Call<GetInt>(attributes, 7)(attributes, new("206B4FC8-FCF9-4C51-AFE3-9764369E33A0"), out var aware));
                    if (aware == 0) throw Unsupported();
                    Check(D3D11CreateDevice(0, 1, 0, 0x820, 0, 0, 7, out device, out _, 0));
                    var mt = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0");
                    Check(Marshal.QueryInterface(device, in mt, out var multithread));
                    try { _ = Call<Protect>(multithread, 5)(multithread, 1); }
                    finally { Release(ref multithread); }
                    Check(MFCreateDXGIDeviceManager(out uint token, out manager));
                    Check(Call<ResetDevice>(manager, 7)(manager, device, token));
                    Message(2, manager);
                }
            }
            finally { Release(ref attributes); }

            Check(MFCreateMediaType(out var type));
            try
            {
                var set = Call<SetGuid>(type, 24);
                Check(set(type, new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F"), new("73646976-0000-0010-8000-00AA00389B71")));
                Check(set(type, Subtype, new("34363248-0000-0010-8000-00AA00389B71")));
                Check(Call<SetLong>(type, 22)(type, SizeKey, Size));
                Check(Call<SetLong>(type, 22)(type, new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0"), (30L << 32) | 1));
                Check(Call<SetInt>(type, 21)(type, new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD"), 2));
                Check(Call<SetType>(decoder, 15)(decoder, 0, type, 0));
            }
            finally { Release(ref type); }
            ChooseOutput();
            Message(0x10000000, 0);
            Message(0x10000003, 0);
        }

        private void Message(uint message, nint parameter) =>
            Check(Call<ProcessMessage>(decoder, 23)(decoder, message, parameter));

        private void ChooseOutput()
        {
            for (int i = 0; i < 32; i++)
            {
                Check(Call<GetTypeAt>(decoder, 14)(decoder, 0, i, out var type));
                try
                {
                    Check(Call<GetGuid>(type, 10)(type, Subtype, out var subtype));
                    if (subtype != Nv12) continue;
                    Check(Call<GetLong>(type, 8)(type, SizeKey, out var size));
                    if (size != Size) throw Unsupported();
                    Check(Call<SetType>(decoder, 16)(decoder, 0, type, 0));
                    Check(Call<StreamInfo>(decoder, 7)(decoder, 0, out var info));
                    provides = (info.Flags & 0x100) != 0;
                    if (info.Size < 0 || info.Size > Length * 2 || info.Alignment is < 0 or > 65536) throw Unsupported();
                    bufferSize = Math.Max(Length, info.Size);
                    alignment = info.Alignment;
                    return;
                }
                finally { Release(ref type); }
            }
            throw Unsupported();
        }

        internal byte[] Decode(ReadOnlyMemory<byte> picture)
        {
            nint input = Sample(picture.Length, 0, picture);
            try
            {
                Check(Call<TimeValue>(input, 36)(input, time));
                Check(Call<TimeValue>(input, 38)(input, 333333));
                Check(Call<SetType>(decoder, 24)(decoder, 0, input, 0));
                time += 333333;
            }
            finally { Release(ref input); }
            for (int i = 0; i < 3; i++)
            {
                nint sample = provides ? 0 : Sample(bufferSize, alignment, default);
                var output = new Output { Sample = sample };
                try
                {
                    int hr = Call<ProcessOutput>(decoder, 25)(decoder, 0, 1, ref output, out _);
                    if (hr == unchecked((int)0xC00D6D61)) { ChooseOutput(); continue; }
                    Check(hr);
                    if (output.Sample == 0 || output.Status != 0) throw Unsupported();
                    Check(Call<PointerOut>(output.Sample, 41)(output.Sample, out var buffer));
                    try { return ReadBuffer(buffer); }
                    finally { Release(ref buffer); }
                }
                finally
                {
                    Release(ref output.Events);
                    if (sample != output.Sample) Release(ref output.Sample);
                    Release(ref sample);
                }
            }
            throw Unsupported();
        }

        private byte[] ReadBuffer(nint buffer)
        {
            var result = new byte[Length];
            var iid = new Guid("7DC9D5F9-9ED9-44EC-9BBF-0600BB589FBB");
            if (Marshal.QueryInterface(buffer, in iid, out var plane) >= 0)
            {
                try
                {
                    Check(Call<GetLength>(plane, 7)(plane, out int length));
                    if (length != Length) throw Unsupported();
                    Check(Call<CopyTo>(plane, 8)(plane, result, Length));
                }
                finally { Release(ref plane); }
            }
            else
            {
                Check(Call<BufferLock>(buffer, 3)(buffer, out var ptr, out int capacity, out int count));
                try
                {
                    if (count != Length || capacity < count || ptr == 0) throw Unsupported();
                    Marshal.Copy(ptr, result, 0, count);
                }
                finally { Check(Call<Simple>(buffer, 4)(buffer)); }
            }
            return result;
        }

        private static nint Sample(int length, int alignment, ReadOnlyMemory<byte> data)
        {
            Check(MFCreateSample(out var sample));
            try
            {
                int mask = alignment <= 1 ? 0 : (alignment & (alignment - 1)) == 0 ? alignment - 1 : alignment;
                if ((mask & (mask + 1)) != 0) throw Unsupported();
                Check(MFCreateAlignedMemoryBuffer(length, mask, out var buffer));
                try
                {
                    if (!data.IsEmpty)
                    {
                        Check(Call<BufferLock>(buffer, 3)(buffer, out var ptr, out int capacity, out _));
                        try
                        {
                            if (capacity < length || ptr == 0 || !MemoryMarshal.TryGetArray(data, out var segment)) throw Unsupported();
                            Marshal.Copy(segment.Array!, segment.Offset, ptr, length);
                        }
                        finally { Check(Call<Simple>(buffer, 4)(buffer)); }
                        Check(Call<SetLength>(buffer, 6)(buffer, length));
                    }
                    Check(Call<AddBuffer>(sample, 42)(sample, buffer));
                    return sample;
                }
                finally { Release(ref buffer); }
            }
            catch { Release(ref sample); throw; }
        }

        public void Dispose()
        {
            Release(ref decoder);
            Release(ref manager);
            Release(ref device);
            if (started) { MFShutdown(); started = false; }
            if (initialized) { CoUninitialize(); initialized = false; }
        }

        private static void Release(ref nint value)
        {
            if (value != 0) { Marshal.Release(value); value = 0; }
        }
        private static void Check(int hr)
        {
            if (hr < 0) throw new COMException("Media Foundation AVC operation failed.", hr);
        }
        private static T Call<T>(nint instance, int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

        [StructLayout(LayoutKind.Sequential)]
        private struct Output { internal int Id; internal nint Sample; internal int Status; internal nint Events; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Info { internal int Flags, Size, Alignment; }
        private delegate int PointerOut(nint self, out nint value);
        private delegate int GetInt(nint self, in Guid key, out int value);
        private delegate int GetLong(nint self, in Guid key, out long value);
        private delegate int GetGuid(nint self, in Guid key, out Guid value);
        private delegate int SetInt(nint self, in Guid key, int value);
        private delegate int SetLong(nint self, in Guid key, long value);
        private delegate int SetGuid(nint self, in Guid key, in Guid value);
        private delegate int Protect(nint self, int enabled);
        private delegate int ResetDevice(nint self, nint device, uint token);
        private delegate int SetType(nint self, int id, nint type, int flags);
        private delegate int GetTypeAt(nint self, int id, int index, out nint type);
        private delegate int TimeValue(nint self, long value);
        private delegate int GetLength(nint self, out int length);
        private delegate int SetLength(nint self, int length);
        private delegate int AddBuffer(nint self, nint buffer);
        private delegate int BufferLock(nint self, out nint data, out int capacity, out int length);
        private delegate int Simple(nint self);
        private delegate int StreamInfo(nint self, int id, out Info info);
        private delegate int ProcessOutput(nint self, int flags, int count, ref Output buffer, out int status);
        private delegate int ProcessMessage(nint self, uint message, nint parameter);
        private delegate int CopyTo(nint self, [Out] byte[] target, int length);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoInitializeEx(nint reserved, int flags);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("ole32.dll", ExactSpelling = true)]
        private static extern void CoUninitialize();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoCreateInstance(in Guid clsid, nint outer, int context, in Guid iid, out nint instance);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFStartup(int version, int flags);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFShutdown();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateSample(out nint sample);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMediaType(out nint type);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateAlignedMemoryBuffer(int size, int mask, out nint buffer);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateDXGIDeviceManager(out uint token, out nint manager);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("d3d11.dll", ExactSpelling = true)]
        private static extern int D3D11CreateDevice(nint adapter, int driver, nint software, int flags,
            nint levels, int count, int version, out nint device, out int level, nint context);
    }
}
