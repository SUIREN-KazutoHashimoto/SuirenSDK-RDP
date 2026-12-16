using System.Runtime.InteropServices;
using SuirenSDK.RDP;

// Opt-in verification surface. Only the window's own messages supply input.
// A single pending read and one framebuffer bound memory even if painting is slow.
internal sealed class DesktopWindow(RdpSession session, StageOutput progress)
{
    private const string ClassName = "SuirenSdkRdpVerification";
    private readonly int width = session.Info.Width, height = session.Info.Height;
    private readonly byte[] pixels = new byte[session.Info.Width * session.Info.Height * 4];
    private readonly HashSet<(byte Code, bool Extended)> keys = [];
    private readonly HashSet<RdpPointerAction> buttons = [];
    private int pointerX, pointerY;
    private bool finished, first = true;
    private Exception? failure;
    private nint window;
    private CancellationToken stopping;

    internal void Run(CancellationToken token)
    {
        stopping = token;
        WindowProc callback = OnMessage;
        nint module = GetModuleHandleW(null);
        var cls = new WindowClass { Name = ClassName, Instance = module, Callback = Marshal.GetFunctionPointerForDelegate(callback),
            Cursor = LoadCursorW(0, 32512) };
        if (RegisterClassW(ref cls) == 0) throw new InvalidOperationException("Could not register verification window.");
        Task<RdpEvent>? read = null;
        try
        {
            const uint style = 0x00ca0000; // caption, system menu, minimize box, fixed size
            var bounds = new Rect { Right = width, Bottom = height };
            if (!AdjustWindowRect(ref bounds, style, false)) throw new InvalidOperationException();
            window = CreateWindowExW(0, ClassName, "SuirenSDK.RDP", style, int.MinValue, int.MinValue,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0, 0, module, 0);
            if (window == 0) throw new InvalidOperationException("Could not create verification window.");
            ShowWindow(window, 5);
            progress.Mark(CliStage.WindowOpened);
            while (!finished)
            {
                token.ThrowIfCancellationRequested();
                while (PeekMessageW(out var message, window, 0, 0, 1))
                {
                    DispatchMessageW(ref message);
                    if (finished) break;
                }
                if (finished) break;
                read ??= session.ReadEventAsync(token).AsTask();
                if (read.IsCompleted)
                {
                    var next = read.GetAwaiter().GetResult();
                    read = null;
                    if (next is RdpBitmap bitmap)
                    {
                        for (int row = 0; row < bitmap.Height; row++)
                            bitmap.Bgra32.Span.Slice(row * bitmap.Width * 4, bitmap.Width * 4)
                                .CopyTo(pixels.AsSpan(((bitmap.Y + row) * width + bitmap.X) * 4));
                        InvalidateRect(window, 0, false);
                        if (first)
                        {
                            progress.Mark(CliStage.FirstBitmap);
                            Console.WriteLine("First bitmap received.");
                            first = false;
                        }
                    }
                    else if (next is RdpLogonNotification)
                    {
                        progress.Mark(CliStage.LogonNotification);
                        Console.WriteLine("Server logon notification received.");
                    }
                }
                else MsgWaitForMultipleObjects(0, 0, false, 16, 0x04ff);
            }
            if (failure is not null) throw failure;
        }
        finally
        {
            finished = true;
            if (window != 0) DestroyWindow(window);
            UnregisterClassW(ClassName, module);
            GC.KeepAlive(callback);
            session.DisconnectAsync().AsTask().GetAwaiter().GetResult();
            if (read is not null)
            {
                try { read.GetAwaiter().GetResult(); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
            }
        }
    }

    private nint OnMessage(nint hwnd, uint message, nuint key, nint coordinates)
    {
        // Exceptions must never unwind across the native WndProc boundary.
        try
        {
            if (finished) return DefWindowProcW(hwnd, message, key, coordinates);
            switch (message)
            {
                case 0x10: finished = true; return 0; // WM_CLOSE
                case 0x0f:
                    Paint(hwnd); return 0;
                case 0x08: // WM_KILLFOCUS: never leave pressed input behind on a focus change.
                    foreach (var k in keys) Send(t => session.SendKeyAsync(k.Code, false, k.Extended, t));
                    keys.Clear();
                    foreach (var up in buttons) Send(t => session.SendPointerAsync(pointerX, pointerY, up, t));
                    buttons.Clear();
                    return 0;
                case 0x100: case 0x101: case 0x104: case 0x105:
                    if (message == 0x104 && key == 0x73) { finished = true; return 0; } // Alt+F4
                    byte code = (byte)((coordinates.ToInt64() >> 16) & 0xff);
                    if (code is 0 or > 0x7f) return 0;
                    bool extended = (coordinates.ToInt64() & 0x01000000) != 0;
                    bool down = message is 0x100 or 0x104;
                    if (down) keys.Add((code, extended)); else keys.Remove((code, extended));
                    Send(t => session.SendKeyAsync(code, down, extended, t));
                    return 0;
                case >= 0x200 and <= 0x208:
                    Pointer(hwnd, message, coordinates);
                    return 0;
            }
        }
        catch (Exception error) { failure = error; finished = true; return 0; }
        return DefWindowProcW(hwnd, message, key, coordinates);
    }

    private void Pointer(nint hwnd, uint message, nint coords)
    {
        var action = message switch
        {
            0x200 => RdpPointerAction.Move,
            0x201 => RdpPointerAction.LeftDown, 0x202 => RdpPointerAction.LeftUp,
            0x204 => RdpPointerAction.RightDown, 0x205 => RdpPointerAction.RightUp,
            0x207 => RdpPointerAction.MiddleDown, 0x208 => RdpPointerAction.MiddleUp,
            _ => (RdpPointerAction?)null
        };
        if (action is null) return;
        pointerX = Math.Clamp((int)(short)(coords.ToInt64() & 0xffff), 0, width - 1);
        pointerY = Math.Clamp((int)(short)((coords.ToInt64() >> 16) & 0xffff), 0, height - 1);
        if (action is RdpPointerAction.LeftDown or RdpPointerAction.MiddleDown or RdpPointerAction.RightDown)
        {
            SetFocus(hwnd); SetCapture(hwnd);
            buttons.Add(action.Value switch { RdpPointerAction.LeftDown => RdpPointerAction.LeftUp,
                RdpPointerAction.MiddleDown => RdpPointerAction.MiddleUp, _ => RdpPointerAction.RightUp });
        }
        else if (buttons.Remove(action.Value) && buttons.Count == 0) ReleaseCapture();
        Send(t => session.SendPointerAsync(pointerX, pointerY, action.Value, t));
    }

    private void Send(Func<CancellationToken, ValueTask> send)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        send(timeout.Token).AsTask().GetAwaiter().GetResult();
    }

