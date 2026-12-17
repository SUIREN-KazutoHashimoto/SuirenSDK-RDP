using System.Runtime.InteropServices;
using SuirenSDK.RDP;

// Opt-in verification surface. Only the window's own messages supply input.
// A single pending read and one framebuffer bound memory even if painting is slow.
internal sealed class DesktopWindow(RdpSession session, StageOutput progress,
    int resizeWidth = 0, int resizeHeight = 0, int scale = 100, bool localIme = false, int monitorCount = 1, bool fitWindow = false)
{
    private const string ClassName = "SuirenSdkRdpVerification";
    private int width = session.Info.Width, height = session.Info.Height;
    private byte[] pixels = new byte[session.Info.Width * session.Info.Height * 4];
    private readonly HashSet<(byte Code, bool Extended)> keys = [];
    private readonly HashSet<RdpPointerAction> buttons = [];
    private int pointerX, pointerY;
    private bool finished, first = true, painted, paintSkipped;
    private Exception? failure;
    private nint window;
    private nint customCursor;
    private bool pointerHidden, mappedEnd;
    private int clientWidth = session.Info.Width, clientHeight = session.Info.Height;
    private long resizeAfter;
    private RdpDisplayControlReady? displayReady;
    private CancellationToken stopping;

    internal void Run(CancellationToken token)
    {
        stopping = token;
        if (localIme && !session.Info.SupportsUnicodeInput) throw new NotSupportedException();
        WindowProc callback = OnMessage;
        nint module = GetModuleHandleW(null);
        var cls = new WindowClass { Name = ClassName, Instance = module, Callback = Marshal.GetFunctionPointerForDelegate(callback),
            Cursor = LoadCursorW(0, 32512) };
        if (RegisterClassW(ref cls) == 0) throw new InvalidOperationException("Could not register verification window.");
        Task<RdpEvent>? read = null;
        try
        {
            if (fitWindow) SetThreadDpiAwarenessContext(-4); // Per-monitor v2 on this dedicated viewer thread only.
            uint style = fitWindow ? 0x00cf0000u : 0x00ca0000u;
            var bounds = new Rect { Right = width, Bottom = height };
            if (!AdjustWindowRect(ref bounds, style, false)) throw new InvalidOperationException();
            window = CreateWindowExW(0, ClassName, "SuirenSDK.RDP — 画面の受信待ち", style, int.MinValue, int.MinValue,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0, 0, module, 0);
            if (window == 0) throw new InvalidOperationException("Could not create verification window.");
            ShowWindow(window, 5);
            progress.Mark(CliStage.WindowOpened);
            SynchronizeKeyboard();
            if (session.Info.SupportsRefreshRect)
            {
                Send(session.RequestRefreshAsync);
                progress.Mark(CliStage.RefreshRequested);
            }
            else progress.Mark(CliStage.RefreshUnsupported);

            var started = Environment.TickCount64;
            bool delayed = false, resizeRequested = false;
            progress.Mark(CliStage.ReadStarted);
            while (!finished)
            {
                token.ThrowIfCancellationRequested();
                // A continuous stream of paint or mouse messages must not starve the network read.
                for (int i = 0; i < 32 && PeekMessageW(out var message, window, 0, 0, 1); i++)
                {
                    if (localIme && message.Id is (0x100 or 0x104) && message.WParam == 0xe5)
                        TranslateMessage(ref message); // VK_PROCESSKEY only. No duplicate WM_CHAR for raw keys.
                    DispatchMessageW(ref message);
                    if (finished) break;
                }
                if (finished) break;
                if (fitWindow && displayReady is not null && resizeAfter != 0 &&
                    Environment.TickCount64 >= resizeAfter && session.IsActive)
                {
                    resizeAfter = 0;
                    int w = clientWidth & ~1, h = clientHeight;
                    int dpiScale = Math.Clamp((int)Math.Round(GetDpiForWindow(window) * 100d / 96), 100, 500);
                    if (w is >= 200 and <= 8192 && h is >= 200 and <= 8192 &&
                        (ulong)w * (uint)h <= Math.Min(displayReady.MaximumPixels, 16588800UL))
                        Send(t => session.RequestDesktopResizeAsync(w, h, dpiScale, t));
                }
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
                        var dirty = new Rect { Left = bitmap.X, Top = bitmap.Y,
                            Right = bitmap.X + bitmap.Width, Bottom = bitmap.Y + bitmap.Height };
                        if (fitWindow) dirty = new Rect { Right = clientWidth, Bottom = clientHeight };
                        InvalidateRect(window, ref dirty, false);
                        if (first)
                        {
                            progress.Mark(CliStage.FirstBitmap);
                            Console.WriteLine("First bitmap received.");
                            first = false;
                        }
                    }
                    else if (next is RdpRemoteAppResult program)
                    {
                        if (!program.Launched)
                        {
                            Console.Error.WriteLine($"RemoteApp launch failed (result {program.Result}).");
                            throw new InvalidOperationException("RemoteApp launch was rejected.");
                        }
                        Console.WriteLine("RemoteApp launch confirmed by the server.");
                    }
                    else if (next is RdpGraphicsPipelineReady pipeline)
                    {
                        progress.Mark(CliStage.GraphicsPipelineReady);
                        if (pipeline.Mode == RdpGraphicsMode.Avc420) progress.Mark(CliStage.Avc420Negotiated);
                        else if (pipeline.Mode == RdpGraphicsMode.Avc444V2) progress.Mark(CliStage.Avc444V2Negotiated);
                        else if (pipeline.Mode == RdpGraphicsMode.Avc444) progress.Mark(CliStage.Avc444Negotiated);
                    }
                    else if (next is RdpGraphicsPipelineClosed) progress.Mark(CliStage.GraphicsPipelineClosed);
                    else if (next is RdpDisplayControlClosed) displayReady = null;
                    else if (next is RdpDisplayControlReady available && fitWindow)
                    {
                        displayReady = available;
                        resizeAfter = Environment.TickCount64 + 300;
                    }
                    else if (next is RdpDisplayControlReady ready && resizeWidth > 0 && !resizeRequested)
                    {
                        if (monitorCount <= ready.MaximumMonitors &&
                            (ulong)resizeWidth * (uint)resizeHeight * (uint)monitorCount <= ready.MaximumPixels)
                        {
                            var monitors = Enumerable.Range(0, monitorCount)
                                .Select(i => new RdpMonitor(i * resizeWidth, 0, resizeWidth, resizeHeight, i == 0, scale)).ToArray();
                            Send(t => session.RequestMonitorLayoutAsync(monitors, t));
                            resizeRequested = true;
                            Console.WriteLine("Desktop resize requested. Waiting for server activation.");
                        }
                        else Console.Error.WriteLine("Requested desktop exceeds the server limit.");
                    }
                    else if (next is RdpSessionDeactivated)
                    {
                        first = true; painted = false;
                        mappedEnd = false; keys.Clear(); buttons.Clear();
                        if (GetCapture() == window) ReleaseCapture();
                        ApplyPointer(new RdpSystemPointer(false));
                        Array.Clear(pixels);
                        var area = new Rect { Right = clientWidth, Bottom = clientHeight };
                        InvalidateRect(window, ref area, false);
                        SetWindowTextW(window, "SuirenSDK.RDP — セッション再開待ち");
                    }
                    else if (next is RdpSessionReactivated resumed)
                    {
                        width = resumed.Info.Width;
                        height = resumed.Info.Height;
                        Console.WriteLine($"Desktop reactivated at {width} x {height}.");
                        pixels = new byte[width * height * 4];
                        bounds = new Rect { Right = width, Bottom = height };
                        if (!fitWindow)
                        {
                            clientWidth = width; clientHeight = height;
                            if (!AdjustWindowRect(ref bounds, style, false) ||
                                !SetWindowPos(window, 0, 0, 0, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x16))
                                throw new InvalidOperationException("Could not resize the window.");
                        }
                        Console.WriteLine($"Confirmed monitors {resumed.Info.Monitors.Count}.");
                        started = Environment.TickCount64;
                        delayed = false;
                        SynchronizeKeyboard();
                        if (resumed.Info.SupportsRefreshRect) Send(session.RequestRefreshAsync);
                    }
                    else if (next is RdpSystemPointer or RdpPointerShape)
                    {
                        ApplyPointer((RdpPointerUpdate)next);
                    }
                    else if (next is RdpLogonNotification)
                    {
                        progress.Mark(CliStage.LogonNotification);
                        Console.WriteLine("Server logon notification received.");
                    }
                }
                else MsgWaitForMultipleObjects(0, 0, false, 16, 0x04ff);
                if (session.IsActive && first && !delayed && Environment.TickCount64 - started >= 5000)
                {
                    delayed = true;
                    progress.Mark(CliStage.FirstBitmapDelayed);
                    Console.WriteLine("Waiting for the first desktop image.");
                    if (session.Info.SupportsRefreshRect)
                    {
                        Send(session.RequestRefreshAsync);
                        progress.Mark(CliStage.RefreshRetried);
                    }
                }
            }
            if (failure is not null) throw failure;
        }
        finally
        {
            finished = true;
            if (customCursor != 0)
            {
                SetCursor(LoadCursorW(0, 32512));
                DestroyCursor(customCursor);
            }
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
            // Never forward blind clicks or typing into a session with no visible image.
            if ((session.ViewOnly || !painted || !session.IsActive) && (message is 0x100 or 0x101 or 0x104 or 0x105 or >= 0x200 and <= 0x20e or 0x10f or 0x286))
                return DefWindowProcW(hwnd, message, key, coordinates);
            switch (message)
            {
                case 0x20 when (coordinates.ToInt64() & 0xffff) == 1: // WM_SETCURSOR, HTCLIENT
                    SetCursor(pointerHidden ? 0 : customCursor != 0 ? customCursor : LoadCursorW(0, 32512));
                    return 1;
                case 0x10: finished = true; return 0; // WM_CLOSE
                case 0x05 when fitWindow && key != 1: // WM_SIZE, except minimization
                    clientWidth = Math.Max(1, (int)(coordinates.ToInt64() & 0xffff));
                    clientHeight = Math.Max(1, (int)((coordinates.ToInt64() >> 16) & 0xffff));
                    resizeAfter = Environment.TickCount64 + 300;
                    var full = new Rect { Right = clientWidth, Bottom = clientHeight };
                    InvalidateRect(hwnd, ref full, false);
                    return 0;
                case 0x02e0 when fitWindow: // WM_DPICHANGED
                    resizeAfter = Environment.TickCount64 + 300;
                    break;
                case 0x0f:
                    Paint(hwnd); return 0;
                case 0x10f when localIme && (coordinates.ToInt64() & 0x800) != 0: // GCS_RESULTSTR
                    if (GetFocus() == hwnd && session.Info.SupportsUnicodeInput) CommitIme(hwnd);
                    return 0;
                case 0x286 when localIme: return 0; // Do not duplicate the committed result via WM_IME_CHAR.
                case 0x07 when painted && session.IsActive:
                    SynchronizeKeyboard(); return 0;
                case 0x08: // WM_KILLFOCUS: never leave pressed input behind on a focus change.
                    mappedEnd = false;
                    if (!session.IsActive) { keys.Clear(); buttons.Clear(); return 0; }
                    if (keys.Count > 0) Send(session.ReleasePressedKeysAsync);
                    keys.Clear();
                    ReleaseButtons();
                    if (GetCapture() == hwnd) ReleaseCapture();
                    return 0;
                case 0x215: // WM_CAPTURECHANGED
                    ReleaseButtons();
                    return 0;
                case 0x100: case 0x101: case 0x104: case 0x105:
                    if (message == 0x104 && key == 0x73) { finished = true; return 0; } // Alt+F4
                    if (localIme && key == 0xe5) return 0;
                    if (key == 0x13) // VK_PAUSE is not NumLock, despite the shared scan code.
                    {
                        if (message is 0x100 or 0x104 && (coordinates.ToInt64() & 0x40000000) == 0)
                            Send(session.SendPauseAsync);
                        return 0;
                    }
                    byte code = (byte)((coordinates.ToInt64() >> 16) & 0xff);
                    if (code is 0 or > 0x7f) return 0;
                    bool extended = (coordinates.ToInt64() & 0x01000000) != 0;
                    bool down = message is 0x100 or 0x104;
                    if (code == 0x4f && extended)
                    {
                        if (mappedEnd) { if (!down) mappedEnd = false; return 0; }
                        if (down && !keys.Contains((code, extended)) && keys.Any(k => k.Code == 0x1d) &&
                            keys.Any(k => k.Code == 0x38))
                        {
                            mappedEnd = true; // Ctrl+Alt+End sends Delete while the modifiers are already held.
                            Send(t => session.SendKeyChordAsync([new(0x53, true)], t));
                            return 0;
                        }
                    }
                    if (down) keys.Add((code, extended)); else if (!keys.Remove((code, extended))) return 0;
                    Send(t => session.SendKeyAsync(code, down, extended, t));
                    return 0;
                case 0x20a: case 0x20e: // WM_MOUSEWHEEL / WM_MOUSEHWHEEL include screen coordinates.
                    var pt = new Point { X = (short)coordinates.ToInt64(), Y = (short)(coordinates.ToInt64() >> 16) };
                    bool horizontal = message == 0x20e;
                    if (!ScreenToClient(hwnd, ref pt) || (uint)pt.X >= clientWidth || (uint)pt.Y >= clientHeight ||
                        (horizontal && !session.Info.SupportsHorizontalWheel)) return 0;
                    pt.X = MapPixel(pt.X, clientWidth, width);
                    pt.Y = MapPixel(pt.Y, clientHeight, height);
                    short delta = (short)(key >> 16);
                    if (delta != 0) Send(t => session.SendScrollAsync(pt.X, pt.Y, delta, horizontal, t));
                    return 0;
                case 0x20b: case 0x20c:
                    if (!session.Info.SupportsExtendedMouse || (key >> 16) is not (1 or 2)) return 0;
                    Pointer(hwnd, message, coordinates, (int)(key >> 16));
                    return 1;
                case >= 0x200 and <= 0x208:
                    Pointer(hwnd, message, coordinates);
                    return 0;
            }
        }
        catch (Exception error) { failure = error; finished = true; return 0; }
        return DefWindowProcW(hwnd, message, key, coordinates);
    }

    private void ReleaseButtons()
    {
        if (session.IsActive)
            foreach (var up in buttons) Send(t => session.SendPointerAsync(pointerX, pointerY, up, t));
        buttons.Clear();
    }

    private void CommitIme(nint hwnd)
    {
        nint context = ImmGetContext(hwnd);
        if (context == 0) return;
        byte[]? value = null;
        try
        {
            int size = ImmGetCompositionStringW(context, 0x800, null, 0);
            if (size is <= 0 or > 8192 || (size & 1) != 0) return;
            value = new byte[size];
            if (ImmGetCompositionStringW(context, 0x800, value, size) != size) { Array.Clear(value); return; }
        }
        finally { ImmReleaseContext(hwnd, context); }
        try
        {
            string committed = new System.Text.UnicodeEncoding(false, false, true).GetString(value);
            Send(t => session.SendCommittedTextAsync(committed, t));
        }
        finally { Array.Clear(value); }
    }

    private void SynchronizeKeyboard()
    {
        if (session.ViewOnly) return;
        var toggles = RdpToggleKeys.None;
        if ((GetKeyState(0x91) & 1) != 0) toggles |= RdpToggleKeys.ScrollLock;
        if ((GetKeyState(0x90) & 1) != 0) toggles |= RdpToggleKeys.NumLock;
        if ((GetKeyState(0x14) & 1) != 0) toggles |= RdpToggleKeys.CapsLock;
        if ((GetKeyState(0x15) & 1) != 0) toggles |= RdpToggleKeys.KanaLock;
        Send(t => session.SynchronizeKeyboardAsync(toggles, t));
        progress.Mark(CliStage.KeyboardSynchronized);
    }

    internal static int MapPixel(int value, int client, int remote) =>
        (int)((long)Math.Clamp(value, 0, client - 1) * (remote - 1) / Math.Max(1, client - 1));

    private void Pointer(nint hwnd, uint message, nint coords, int extra = 0)
    {
        var action = message switch
        {
            0x200 => RdpPointerAction.Move,
            0x201 => RdpPointerAction.LeftDown, 0x202 => RdpPointerAction.LeftUp,
            0x204 => RdpPointerAction.RightDown, 0x205 => RdpPointerAction.RightUp,
            0x207 => RdpPointerAction.MiddleDown, 0x208 => RdpPointerAction.MiddleUp,
            0x20b => extra == 1 ? RdpPointerAction.X1Down : RdpPointerAction.X2Down,
            0x20c => extra == 1 ? RdpPointerAction.X1Up : RdpPointerAction.X2Up,
            _ => (RdpPointerAction?)null
        };
        if (action is null) return;
        pointerX = MapPixel((short)coords.ToInt64(), clientWidth, width);
        pointerY = MapPixel((short)(coords.ToInt64() >> 16), clientHeight, height);
        if (action is RdpPointerAction.LeftDown or RdpPointerAction.MiddleDown or RdpPointerAction.RightDown or RdpPointerAction.X1Down or RdpPointerAction.X2Down)
        {
            SetFocus(hwnd); SetCapture(hwnd);
            buttons.Add(action.Value switch { RdpPointerAction.LeftDown => RdpPointerAction.LeftUp,
                RdpPointerAction.MiddleDown => RdpPointerAction.MiddleUp, RdpPointerAction.X1Down => RdpPointerAction.X1Up,
                RdpPointerAction.X2Down => RdpPointerAction.X2Up, _ => RdpPointerAction.RightUp });
        }
        else if (buttons.Remove(action.Value) && buttons.Count == 0) ReleaseCapture();
        Send(t => session.SendPointerAsync(pointerX, pointerY, action.Value, t));
    }

    private void Send(Func<CancellationToken, ValueTask> send)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { send(timeout.Token).AsTask().GetAwaiter().GetResult(); }
        catch (InvalidOperationException) when (!session.IsActive) { }
    }

    private void ApplyPointer(RdpPointerUpdate update)
    {
        // Never move the local cursor in response to a server position update.
        var next = update is RdpPointerShape shape ? MakeCursor(shape) : 0;
        pointerHidden = update is RdpSystemPointer { Hidden: true };
        var previous = customCursor;
        customCursor = next;
        if (GetCursorPos(out var pt) && WindowFromPoint(pt) == window && ScreenToClient(window, ref pt) &&
            (uint)pt.X < clientWidth && (uint)pt.Y < clientHeight)
            SetCursor(pointerHidden ? 0 : next != 0 ? next : LoadCursorW(0, 32512));
        if (previous != 0) DestroyCursor(previous);
    }

    private static nint MakeCursor(RdpPointerShape shape)
    {
        int width = shape.Width, height = shape.Height;
        int andStride = (width + 15) / 16 * 2, xorStride = (width * 3 + 1) & ~1;
        var mask = new byte[height * andStride];
        var colors = new byte[height * width * 4];
        for (int y = 0; y < height; y++)
        {
            int src = height - 1 - y;
            shape.AndMask.Span.Slice(src * andStride, andStride).CopyTo(mask.AsSpan(y * andStride));
            for (int x = 0; x < width; x++)
                shape.Bgr24.Span.Slice(src * xorStride + x * 3, 3).CopyTo(colors.AsSpan((y * width + x) * 4));
        }
        var icon = new IconInfo { HotX = shape.HotX, HotY = shape.HotY };
        try
        {
            icon.Mask = CreateBitmap(width, height, 1, 1, mask);
            icon.Color = CreateBitmap(width, height, 1, 32, colors);
            return icon.Mask == 0 || icon.Color == 0 ? 0 : CreateIconIndirect(ref icon);
        }
        finally
        {
            if (icon.Color != 0) DeleteObject(icon.Color);
            if (icon.Mask != 0) DeleteObject(icon.Mask);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct IconInfo { internal int IsIcon, HotX, HotY; internal nint Mask, Color; }
    [DllImport("user32")] private static extern nint GetCapture();
    [DllImport("user32")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32")] private static extern bool ScreenToClient(nint hwnd, ref Point point);
    [DllImport("user32")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32")] private static extern nint CreateIconIndirect(ref IconInfo icon);
    [DllImport("user32")] private static extern bool DestroyCursor(nint cursor);
    [DllImport("gdi32")] private static extern nint CreateBitmap(int width, int height, uint planes, uint bits, byte[] data);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint handle);

    [DllImport("user32")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("gdi32")] private static extern int StretchDIBits(nint dc, int x, int y, int w, int h,
        int sx, int sy, int sw, int sh, byte[] data, ref BitmapHeader header, uint usage, uint rop);

    private void Paint(nint hwnd)
    {
        var header = new BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        nint dc = BeginPaint(hwnd, out var paint);
        if (dc == 0) throw new InvalidOperationException("Could not begin painting.");
        int lines;
        try
        {
            lines = fitWindow ? StretchDIBits(dc, 0, 0, clientWidth, clientHeight, 0, 0, width, height, pixels, ref header, 0, 0x00cc0020)
                : SetDIBitsToDevice(dc, 0, 0, (uint)width, (uint)height, 0, 0, 0, (uint)height, pixels, ref header, 0);
        }
        finally { EndPaint(hwnd, ref paint); }
        if (first || painted) return;
        if (lines > 0)
        {
            painted = true;
            SetWindowTextW(hwnd, "SuirenSDK.RDP");
            progress.Mark(CliStage.FirstPaint);
        }
        else if (!paintSkipped)
        {
            paintSkipped = true;
            progress.Mark(CliStage.PaintSkipped);
        }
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
    [DllImport("imm32")] private static extern nint ImmGetContext(nint window);
    [DllImport("imm32")] private static extern bool ImmReleaseContext(nint window, nint context);
    [DllImport("imm32", ExactSpelling = true)] private static extern int ImmGetCompositionStringW(nint context, uint index, [Out] byte[]? value, int size);
    [DllImport("user32")] private static extern nint GetFocus();
    [DllImport("user32")] private static extern bool TranslateMessage(ref Message msg);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32")] private static extern uint MsgWaitForMultipleObjects(uint count, nint handles, bool all, uint ms, uint mask);
    [DllImport("user32")] private static extern bool InvalidateRect(nint hwnd, ref Rect rect, bool erase);
    // PAINTSTRUCT has a 32-byte reserved tail after the two BOOLs.
    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        internal nint Dc;
        internal int Erase;
        internal Rect Bounds;
        internal int Restore, IncUpdate;
        internal uint R0, R1, R2, R3, R4, R5, R6, R7;
    }
    [DllImport("user32")] private static extern nint BeginPaint(nint hwnd, out PaintStruct paint);
    [DllImport("user32")] private static extern bool EndPaint(nint hwnd, ref PaintStruct paint);
    [DllImport("user32")] private static extern short GetKeyState(int key);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool SetWindowTextW(nint hwnd, string text);
    [DllImport("user32")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] private static extern bool ReleaseCapture();
    [DllImport("gdi32")] private static extern int SetDIBitsToDevice(nint dc, int x, int y, uint w, uint h,
        int srcX, int srcY, uint start, uint lines, byte[] pixels, ref BitmapHeader info, uint use);
}
