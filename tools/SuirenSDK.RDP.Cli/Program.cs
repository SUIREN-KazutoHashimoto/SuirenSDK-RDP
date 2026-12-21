using System.Net;
using System.Security;
using System.Reflection;
using System.Text;
using SuirenSDK.RDP;

const string Usage = "SuirenSDK.RDP.Cli --host DNS-name [--port 3389] [--collection alias] [--remote-app published-alias] [--gateway-windows DNS-name [--gateway-port 443]] [--client-name name] [--layout hex-HKL] [--bpp 16|24|32] [--strict-tls [--cert-sha256 HEX] [--kerberos-only]] [--require-kerberos-for-delegation] [--tcp-retries 0..3] [--graphics-extensions] [--reliable-udp] [--gfx | --gfx-progressive | --gfx-avc420 | --gfx-avc444 | --gfx-avc444v2] [--check-audio | --check-tls | --mcs-only | --observe-minutes 1..4320 | --view [--view-only | --local-ime] [--fit-window | --resize WIDTHxHEIGHT [--monitors N] [--scale PERCENT]]] [--desktop WIDTHxHEIGHT] [--debug] [--failure-report | --diagnostics]";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(Usage);
    Console.WriteLine("Offline checks: --version | --self-test");
    return 0;
}
if (args is ["--version"] or ["--self-test"])
{
    var assembly = typeof(RdpClient).Assembly;
    var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
    if (string.IsNullOrWhiteSpace(version)) return 1;
    Console.WriteLine($"SuirenSDK.RDP {version}");
    if (args[0] == "--version") return 0;
    var info = new RdpSessionInfo(320,240,16);
    using var desktop = new RdpDesktopBuffer(info);
    var viewport = new RdpViewport(info,800,480);
    byte[] pixels = new byte[4];
    if (!desktop.Apply(new RdpBitmap(319,239,1,1,new byte[] {3,2,1,255}))) return 1;
    desktop.CopyRegionTo(new RdpRegion(319,239,1,1),pixels,4);
    if (!pixels.AsSpan().SequenceEqual(new byte[] {3,2,1,255}) ||
        viewport.TryMapPointer(79,0,out _,out _) || !viewport.TryMapPointer(719,479,out var x,out var y) ||
        x != 319 || y != 239 || !SecurityNegotiation.CreateRequest().AsSpan()[^4..].SequenceEqual(new byte[] {3,0,0,0}))
        return 1;
    Console.WriteLine("Offline SDK checks passed. No network connection or logon.");
    return 0;
}
string? host = null, clientName = null, gateway = null, collection = null, remoteApp = null, pin = null;
int desktopWidth = 1024, desktopHeight = 768;
int gatewayPort = 443;
int monitorCount = 1, observeMinutes = 0, tcpRetries = 0, port = 3389, bpp = 16, scale = 100, resizeWidth = 0, resizeHeight = 0;
uint layout = 0x0409;
bool mcsOnly = false, view = false, checkTls = false, debug = false;
var seen = new HashSet<string>();
for (int i = 0; i < args.Length; i++)
{
    string option = args[i];
    if (!seen.Add(option)) return Invalid();
    if (option is "--require-kerberos-for-delegation" or "--strict-tls" or "--kerberos-only") continue;
    if (option is "--fit-window" or "--reliable-udp" or "--diagnostics" or "--failure-report") continue;
    if (option == "--check-audio") continue;
    if (option is "--local-ime" or "--view-only") continue;
    if (option is "--graphics-extensions" or "--gfx" or "--gfx-progressive" or "--gfx-avc420" or "--gfx-avc444" or "--gfx-avc444v2") continue;
    if (option == "--debug") { debug = true; continue; }
    if (option == "--check-tls") { checkTls = true; continue; }
    if (option == "--mcs-only") { mcsOnly = true; continue; }
    if (option == "--view") { view = true; continue; }
    if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) return Invalid();
    switch (option)
    {
        case "--observe-minutes" when int.TryParse(args[i], out observeMinutes) && observeMinutes is >= 1 and <= 4320: break;
        case "--tcp-retries" when int.TryParse(args[i], out tcpRetries) && tcpRetries is >= 0 and <= 3: break;
        case "--monitors" when int.TryParse(args[i], out monitorCount) && monitorCount is >= 1 and <= 16: break;
        case "--desktop":
            if (args[i].Split('x') is not [var width, var height] ||
                !int.TryParse(width, out desktopWidth) || !int.TryParse(height, out desktopHeight) ||
                desktopWidth is < 200 or > 8192 || desktopHeight is < 200 or > 8192 ||
                (long)desktopWidth * desktopHeight > 16588800) return Invalid();
            break;
        case "--resize":
            if (args[i].Split('x') is not [var x, var y] ||
                !int.TryParse(x, out resizeWidth) || !int.TryParse(y, out resizeHeight) ||
                resizeWidth is < 200 or > 8192 || (resizeWidth & 1) != 0 ||
                resizeHeight is < 200 or > 8192) return Invalid();
            break;
        case "--scale" when int.TryParse(args[i], out scale) && scale is >= 100 and <= 500: break;
        case "--host": host = args[i]; break;
        case "--collection": collection = args[i]; break;
        case "--remote-app": remoteApp = args[i]; break;
        case "--cert-sha256" when args[i].Length == 64 && args[i].All(char.IsAsciiHexDigit): pin = args[i]; break;
        case "--gateway-windows" when Uri.CheckHostName(args[i]) == UriHostNameType.Dns: gateway = args[i]; break;
        case "--gateway-port" when int.TryParse(args[i], out gatewayPort) && gatewayPort is > 0 and <= 65535: break;
        case "--port" when int.TryParse(args[i], out port) && port is > 0 and <= 65535: break;
        case "--client-name": clientName = args[i]; break;
        case "--bpp" when int.TryParse(args[i], out bpp) && bpp is 16 or 24 or 32: break;
        case "--layout" when uint.TryParse(args[i], System.Globalization.NumberStyles.AllowHexSpecifier,
            null, out layout) && layout != 0: break;
        default: return Invalid();
    }
}
bool kerberosOnly = seen.Contains("--kerberos-only");
if ((pin is not null || kerberosOnly) && !seen.Contains("--strict-tls")) return Invalid();
if (kerberosOnly && (checkTls || Uri.CheckHostName(host) != UriHostNameType.Dns)) return Invalid();
if (gateway is null && seen.Contains("--gateway-port")) return Invalid();
if (gateway is not null && (!seen.Contains("--strict-tls") || checkTls || seen.Contains("--reliable-udp") ||
    seen.Contains("--tcp-retries") || gateway.Length > 253)) return Invalid();
