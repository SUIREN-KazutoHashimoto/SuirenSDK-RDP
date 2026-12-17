using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;

namespace SuirenSDK.RDP;

[EventSource(Name="SuirenSDK-RDP")]
internal sealed class RdpEventSource : EventSource
{
    internal static readonly RdpEventSource Log = new();
    [Event(1,Level=EventLevel.Informational)]
    public void Stage(int stage) => WriteEvent(1,stage);
    [Event(2,Level=EventLevel.Informational)]
    public void Sample(long received,long sent,long rectangles) => WriteEvent(2,received,sent,rectangles);
}

/// <summary>Opt-in listener instrumentation. Create one instance per session.
/// No endpoint names, user identifiers, certificate data or message payloads.</summary>
public sealed class RdpDiagnostics : IProgress<RdpStage>
{
    public const string SourceName = "SuirenSDK.RDP";
    private static readonly ActivitySource activities = new(SourceName);
    private static readonly Meter meter = new(SourceName);
    private static readonly Counter<long> stages = meter.CreateCounter<long>("rdp.stages");
    private static readonly Histogram<double> receive = meter.CreateHistogram<double>("rdp.receive.rate","By/s");
    private static readonly Histogram<double> send = meter.CreateHistogram<double>("rdp.send.rate","By/s");
    private static readonly Histogram<double> pixels = meter.CreateHistogram<double>("rdp.draw.rate","{pixel}/s");
    private RdpSessionSample? previous;

    public void Report(RdpStage value)
    {
        if (!Enum.IsDefined(value)) return;
        using var activity = activities.StartActivity("rdp.stage");
        string stage = value.ToString();
        activity?.SetTag("rdp.stage",stage);
        stages.Add(1,new KeyValuePair<string,object?>("rdp.stage",stage));
        if (RdpEventSource.Log.IsEnabled()) RdpEventSource.Log.Stage((int)value);
    }

    /// <summary>Call sequentially. A new source or first observation starts a new baseline.</summary>
    public RdpSessionRates? Observe(RdpSessionSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        var last = Interlocked.Exchange(ref previous,sample);
        if (RdpEventSource.Log.IsEnabled())
            RdpEventSource.Log.Sample(sample.Traffic.ReceivedBytes,sample.Traffic.SentBytes,sample.Graphics.Rectangles);
        if (last == null || !sample.TryMeasureSince(last,out var rates)) return null;
        receive.Record(rates.ReceivedBytesPerSecond);
        send.Record(rates.SentBytesPerSecond);
        pixels.Record(rates.PixelsPerSecond);
        return rates;
    }
}

public sealed record RdpMockStep(TimeSpan Delay, RdpEvent Update)
{
    public override string ToString() => nameof(RdpMockStep);
}

/// <summary>Local scripted events. No network, credentials, protocol negotiation or automatic capture.
/// Supply immutable artificial data and one reader per playback.</summary>
public sealed class RdpMockSession
{
    private readonly RdpMockStep[] steps;
    public RdpSessionInfo Info { get; }

    public RdpMockSession(RdpSessionInfo info, params RdpMockStep[] script)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(script);
        if (!MonitorLayout.Fits(info.Width,info.Height)) throw new ArgumentOutOfRangeException(nameof(info));
        if (script.Length > 10000) throw new ArgumentOutOfRangeException(nameof(script));
        Info = info;
        steps = script.ToArray();
        if (steps.Any(s => s?.Update == null || s.Delay < TimeSpan.Zero || s.Delay > TimeSpan.FromHours(1)))
            throw new ArgumentException("Invalid mock step.",nameof(script));
    }

    public async IAsyncEnumerable<RdpEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        foreach (var step in steps)
        {
            token.ThrowIfCancellationRequested();
            if (step.Delay != TimeSpan.Zero) await Task.Delay(step.Delay,token).ConfigureAwait(false);
            yield return step.Update;
        }
    }

    public async Task PresentAsync(Func<RdpPresentation,CancellationToken,ValueTask<bool>> present,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(present);
        using var desktop = new RdpDesktopBuffer(Info);
        await foreach (var update in ReadEventsAsync(token).ConfigureAwait(false))
        {
            var dirty = default(RdpRegion);
            if (desktop.Apply(update)) dirty = update is RdpBitmap r
                ? new(r.X,r.Y,r.Width,r.Height) : new(0,0,desktop.Width,desktop.Height);
            token.ThrowIfCancellationRequested();
            if (!await present(new(update,desktop,dirty),token).ConfigureAwait(false)) return;
        }
    }
}
