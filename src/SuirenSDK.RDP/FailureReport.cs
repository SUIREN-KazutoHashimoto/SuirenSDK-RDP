using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SuirenSDK.RDP;

public sealed record RdpDiagnosticOptions
{
    public bool Enabled { get; init; }
    /// <summary>Also requires Enabled. Local diagnostic files are never uploaded.</summary>
    public bool SaveLocally { get; init; }
}

public enum RdpFailureCode
{
    Unknown, Configuration, Transport, Timeout, CertificateValidation, Authentication, Negotiation,
    InvalidMessage, RemoteClose, BulkCompression, Multifragment, FastPathUpdate, SessionData,
    BitmapDepth, BitmapFlags, PlanarFormat, PointerDepth, PointerUpdate, DrawingOrders,
    PrimaryOrder, SecondaryOrder, AlternateOrder, RasterOperation, GraphicsUpdate, GraphicsCodec,
    GraphicsCommand, GraphicsContext, GraphicsResize, DynamicChannel, McsSegmentation, PerFragment,
    Licensing, DesktopMode, MissingCapabilities, UnsupportedPlatform
}

public enum RdpFailureOperation { Connect, Receive, Send, Reactivate }
public enum RdpDiagnosticKind { Stage, DisplayReady, Deactivated, Reactivated, GraphicsReady, GraphicsClosed, ResizeRequested, Receive, Failure }

/// <summary>Bounded metadata only. No application strings or payloads.</summary>
public readonly record struct RdpDiagnosticEvent(long ElapsedMs, RdpDiagnosticKind Kind, RdpStage? Stage,
    int? Width, int? Height, string? Receive, int? MessageType);

/// <summary>One terminal failure. Absent observations are null. No raw exception text is serialized.</summary>
public sealed class RdpFailureReport
{
    private static readonly ConditionalWeakTable<Exception, RdpFailureReport> Reports = new();
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    internal RdpFailureReport() { }
    public int SchemaVersion => 1;
    public string SdkVersion { get; internal init; } = Version;
    private static readonly string Version = typeof(RdpClient).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown";
    public Guid CorrelationId { get; internal init; }
    public long ElapsedMs { get; internal init; }
    public RdpStage? LastStage { get; internal init; }
    public RdpFailureOperation Operation { get; internal init; }
    public RdpError? Error { get; internal init; }
    public RdpFailureCode FailureCode { get; internal init; }
    public RdpDisconnectReason? DisconnectReason { get; internal init; }
    public uint? ServerErrorInfo { get; internal init; }
    public string? Receive { get; internal init; }
    public string? Channel { get; internal init; }
    public int? MessageType { get; internal init; }
    public int? Command { get; internal init; }
    public int? Codec { get; internal init; }
    public string? Check { get; internal init; }
    public RdpGraphicsMode? RequestedGraphics { get; internal init; }
    public RdpGraphicsMode? ActiveGraphics { get; internal init; }
    public int? Width { get; internal init; }
    public int? Height { get; internal init; }
    public int? BitsPerPixel { get; internal init; }
    public int? ReactivationCount { get; internal init; }
    public long? SinceReactivationMs { get; internal init; }
    public bool? FirstBitmapDecoded { get; internal init; }
    public bool? GatewayRequested { get; internal init; }
    public bool? ReliableUdpRequested { get; internal init; }
    public bool? ReliableUdpEstablished { get; internal init; }
    public bool? ReliableUdpDataObserved { get; internal init; }
    public System.Net.Security.SslPolicyErrors? CertificatePolicyErrors { get; internal init; }
    public System.Security.Cryptography.X509Certificates.X509ChainStatusFlags? CertificateChainErrors { get; internal init; }
    public bool? CertificatePinMismatch { get; internal init; }
    public string? TlsProtocol { get; internal init; }
    public RdpSspiPackage? AuthenticationPackage { get; internal init; }
    public int DroppedEvents { get; internal init; }
    public IReadOnlyList<RdpDiagnosticEvent> History { get; internal init; } = [];
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Also works for original, unwrapped exceptions crossing an SDK connection boundary.</summary>
    public static RdpFailureReport? FromException(Exception error) =>
        Reports.TryGetValue(error, out var report) ? report : null;

    internal T Attach<T>(T error) where T : Exception
    {
        Reports.AddOrUpdate(error, this);
        return error;
    }
}