if ((collection is not null || remoteApp is not null) && (!seen.Contains("--strict-tls") || !view)) return Invalid();
if (remoteApp is not null && (resizeWidth != 0 || seen.Contains("--fit-window") ||
    seen.Any(arg => arg.StartsWith("--gfx", StringComparison.Ordinal)))) return Invalid();
static bool ValidAlias(string s, int max) => s.Length > 0 && s.Length <= max &&
    s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
    char.IsAsciiLetterOrDigit(s[0]) && char.IsAsciiLetterOrDigit(s[^1]);
if ((remoteApp is not null && !ValidAlias(remoteApp,128)) || (collection is not null && !ValidAlias(collection,64))) return Invalid();
bool checkAudio = seen.Contains("--check-audio");
if (checkAudio && (checkTls || mcsOnly || view || observeMinutes > 0)) return Invalid();
bool diagnostics = seen.Contains("--diagnostics");
bool reportOnly = seen.Contains("--failure-report");
if (reportOnly && diagnostics) return Invalid();
if (seen.Contains("--desktop") && !view) return Invalid();
bool fitWindow = seen.Contains("--fit-window");
if (seen.Contains("--reliable-udp") && !view) return Invalid();
bool progressive = seen.Contains("--gfx-progressive");
bool gfx = seen.Contains("--gfx");
bool avc420 = seen.Contains("--gfx-avc420"), avc444 = seen.Contains("--gfx-avc444"), avcV2 = seen.Contains("--gfx-avc444v2");
if (new[] { gfx, progressive, avc420, avc444, avcV2 }.Count(x => x) > 1) return Invalid();
if (gfx || progressive || avc420 || avc444 || avcV2)
{
    if (!view || fitWindow || resizeWidth != 0 || (seen.Contains("--bpp") && bpp != 32)) return Invalid();
    bpp = 32;
}
if (fitWindow && (!view || resizeWidth != 0)) return Invalid();
if ((seen.Contains("--monitors") && resizeWidth == 0) || monitorCount * resizeWidth > 8192 ||
    (long)monitorCount * resizeWidth * resizeHeight > 16588800) return Invalid();
