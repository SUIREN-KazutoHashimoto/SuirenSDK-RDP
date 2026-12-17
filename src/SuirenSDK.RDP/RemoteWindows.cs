namespace SuirenSDK.RDP;

public enum RdpWindowCommand { Activate, Deactivate, Minimize, Maximize, Restore }

public sealed partial class RdpSession
{
    /// <summary>Latest merged metadata. Treat all titles as untrusted text.</summary>
    public IReadOnlyList<RdpRemoteWindow> RemoteWindows => remoteProgram?.Snapshot() ?? [];

    public ValueTask ControlRemoteWindowAsync(RdpRemoteWindow window, RdpWindowCommand command,
        CancellationToken token = default) =>
        SendChannelMessageAsync("rail", () => (remoteProgram ?? throw new RdpException(RdpError.Unsupported))
            .Control(window, command), token);

    /// <summary>Coordinates are signed desktop pixels. Wait for server events to confirm changes.</summary>
    public ValueTask MoveRemoteWindowAsync(RdpRemoteWindow window, int x, int y, int width, int height,
        CancellationToken token = default) =>
        SendChannelMessageAsync("rail", () => (remoteProgram ?? throw new RdpException(RdpError.Unsupported))
            .Move(window, x, y, width, height), token);
}

internal sealed partial class RemoteProgram
{
    private readonly Dictionary<uint,RdpRemoteWindow> windows = new();
    private bool launched;
    internal RdpRemoteWindow[] Snapshot()
    {
        lock (windows) return launched ? windows.Values.ToArray() : [];
    }

    internal void Observe(RdpEvent value)
    {
        if (value is not (RdpRemoteAppResult or RdpRemoteWindow)) return;
        lock (windows)
        {
            if (value is RdpRemoteAppResult app)
            {
                launched = app.Launched;
                if (!launched) windows.Clear();
                return;
            }
            var w = (RdpRemoteWindow)value;
            if (w.Deleted) { windows.Remove(w.Id); return; }
            if (w.Created)
            {
                if (windows.Count >= 1024 && !windows.ContainsKey(w.Id)) throw Bad();
                windows[w.Id] = w;
            }
            else if (windows.TryGetValue(w.Id, out var old))
                windows[w.Id] = w with
                {
                    Title = w.Title ?? old.Title, ShowState = w.ShowState ?? old.ShowState,
                    X = w.X ?? old.X, Y = w.Y ?? old.Y,
                    Width = w.Width ?? old.Width, Height = w.Height ?? old.Height
                };
        }
    }

    private uint Current(RdpRemoteWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (windows)
        {
            if (!launched || !windows.TryGetValue(window.Id, out var current) || !ReferenceEquals(current, window))
                throw new InvalidOperationException("Refresh the RemoteApp window list.");
            return window.Id;
        }
    }

    internal byte[] Control(RdpRemoteWindow window, RdpWindowCommand command)
    {
        uint id = Current(window);
        if (command is RdpWindowCommand.Activate or RdpWindowCommand.Deactivate)
            return Order(2, RdpWire.Build(w => { w.Write(id); w.Write(command == RdpWindowCommand.Activate); }));
        int code = command switch
        {
            RdpWindowCommand.Minimize => 0xf020, RdpWindowCommand.Maximize => 0xf030,
            RdpWindowCommand.Restore => 0xf120, _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        return Order(4, RdpWire.Build(w => { w.Write(id); w.U16(code); }));
    }

    internal byte[] Move(RdpRemoteWindow window, int x, int y, int width, int height)
    {
        uint id = Current(window);
        if (x < short.MinValue || y < short.MinValue || width <= 0 || height <= 0 ||
            (long)x + width > short.MaxValue || (long)y + height > short.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), "Bounds must fit signed 16-bit coordinates.");
        return Order(8, RdpWire.Build(w =>
        {
            w.Write(id); w.Write((short)x); w.Write((short)y);
            w.Write((short)(x + width)); w.Write((short)(y + height));
        }));
    }
}
