using System.Net;
using SuirenSDK.RDP;

// Compile against public APIs only. This executable never starts a connection.
Func<string, NetworkCredential, RdpClientOptions, int, IProgress<RdpStage>?, CancellationToken,
    Task<RdpSession>> connect = RdpClient.ConnectAsync;
var options = new RdpClientOptions { ClientName = "SDK-ALPHA", BitsPerPixel = 32, ReceivePointerUpdates = true };
Func<RdpSession, ValueTask> resize = session => session.RequestDesktopResizeAsync(1280, 720, 125);
_ = resize;
RdpEvent update = new RdpBitmap(0, 0, 1, 1, new byte[] { 0, 0, 255, 255 });
if (options.BitsPerPixel != 32 || !options.ReceivePointerUpdates || options.ClientName != "SDK-ALPHA" || update is not RdpBitmap { Bgra32.Length: 4 } ||
    connect.Method.Module.Assembly.GetName().Name != "SuirenSDK.RDP" ||
    Directory.EnumerateFiles(AppContext.BaseDirectory, "SuirenSDK.RDP.Cli*").Any())
    throw new InvalidOperationException("Unexpected SDK package contents.");
Console.WriteLine("PASS standalone SuirenSDK.RDP PackageReference");
