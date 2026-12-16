using System.Net;
using System.Security;
using System.Text;
using SuirenSDK.RDP;

const string Usage = "SuirenSDK.RDP.Cli --host DNS-name [--port 3389] [--client-name name] [--layout hex-HKL] [--mcs-only]";
if (args is ["--help"] or ["-h"]) { Console.WriteLine(Usage); return 0; }
string? host = null, clientName = null;
int port = 3389;
uint layout = 0x0409;
var seen = new HashSet<string>();
for (int i = 0; i < args.Length; i++)
{
    string option = args[i];
    if (!seen.Add(option)) return Invalid();
    if (option == "--mcs-only") { continue; }
    if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) return Invalid();
    switch (option)
    {
        case "--host": host = args[i]; break;
        case "--port" when int.TryParse(args[i], out port) && port is > 0 and <= 65535: break;
        case "--client-name": clientName = args[i]; break;
        case "--layout" when uint.TryParse(args[i], System.Globalization.NumberStyles.AllowHexSpecifier,
            null, out layout) && layout != 0: break;
        default: return Invalid();
    }
}
if (host is null || Uri.CheckHostName(host) == UriHostNameType.Unknown) return Invalid();
if (!OperatingSystem.IsWindows() || Console.IsInputRedirected || Console.IsOutputRedirected)
{
    Console.Error.WriteLine("A Windows interactive console is required.");
    return 2;
}
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    Console.Write("Domain (optional): ");
    string domain = ReadHidden(stop.Token);
    Console.Write("User: ");
    string user = ReadHidden(stop.Token);
    if (string.IsNullOrWhiteSpace(user)) return Invalid();
    Console.Write("Password: ");
    using var password = new SecureString();
    ReadKeys(password.AppendChar, () => password.Length, () => password.RemoveAt(password.Length - 1), stop.Token);
    password.MakeReadOnly();
    var options = new RdpClientOptions { ClientName = clientName, KeyboardLayout = layout };
    var credential = new NetworkCredential(user, password, domain);
    await RdpClient.ProbeChannelsAsync(host, credential, options, port, new StageOutput(), stop.Token);
    return 0;
}
catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 130; }
catch (RdpException error) { Console.Error.WriteLine($"RDP failed ({error.Error})."); return 1; }
catch (Exception) { Console.Error.WriteLine("Local CLI operation failed."); return 1; }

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
        if (!char.IsControl(input.KeyChar) && length() < 1024) append(input.KeyChar);
    }
}

internal sealed class StageOutput : IProgress<RdpStage>
{
    public void Report(RdpStage value) => Console.WriteLine(value);
}
