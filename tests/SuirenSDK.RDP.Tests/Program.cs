using SuirenSDK.RDP;

if (args is ["--classic-repaint"])
{
    Environment.ExitCode = await SessionTests.ClassicRepaintAsync() == 0 ? 0 : 1;
    return;
}
if (args is ["--print-api"])
{
    Console.Write(PublicApi.Snapshot());
    return;
}
if (args is ["--verify-cli", var path])
{
    await TlsTests.VerifyCliAsync(Path.GetFullPath(path));
    return;
}
if (args is not ([] or ["--viewer-smoke"] or ["--benchmark"] or ["--soak"] or
    ["--soak-day"] or ["--soak-72h"] or ["--soak-minutes", _]))
{
    Console.Error.WriteLine("Unknown test arguments. No run started.");
    Environment.ExitCode = 2;
    return;
}
PublicApi.Verify();
ClassicBench.Verify();
if (await SessionTests.ClassicRepaintAsync() != 0) throw new Exception("Classic repaint regression");
await SessionTests.ClassicRepaintChecksAsync();
await SessionTests.ResizeBitmapAsync(stale:true);
await SessionTests.ResizeBitmapAsync(stale:false);
await SessionTests.ResizeBitmapAsync(stale:false, fragmented:true);
await SessionTests.ResizeBitmapChecksAsync();
if (args is ["--benchmark"])
{
    await ClassicBench.RunAsync(false);
    await ClassicBench.RunAsync(true);
}
await FailureReportTests.RunAsync();
await DiagnosticBoundaryTests.RunAsync();
Feature400beta2Tests.Run();
Feature400beta1Tests.Run();
await Feature3200Tests.Run();
await Feature3190Tests.Run();
await Feature3180Tests.Run();
Feature3170Tests.Run();
await Feature3160Tests.Run();
await Feature3150Tests.Run();
Feature3140Tests.Run();
await Feature3130Tests.Run();
await Feature3120Tests.Run();
await Feature3110Tests.Run();
Feature3100Tests.Run();
Feature390Tests.Run();
await Feature380Tests.Run();
Feature370Tests.Run();
Feature360Tests.Run();
GraphicsCacheTests.Run();
GraphicsBeta2Tests.Avc();
Feature350Tests.Run();
await Feature340Tests.Run();
await Feature330Tests.Run();
await Feature320Tests.Run();
Feature310Tests.Run();
static void Check(bool pass, string name)
{
    if (!pass) throw new Exception("Failed: " + name);
    Console.WriteLine("PASS " + name);
}

static RdpNegotiationException Invalid(byte[] bytes)
{
    try { SecurityNegotiation.ParseConfirm(bytes); }
    catch (RdpNegotiationException error) { return error; }
    throw new Exception("Invalid confirmation accepted.");
}

var request = Convert.FromHexString("030000130EE000000000000100080003000000");
Check(SecurityNegotiation.CreateRequest().SequenceEqual(request), "Request fixture");
var confirm = Convert.FromHexString("030000130ED000001234000201080002000000");
Check(SecurityNegotiation.ParseConfirm(confirm).ServerFlags == 1, "Explicit NLA");
var modified = confirm.ToArray();
modified[6] = 0x42;
modified[10] = 0x11;
Check(SecurityNegotiation.ParseConfirm(modified).ServerFlags == 1, "X.224 references and class options ignored");
modified = confirm.ToArray();
modified[15] = 1;
Check(Invalid(modified).ServerFailureCode is null, "TLS-only downgrade rejected");
modified[11] = 3;
modified[15] = 5;
Check(Invalid(modified).ServerFailureCode == 5, "Server failure surfaced");
for (int i = 0; i < confirm.Length; i++) Invalid(confirm[..i]);
Check(true, "All truncated lengths rejected");
modified = confirm.ToArray();
modified[13] = 7;
Check(Invalid(modified).ServerFailureCode is null, "Invalid negotiation length");
using var fragmented = new OneByteStream([.. confirm, 0xAA]);
Check((await SecurityNegotiation.ReadConfirmAsync(fragmented)).ServerFlags == 1 &&
      fragmented.ReadByte() == 0xAA, "Fragmented reads and no overread");
using var shortStream = new OneByteStream(confirm[..^1]);
try { await SecurityNegotiation.ReadConfirmAsync(shortStream); throw new Exception("EOF accepted."); }
catch (EndOfStreamException) { Check(true, "Partial stream EOF rejected"); }
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
using var cancelStream = new OneByteStream(confirm);
try { await SecurityNegotiation.ReadConfirmAsync(cancelStream, cancelled.Token); throw new Exception("Cancellation ignored."); }
catch (OperationCanceledException) { Check(true, "Read cancellation"); }

await TlsTests.RunAsync();
await CredSspFrameTests.RunAsync();
CredSspRequestTests.Run();
await CredSspClientTests.RunAsync();
await McsTests.RunAsync();
await SessionTests.RunAsync();
await DisplayTests.RunAsync();
await InputTests.RunAsync();
await GraphicsTests.RunAsync(args is ["--benchmark"]);
await ChannelTests.RunAsync();
await SessionTests.DvcInitializationAsync();
await SessionTests.WindowsInteropAsync();
await MonitorTests.RunAsync();
await AudioTests.RunAsync();
await ManagerTests.RunAsync();
await PresenterTests.RunAsync();
await NetworkConditionTests.RunAsync();
await GraphicsChannelTests.RunAsync();
await PipelineInteropTests.RunAsync();
await GraphicsBeta2Tests.ClearAsync();
AvcTests.Run();
await ReliableUdpTests.RunAsync();
await GatewayTests.RunAsync();
await RdsTests.RunAsync();
await DeviceTests.RunAsync();
await GuardTests.RunAsync();
await ClipboardTests.RunAsync();
await ClipboardTransferTests.RunAsync();
await ClipboardReceiveTests.RunAsync();
await ClipboardTreeTests.RunAsync();
await ClipboardStorageTests.RunAsync();
await ClipboardFileLimitTests.RunAsync();
await ClipboardImageLimitTests.RunAsync();
await ClipboardPayloadTests.RunAsync();
await ClipboardStreamTests.RunAsync();
await ClipboardStreamTests.ConcurrencyAsync();
var duration = args switch
{
    ["--soak-day"] => TimeSpan.FromHours(24),
    ["--soak-72h"] => TimeSpan.FromHours(72),
    ["--soak"] => TimeSpan.FromHours(8),
    ["--soak-minutes", var minutes] when int.TryParse(minutes, out var n) && n is >= 1 and <= 4320
        => TimeSpan.FromMinutes(n),
    ["--soak-minutes", ..] => throw new ArgumentException("Expected 1 to 4320 minutes."),
    _ => TimeSpan.Zero
};
await StabilityTests.RunAsync(duration);
if (args is ["--viewer-smoke"]) await SessionTests.ViewerSmokeAsync();

sealed class OneByteStream(byte[] bytes) : MemoryStream(bytes)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
}