    private void Paint(nint hwnd)
    {
        var header = new BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        nint dc = GetDC(hwnd);
        try { SetDIBitsToDevice(dc, 0, 0, (uint)width, (uint)height, 0, 0, 0, (uint)height, pixels, ref header, 0); }
        finally { ReleaseDC(hwnd, dc); ValidateRect(hwnd, 0); }
    }

    private delegate nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        internal uint Style; internal nint Callback; internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Brush; internal string? Menu, Name;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Hwnd; internal uint Id; internal nuint WParam; internal nint LParam;
        internal uint Time; internal int X, Y; internal uint Private;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal uint Size; internal int Width, Height; internal ushort Planes, Bits;
        internal uint Compression, SizeImage; internal int XPels, YPels; internal uint Used, Important;
    }
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern ushort RegisterClassW(ref WindowClass c);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool UnregisterClassW(string name, nint instance);
    [DllImport("user32")] private static extern nint LoadCursorW(nint instance, nint cursor);
    [DllImport("user32")] private static extern bool AdjustWindowRect(ref Rect rect, uint style, bool menu);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint arg);
    [DllImport("user32")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nuint w, nint l);
    [DllImport("user32")] private static extern bool PeekMessageW(out Message msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32")] private static extern uint MsgWaitForMultipleObjects(uint count, nint handles, bool all, uint ms, uint mask);
    [DllImport("user32")] private static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("user32")] private static extern bool ValidateRect(nint hwnd, nint rect);
    [DllImport("user32")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] private static extern bool ReleaseCapture();
    [DllImport("gdi32")] private static extern int SetDIBitsToDevice(nint dc, int x, int y, uint w, uint h,
        int srcX, int srcY, uint start, uint lines, byte[] pixels, ref BitmapHeader info, uint use);
}