// One observer per attempt. Retain only negotiation state, never the original options or credentials.
internal sealed class ConnectionDiagnostics : IProgress<RdpStage>
{
    private readonly IProgress<RdpStage>? target;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly Guid id = Guid.NewGuid();
    private readonly RdpGraphicsMode? requested;
    private readonly bool? gateway, udp;
    private readonly bool persist;
    private readonly Queue<RdpDiagnosticEvent>? events;
    private readonly object gate = new();
    private int dropped, activations;
    private bool? udpReady, udpData;
    private RdpStage? last;
    private RdpSessionInfo? display;
    private RdpGraphicsMode? active;
    private RdpConnectionSecurity? security;
    private bool? first;
    private long? resumed;
    private RdpFailureReport? failure;
    internal RdpFailureReport? Failure => Volatile.Read(ref failure);
    internal Guid CorrelationId => id;
    internal bool Tracing => events != null;
    private long Elapsed => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    internal ConnectionDiagnostics(IProgress<RdpStage>? target, RdpClientOptions? options)
    {
        this.target = target;
        requested = options?.GraphicsMode;
        gateway = options is null ? null : options.Gateway != null;
        udp = options?.EnableReliableUdp;
        if (options?.Diagnostics is { Enabled: true } diagnostics)
        {
            events = new();
            persist = diagnostics.SaveLocally;
            if (persist) LocalDiagnosticStore.Start();
        }
    }

    public void Report(RdpStage value)
    {
        lock (gate)
        {
            last = value;
            switch (value)
            {
                case RdpStage.ReliableUdpUnavailable: udpReady = false; break;
                case RdpStage.ReliableUdpReady: udpReady = true; udpData = false; break;
                case RdpStage.FirstReliableUdpData: udpReady = true; udpData = true; break;
                case RdpStage.FirstBitmapPdu: first = true; break;
            }
            Note(RdpDiagnosticKind.Stage, value);
        }
        target?.Report(value);
    }

    internal void Activated(RdpSessionInfo info, RdpConnectionSecurity? connection, bool reactivated)
    {
        lock (gate)
        {
            display = info;
            first = false;
            security = connection;
            if (requested == RdpGraphicsMode.Classic) active = RdpGraphicsMode.Classic;
            if (!reactivated) return;
            activations++;
            resumed = Elapsed;
            Note(RdpDiagnosticKind.Reactivated, width: info.Width, height: info.Height);
        }
    }

    internal void Observe(RdpEvent item)
    {
        switch (item)
        {
            case RdpGraphicsPipelineReady ready:
                lock (gate) { active = ready.Mode; Note(RdpDiagnosticKind.GraphicsReady); }
                break;
            case RdpGraphicsPipelineClosed:
                lock (gate) { active = null; Note(RdpDiagnosticKind.GraphicsClosed); }
                break;
            case RdpDisplayControlReady: Note(RdpDiagnosticKind.DisplayReady); break;
        }
    }

    // The SDK owns these identifiers. Unknown strings are never diagnostic data.
    private static string? ChannelName(string? name) => name switch
    {
        "Message" or "SideTransport" or "Dynamic" or "Clipboard" or "Audio" or "Device" or "Rail" or "Unknown" => name,
        _ => null
    };

    private static string? ReceiveName(string? name) => name switch
    {
        "Session" or "Frame" or "FastPath" or "SlowPath" or "Activation" or "VirtualChannel" or "ShareHeader" => name,
        _ => ChannelName(name)
    };

    internal void Note(RdpDiagnosticKind kind, RdpStage? stage = null, int? width = null,
        int? height = null, string? receive = null, int? type = null)
    {
        if (events is null) return;
        lock (gate)
        {
            if (events.Count == 2048) { events.Dequeue(); if (dropped < int.MaxValue) dropped++; }
            events.Enqueue(new(Elapsed, kind, stage, width, height, ReceiveName(receive), type));
        }
    }

    internal IReadOnlyList<RdpDiagnosticEvent> Snapshot()
    {
        lock (gate) return events is null ? [] : Array.AsReadOnly(events.ToArray());
    }

    internal RdpException Wrap(RdpError category, Exception? cause = null)
    {
        var mapped = new RdpException(category, cause == null ? null : RdpClient.SafeDetail(cause));
        Record(mapped, source: cause);
        return mapped;
    }

