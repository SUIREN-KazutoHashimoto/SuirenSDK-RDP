using System.Net;
using System.Reflection;
using SuirenSDK.RDP;

{
    if (typeof(RdpSession).Assembly!=typeof(RdpDiagnostics).Assembly) throw new Exception();
}

{
    _ = new RdpDiagnostics();
    _ = new RdpMockSession(new(800,600,16));
}

{
    using var framesOutput = new MemoryStream();
    _ = new RdpFrameRecorder(framesOutput,true);
}

{
    _ = new RdpApplicationChannels("APP.Test");
}

{
    _ = RdpWindowCommand.Activate;
}

{
    new RdpConnectionPolicy("server.example.org").Validate("server.example.org",3389,new(){KerberosOnly=true});
}

{
    _ = new RdpClientOptions { AddressMode=RdpAddressMode.IPv4Only };
}

{
    _ = new RdpAudioPlayout { Gain=.5 };
}

{
    _ = new RdpDeviceDispatcher();
}

{
    if(new RdpDeviceOptions().AllowSnapshotEdits) throw new Exception();
}

{
    _ = new RdpClipboardUpload("test.txt", ReadOnlyMemory<byte>.Empty);
    var tree = new[] { RdpClipboardTreeUpload.Directory("Docs"),
        RdpClipboardTreeUpload.File(@"Docs\test.txt", new byte[] { 42 }) };
    const int MiB = 1024 * 1024;
    var policy = new RdpClipboardPolicy
    {
        MaximumSendImageBytes = 64 * MiB, MaximumReceiveImageBytes = 24 * MiB,
        MaximumSendFileBytes = 24 * MiB, MaximumSendTotalFileBytes = 48 * MiB,
        MaximumReceiveFileBytes = 32 * MiB, MaximumReceiveTotalFileBytes = 96 * MiB,
        MaximumTreeBytes = 4096
    };
    var clipboardOptions = new RdpClientOptions { EnableClipboardImages = true, EnableClipboardFiles = true, ClipboardPolicy = policy };
    if (clipboardOptions.ClipboardPolicy is not { MaximumSendImageBytes: 67108864, MaximumReceiveImageBytes: 25165824,
        MaximumSendFileBytes: 25165824, MaximumSendTotalFileBytes: 50331648,
        MaximumReceiveFileBytes: 33554432, MaximumReceiveTotalFileBytes: 100663296 })
        throw new Exception("Directional limits did not round-trip.");
    Func<RdpSession, ValueTask> offer = session => session.OfferClipboardTreeAsync(tree);
    Func<RdpSession, ValueTask> request = session => session.RequestClipboardTreeAsync();
    Func<RdpClipboardTreeList, RdpClipboardFile?> select = list => list.Success
        ? list.Entries.FirstOrDefault(e => !e.IsDirectory)?.File : null;
    if (policy.MaximumTreeBytes != 4096 || !tree[0].IsDirectory || tree[1].Content.Span[0] != 42 ||
        tree[1].RelativePath != @"Docs\test.txt" || new RdpClientOptions().EnableClipboardFiles)
        throw new Exception("Tree API or defaults changed.");
    _ = (offer, request, select);
    Console.WriteLine("PASS explicit tree metadata and session APIs from isolated PackageReference");
}

{
    _ = new RdpClipboardPolicy { Send=RdpClipboardKinds.None, Receive=RdpClipboardKinds.Text };
}

{
    _ = new RdpContact(0,0,0,RdpContactPhase.Down,512);
}

{
    if (new RdpClientOptions().ViewOnly) throw new Exception();
}

{
    _ = RdpDisplays.Select(new RdpLocalMonitor("test",new(0,0,800,600,true)));
}

{
    _ = new RdpClientOptions { GraphicsMode = RdpGraphicsMode.Avc444V2, BitsPerPixel=32 };
}

{
    using var surfaceGpu=RdpGpuSurface.Create(true);
    if (!OperatingSystem.IsWindows() && surfaceGpu.Backend!=RdpGpuBackend.Unavailable) throw new Exception();
}

{
    if (new RdpConnectionQuality(null,null,null).UdpRetransmissionRatio.HasValue) throw new Exception();
}

{
    if (new RdpRecoveryPolicy().Timeout <= TimeSpan.Zero || new RdpClientOptions().TcpRetryDelay.TotalMilliseconds!=250) throw new Exception();
}

{
    await using var manager = new RdpSessionManager(1);
    if(manager.Capacity != 1 || new RdpPaintQueue().TryTake(out _)) throw new Exception();
}

{
    var profile = RdpProfile.Parse("full address:s:server.example.org:3391");
    if (RdpProfile.FromJson(profile.ToJson()) != profile || profile.ToOptions().EnableClipboardFiles)
        throw new Exception("Invalid profile isolation.");
}

Func<RdpSession,RdpSessionSample> sample = s => s.Sample();
_ = sample;
if (typeof(RdpClient).Assembly != typeof(RdpStage).Assembly ||
    typeof(RdpRegion).Assembly != typeof(RdpSessionSample).Assembly ||
    typeof(RdpClient).Assembly != typeof(RdpRegion).Assembly)
    throw new Exception("SDK module type identity changed.");
Console.WriteLine("PASS transport, codecs and session APIs share one SDK assembly");
// Compile against public APIs only. This executable never starts a connection.
Func<string, NetworkCredential, RdpClientOptions, int, IProgress<RdpStage>?, CancellationToken,
    Task<RdpSession>> connect = RdpClient.ConnectAsync;
