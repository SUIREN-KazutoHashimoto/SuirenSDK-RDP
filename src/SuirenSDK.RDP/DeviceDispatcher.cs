namespace SuirenSDK.RDP;

/// <summary>Application-owned handlers must validate device-specific data and obtain consent.
/// A null reply denies the request. An empty non-null response acknowledges a write.</summary>
public sealed class RdpDeviceDispatcher
{
    private readonly Dictionary<RdpDeviceOperation,Func<RdpDeviceRequest,CancellationToken,ValueTask<ReadOnlyMemory<byte>?>>> routes = [];
    public void Register(RdpDeviceOperation operation, Func<RdpDeviceRequest,CancellationToken,ValueTask<ReadOnlyMemory<byte>?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (!Enum.IsDefined(operation)) throw new ArgumentOutOfRangeException(nameof(operation));
        lock(routes) routes.Add(operation,handler);
    }
    public bool Remove(RdpDeviceOperation operation) { lock(routes) return routes.Remove(operation); }

    internal async ValueTask<ReadOnlyMemory<byte>?> InvokeAsync(RdpDeviceRequest request,CancellationToken token)
    {
        Func<RdpDeviceRequest,CancellationToken,ValueTask<ReadOnlyMemory<byte>?>>? handler;
        lock(routes) routes.TryGetValue(request.Operation,out handler);
        if (handler == null) return null;
        token.ThrowIfCancellationRequested();
        var result = await handler(request,token).ConfigureAwait(false);
        if (result?.Length>request.MaximumResponseBytes) return null;
        return result;
    }

    /// <summary>Handle the original event exactly once, on its owning session.</summary>
    public async ValueTask DispatchAsync(RdpSession session,RdpDeviceRequest request,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        if (!await session.ClaimDeviceRequestAsync(request,token).ConfigureAwait(false)) throw new ArgumentException("Unknown or expired device request.");
        var reply=await InvokeAsync(request,token).ConfigureAwait(false);
        await session.RespondToDeviceAsync(request,reply.HasValue,reply.GetValueOrDefault(),token).ConfigureAwait(false);
    }
}

public sealed partial class RdpSession
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<RdpDeviceRequest,object> dispatched = new();
    internal async ValueTask<bool> ClaimDeviceRequestAsync(RdpDeviceRequest request,CancellationToken token)
    {
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            if (dispatched.TryGetValue(request,out _) ||
                !(devices?.Owns(request)==true || deviceDynamic?.Owns(request)==true)) return false;
            dispatched.Add(request,new object());
            return true;
        }
        finally { ReleaseWriter(); }
    }
}