if (seen.Contains("--view-only") && (!view || seen.Contains("--local-ime") || remoteApp != null)) return Invalid();
if (seen.Contains("--local-ime") && !view) return Invalid();
if (seen.Contains("--graphics-extensions") && (checkTls || mcsOnly)) return Invalid();
if (observeMinutes != 0 && (checkTls || mcsOnly || view)) return Invalid();
if (checkTls && seen.Contains("--tcp-retries")) return Invalid();
if ((resizeWidth != 0 && !view) || (seen.Contains("--scale") && resizeWidth == 0)) return Invalid();
if ((mcsOnly && view) || host is null || Uri.CheckHostName(host) == UriHostNameType.Unknown) return Invalid();
if (checkTls && (seen.Contains("--require-kerberos-for-delegation") || mcsOnly || view || clientName is not null || seen.Contains("--layout") || seen.Contains("--bpp"))) return Invalid();
if (!checkTls && (!OperatingSystem.IsWindows() || Console.IsInputRedirected || Console.IsOutputRedirected))
{
    Console.Error.WriteLine("A Windows interactive console is required.");
    return 2;
}
bool reported = false;
void ReportFailure(RdpFailureReport? report)
{
    if ((!diagnostics && !reportOnly) || reported || report == null) return;
    reported = true;
    Console.Error.WriteLine(report.ToJson());
}
var progress = new StageOutput(Console.Out, debug ? Console.Error : null);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    if (checkTls)
    {
        Console.WriteLine("TLS check only. No credentials or logon.");
        progress.Mark(CliStage.TlsCheck);
        if (pin is not null) await RdpClient.ProbePinnedTlsAsync(host, pin, port, progress, stop.Token);
        else await RdpClient.ProbeTlsAsync(host, port, progress, stop.Token);
        progress.Mark(CliStage.Finished);
        Console.WriteLine("TLS validation passed. Disconnected before CredSSP.");
        return 0;
    }

    Console.Write("Domain (optional): ");
    string domain = ReadHidden(stop.Token);
    Console.Write("User: ");
    string user = ReadHidden(stop.Token);
    if (string.IsNullOrWhiteSpace(user)) return Invalid();
    Console.Write("Password: ");
    using var password = new SecureString();
    ReadKeys(password.AppendChar, () => password.Length, () => password.RemoveAt(password.Length - 1), stop.Token);
    password.MakeReadOnly();
    var options = new RdpClientOptions
    {
        Width = desktopWidth, Height = desktopHeight,
        Diagnostics = diagnostics ? new RdpDiagnosticOptions { Enabled = true } : null,
        Gateway = gateway is null ? null : new RdpGatewayOptions(gateway)
        {
            UseWindowsAuthentication = true, Port = gatewayPort
        },
        ServerCertificateSha256 = pin,
        KerberosOnly = kerberosOnly,
        CollectionName = collection,
        RemoteAppAlias = remoteApp,
        TcpRetryCount = tcpRetries,
        ClientName = clientName,
        KeyboardLayout = layout,
        RequireKerberosForDelegation = seen.Contains("--require-kerberos-for-delegation"),
        BitsPerPixel = bpp,
        ReceivePointerUpdates = view,
        ViewOnly = seen.Contains("--view-only"),
        EnableAudioOutput = checkAudio,
        EnableReliableUdp = seen.Contains("--reliable-udp"),
        GraphicsMode = avcV2 ? RdpGraphicsMode.Avc444V2 : avc444 ? RdpGraphicsMode.Avc444 : avc420 ? RdpGraphicsMode.Avc420 :
            progressive ? RdpGraphicsMode.Progressive : gfx ? RdpGraphicsMode.RemoteFx : RdpGraphicsMode.Classic,
        EnableMultifragmentUpdates = seen.Contains("--graphics-extensions"),
        EnableDrawingOrders = seen.Contains("--graphics-extensions"),
        EnableDisplayControl = resizeWidth != 0 || fitWindow
    };
    options = CertificatePrompt.Configure(options, progress, seen.Contains("--strict-tls"));
    var credential = new NetworkCredential(user, password, domain);
    progress.Mark(mcsOnly ? CliStage.ChannelCheck : view ? CliStage.Viewer : CliStage.SessionCheck);
    if (mcsOnly)
    {
        await RdpClient.ProbeChannelsAsync(host, credential, options, port, progress, stop.Token);
        progress.Mark(CliStage.Finished);
        return 0;
    }
    int result = 0;
    await using (var session = await RdpClient.ConnectAsync(host, credential, options, port, progress, stop.Token))
    {
        Console.WriteLine($"Desktop {session.Info.Width} x {session.Info.Height}, {session.Info.BitsPerPixel} bpp.");
        try
        {
            if (view)
            {
                if (seen.Contains("--local-ime") && !session.Info.SupportsUnicodeInput)
                {
                    Console.Error.WriteLine("Local IME requires server Unicode input support.");
                    return 1;
                }
                // Keep the Win32 message pump off the worker that completed the network handshake.
                await Task.Factory.StartNew(() => new DesktopWindow(session, progress, resizeWidth, resizeHeight, scale, seen.Contains("--local-ime"), monitorCount, fitWindow).Run(stop.Token),
                    stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            else
            {
                result = await SessionProbe.ObserveAsync(session, options.ConnectTimeout, Console.Out, Console.Error,
                    stop.Token, progress, checkAudio);
                if (result == 0 && observeMinutes > 0)
                    await SessionProbe.MonitorAsync(session, TimeSpan.FromMinutes(observeMinutes), Console.Out, stop.Token, debug ? Console.Error : null);
            }
        }
        finally
        {
            ReportFailure(session.FailureReport);
            if (debug)
            {
                var traffic = session.TrafficStatistics;
                Console.Error.WriteLine($"[debug] Payload received {traffic.ReceivedBytes} bytes, sent {traffic.SentBytes} bytes.");
                var stats = session.GraphicsStatistics;
                Console.Error.WriteLine($"[debug] Rectangles {stats.Rectangles}, pixels {stats.Pixels}, body bytes {stats.EncodedBodyBytes}, decode ms {stats.DecodeTime.TotalMilliseconds:F1}.");
            }
            if (session.Completion.IsCompletedSuccessfully)
                progress.Terminated((await session.Completion).Reason);
        }
    }
    progress.Mark(result == 0 ? CliStage.Finished : CliStage.ObservationTimeout);
    return result;
}
catch (OperationCanceledException) { progress.Mark(CliStage.Cancelled); Console.Error.WriteLine("Cancelled."); return 130; }
catch (RdpBrokerReferralException)
{
    progress.Mark(CliStage.Failed);
    Console.Error.WriteLine("Broker referral received. No automatic redirection. Verify the destination separately.");
    return 1;
}
catch (RdpException error)
{
    progress.Mark(CliStage.Failed);
    ReportFailure(error.FailureReport);
    if (!reported) Console.Error.WriteLine((reportOnly || diagnostics) ? $"RDP operation failed ({error.Error})." : error.Message);
    return 1;
}
catch (Exception error)
{
    progress.Mark(CliStage.Failed);
    ReportFailure(RdpFailureReport.FromException(error));
    if (!reported) Console.Error.WriteLine("Local CLI operation failed.");
    return 1;
}

static int Invalid() { Console.Error.WriteLine(Usage); return 2; }

static string ReadHidden(CancellationToken token)
{
    var value = new StringBuilder();
    ReadKeys(c => value.Append(c), () => value.Length, () => value.Length--, token);
    return value.ToString();
}

static void ReadKeys(Action<char> append, Func<int> length, Action erase, CancellationToken token)
{
    while (true)
    {
        token.ThrowIfCancellationRequested();
        if (!Console.KeyAvailable) { Thread.Sleep(25); continue; }
        var input = Console.ReadKey(intercept: true);
        if (input.Key == ConsoleKey.Escape) throw new OperationCanceledException();
        if (input.Key == ConsoleKey.Enter) { Console.WriteLine(); return; }
        if (input.Key == ConsoleKey.Backspace) { if (length() > 0) erase(); continue; }
        if (!char.IsControl(input.KeyChar))
        {
            if (length() >= 1024) throw new ArgumentOutOfRangeException("input");
            append(input.KeyChar);
        }
    }
}