Func<RdpSession, RdpClipboardFile, ValueTask> range = (session, file) => session.RequestClipboardFileChunkAsync(file, 0);
_ = range;
Func<RdpSession, RdpAudioBlock, ValueTask> audio = (session, block) => session.ConfirmAudioAsync(block);
_ = audio;
if (new RdpClientOptions().ServerCertificateSha256 is not null || new RdpClientOptions().KerberosOnly ||
    !new RdpClientOptions { KerberosOnly = true }.KerberosOnly)
    throw new Exception("Unexpected authentication settings.");
if (new RdpClientOptions().Devices is not null ||
    new RdpDeviceOptions { Drive = new RdpReadOnlyDrive(new Dictionary<string, byte[]> { ["test.txt"] = [1] }) }.Drive is null)
    throw new Exception("Unexpected device options.");
if (new RdpClientOptions().Licensing is not null || new RdpRemoteAppResult(3,0).Launched ||
    new RdpClientOptions { CollectionName = "Collection01", RemoteAppAlias = "editor" }.RemoteAppAlias != "editor")
    throw new Exception("Unexpected RDS options.");
if (new RdpClientOptions().Gateway is not null ||
    new RdpGatewayOptions("gateway.example.org") { UseWindowsAuthentication = true }.Port != 443)
    throw new Exception("Unexpected RD Gateway default.");
if (new RdpClientOptions().EnableReliableUdp || !(new RdpClientOptions { EnableReliableUdp = true }).EnableReliableUdp)
    throw new Exception("Expected reliable UDP to require opt-in.");
if (new RdpGraphicsPipelineReady(0xa0002) { Mode = RdpGraphicsMode.Avc444 }.Mode != RdpGraphicsMode.Avc444 ||
    new RdpClientOptions { BitsPerPixel = 32, GraphicsMode = RdpGraphicsMode.Avc420 }.GraphicsMode != RdpGraphicsMode.Avc420)
    throw new Exception("AVC mode was lost.");
if (new RdpClientOptions().GraphicsMode != RdpGraphicsMode.Classic ||
    new RdpClientOptions { BitsPerPixel = 32, GraphicsMode = RdpGraphicsMode.Progressive }.GraphicsMode != RdpGraphicsMode.Progressive)
    throw new Exception("Unexpected graphics default.");
await using var group = new RdpSessionManager();
if (group.Snapshot().Count != 0) throw new Exception("Unexpected sessions.");
Func<RdpSession, Task> presenter = session => session.PresentAsync((frame, _) => ValueTask.FromResult(!frame.DirtyRegion.IsEmpty));
_ = presenter;
Func<RdpSession, ValueTask> convert = session => session.SendKeyChordAsync([RdpJapaneseKeys.Convert]);
_ = convert;
Func<RdpSession, Task<RdpTermination>> closed = session => session.Completion;
_ = closed;
Func<RdpSession, RdpGraphicsStatistics> graphics = session => session.GraphicsStatistics;
_ = graphics;
var options = new RdpClientOptions { EnableMultifragmentUpdates = true, TcpRetryCount = 1, ClientName = "SDK-ALPHA", BitsPerPixel = 32, ReceivePointerUpdates = true };
Func<RdpSession, ValueTask> multi = session =>
    session.RequestMonitorLayoutAsync([new RdpMonitor(0, 0, 800, 600, true), new RdpMonitor(800, 0, 800, 600)]);
_ = multi;
Func<RdpSession, ValueTask> resize = session => session.RequestDesktopResizeAsync(1280, 720, 125);
_ = resize;
RdpEvent update = new RdpBitmap(0, 0, 1, 1, new byte[] { 0, 0, 255, 255 });
if (options.BitsPerPixel != 32 || !options.ReceivePointerUpdates || options.ClientName != "SDK-ALPHA" || update is not RdpBitmap { Bgra32.Length: 4 } ||
    connect.Method.Module.Assembly.GetName().Name != "SuirenSDK.RDP" ||
    Directory.EnumerateFiles(AppContext.BaseDirectory, "SuirenSDK.RDP.Cli*").Any())
    throw new InvalidOperationException("Unexpected SDK package contents.");
using var surface = new RdpDesktopBuffer(new(800, 600, 16));
if (!surface.Apply(update) || !surface.HasImage || surface.Bgra32.Span[2] != 255)
    throw new InvalidOperationException("Consumer paint failed.");
Func<RdpSession, CancellationToken, IAsyncEnumerable<RdpEvent>> events = (session, token) => session.ReadEventsAsync(token);
_ = events;
Console.WriteLine("PASS standalone SuirenSDK.RDP PackageReference");

// A local configuration error must carry a bounded report before opening a socket.
try
{
    await RdpClient.ProbeTlsAsync("");
    throw new InvalidOperationException("Expected configuration rejection.");
}
catch (RdpException ex) when (ex.Error == RdpError.Configuration)
{
    var report = RdpFailureReport.FromException(ex);
    string? version = typeof(RdpClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0];
    if (report is not { SchemaVersion: 1, Operation: RdpFailureOperation.Connect,
        FailureCode: RdpFailureCode.Configuration, History.Count: 0 } || report != ex.FailureReport || report.SdkVersion != version)
        throw new InvalidOperationException("Missing configuration diagnostics.");
    Console.WriteLine("PASS package diagnostics without a network connection");
}