    internal void Record(Exception error, RdpFailureOperation operation = RdpFailureOperation.Connect,
        RdpTermination? end = null, string? receive = null, int? type = null, string? channel = null,
        Exception? source = null, BitmapCheck? bitmapCheck = null)
    {
        if (error is OperationCanceledException or RdpBrokerReferralException || end?.ServerErrorInfo == 11 ||
            end?.Reason is RdpDisconnectReason.LocalClose or RdpDisconnectReason.Cancelled or RdpDisconnectReason.ServerLogoff)
            return;

        lock (gate)
        {
            if (failure != null) { failure.Attach(error); return; }
            var cause = source ?? error;
            var category = (error as RdpException)?.Error ?? RdpClient.Classify(error);
            var graphics = GraphicsChannel.Metadata(cause);
            var clipboard = TextClipboard.Metadata(cause);
            var dvc = DvcCapabilities.Metadata(cause);
            type = clipboard?.Type ?? dvc?.Type ?? type;
            var tls = cause as RdpTlsException;
            Note(RdpDiagnosticKind.Failure, receive: receive, type: type);
            long now = Elapsed;
            var report = new RdpFailureReport
            {
                CorrelationId = id, ElapsedMs = now, Operation = operation, LastStage = last,
                Error = category, FailureCode = Classify(cause, category),
                DisconnectReason = end?.Reason, ServerErrorInfo = end?.ServerErrorInfo ?? (error as RdpException)?.ServerErrorInfo,
                Receive = graphics.HasValue ? "Graphics" : ReceiveName(receive), MessageType = type,
                Channel = receive == "VirtualChannel" ? ChannelName(channel) : null,
                Command = graphics?.Command, Codec = graphics?.Codec,
                Check = graphics?.Check ?? clipboard?.Check ?? dvc?.Check ?? bitmapCheck?.ToString() ?? RdpWire.ReadCheck(cause),
                RequestedGraphics = requested, ActiveGraphics = active,
                Width = display?.Width, Height = display?.Height, BitsPerPixel = display?.BitsPerPixel,
                FirstBitmapDecoded = first, ReactivationCount = display == null ? null : activations,
                SinceReactivationMs = now - resumed, GatewayRequested = gateway,
                ReliableUdpRequested = udp, ReliableUdpEstablished = udpReady, ReliableUdpDataObserved = udpData,
                CertificatePolicyErrors = tls?.Policy, CertificateChainErrors = tls?.Chain, CertificatePinMismatch = tls?.Mismatch,
                TlsProtocol = security?.TlsProtocol.ToString(), AuthenticationPackage = security?.Package,
                DroppedEvents = dropped, History = Snapshot()
            };
            report.Attach(error);
            Volatile.Write(ref failure, report);
            if (persist) LocalDiagnosticStore.Enqueue(report);
        }
    }

    private static RdpFailureCode Classify(Exception error, RdpError? category)
    {
        // Only match SDK-owned constants. Never use text from a peer or application as an output value.
        if (error is RdpUnsupportedException unsupported)
            return unsupported.Message switch
            {
                "Bulk compression was not negotiated." => RdpFailureCode.BulkCompression,
                "Multifragment updates were not negotiated." => RdpFailureCode.Multifragment,
                "Unsupported fast-path graphics update." => RdpFailureCode.FastPathUpdate,
                "Unsupported session data PDU." => RdpFailureCode.SessionData,
                "Unsupported bitmap depth." => RdpFailureCode.BitmapDepth,
                "Unsupported bitmap flags." => RdpFailureCode.BitmapFlags,
                "Lossy or subsampled planes were not negotiated." => RdpFailureCode.PlanarFormat,
                "Only 24-bit color pointers were negotiated." => RdpFailureCode.PointerDepth,
                "Unsupported pointer update." => RdpFailureCode.PointerUpdate,
                "Drawing orders disabled." or "Drawing orders were not negotiated." => RdpFailureCode.DrawingOrders,
                "Unexpected primary drawing order." => RdpFailureCode.PrimaryOrder,
                "Unexpected secondary drawing order." => RdpFailureCode.SecondaryOrder,
                "Alternate secondary order." => RdpFailureCode.AlternateOrder,
                "MemBlt requires a binary raster operation." => RdpFailureCode.RasterOperation,
                "Unsupported graphics update." => RdpFailureCode.GraphicsUpdate,
                "Unsupported RDP graphics codec." or "AVC codec not negotiated." => RdpFailureCode.GraphicsCodec,
                "Unsupported graphics channel command." or "Unsupported RDP graphics operation." => RdpFailureCode.GraphicsCommand,
                "Unsupported graphics context codec." => RdpFailureCode.GraphicsContext,
                "Graphics resize requires matching desktop activation." => RdpFailureCode.GraphicsResize,
                "Unexpected dynamic channel message." => RdpFailureCode.DynamicChannel,
                "Unsupported channel or segmented MCS message." => RdpFailureCode.McsSegmentation,
                "Fragmented PER lengths are unsupported." => RdpFailureCode.PerFragment,
                "Server requires a licensing exchange." => RdpFailureCode.Licensing,
                "Unsupported negotiated desktop mode." => RdpFailureCode.DesktopMode,
                "Required server capabilities missing." => RdpFailureCode.MissingCapabilities,
                _ => RdpFailureCode.Unknown
            };
        if (error is PlatformNotSupportedException) return RdpFailureCode.UnsupportedPlatform;
        return category switch
        {
            RdpError.Configuration => RdpFailureCode.Configuration,
            RdpError.Connection => RdpFailureCode.Transport,
            RdpError.Timeout => RdpFailureCode.Timeout,
            RdpError.TlsValidation => RdpFailureCode.CertificateValidation,
            RdpError.Authentication => RdpFailureCode.Authentication,
            RdpError.Negotiation => RdpFailureCode.Negotiation,
            RdpError.InvalidMessage => RdpFailureCode.InvalidMessage,
            RdpError.Disconnected => RdpFailureCode.RemoteClose,
            _ => RdpFailureCode.Unknown
        };
    }
}
