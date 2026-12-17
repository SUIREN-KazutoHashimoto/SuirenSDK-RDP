using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SuirenSDK.RDP;

/// <summary>Direct connection settings only. Inspect the destination before authorizing a connection.</summary>
public sealed record RdpProfile
{
    private const int Limit = 256 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, true, true);
    private static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 4, AllowDuplicateProperties = false, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public required string Host { get; init; }
    public int Port { get; init; } = 3389;
    public int DesktopWidth { get; init; } = 1024;
    public int DesktopHeight { get; init; } = 768;
    public int BitsPerPixel { get; init; } = 16;
    public uint KeyboardLayout { get; init; } = 0x0409;
    public string? ClientName { get; init; }
    public override string ToString() => nameof(RdpProfile);

    public RdpClientOptions ToOptions()
    {
        if (Host is not { Length: > 0 and <= 253 } || Host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || Host.IndexOfAny(['[',']','%','/','\\','@']) >= 0 || Uri.CheckHostName(Host) == UriHostNameType.Unknown ||
            Port is < 1 or > 65535 || ClientName?.Any(char.IsControl) == true)
            throw new ArgumentException("Invalid connection profile.");
        var options = new RdpClientOptions { ClientName = ClientName, Width = DesktopWidth,
            Height = DesktopHeight, BitsPerPixel = BitsPerPixel, KeyboardLayout = KeyboardLayout };
        options.Validate();
        return options;
    }

    public static RdpProfile Load(string path, RdpProfile? template = null)
    {
        using var input = File.OpenRead(path);
        if (input.Length is < 1 or > Limit) throw Invalid();
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw Invalid();
        var text = bytes.AsSpan().StartsWith(Utf16.GetPreamble()) ? Utf16.GetString(bytes,2,bytes.Length-2)
            : Utf8.GetString(bytes).TrimStart('\uFEFF');
        return IsJson(path) ? FromJson(text, template) : Parse(text, template);
    }

    // Do not overwrite an existing file (it may have signatures or unsupported settings).
    public void Save(string path)
    {
        var json = IsJson(path);
        var content = json ? ToJson() : ToRdp();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(output, json ? Utf8 : Utf16);
        writer.Write(content);
    }

    private static bool IsJson(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".rdp" => false, ".json" => true, _ => throw new ArgumentException("Use .rdp or .json.")
    };

    public string ToJson()
    {
        ToOptions();
        return JsonSerializer.Serialize(this, Json);
    }

    public static RdpProfile FromJson(string text, RdpProfile? template = null)
    {
        if (text.Length > Limit) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            var p = template ?? new RdpProfile { Host = "" };
            foreach (var item in document.RootElement.EnumerateObject())
            {
                var v = item.Value;
                p = item.Name switch
                {
                    nameof(Host) => p with { Host = v.GetString() ?? throw Invalid() },
                    nameof(Port) => p with { Port = v.GetInt32() },
                    nameof(DesktopWidth) => p with { DesktopWidth = v.GetInt32() },
                    nameof(DesktopHeight) => p with { DesktopHeight = v.GetInt32() },
                    nameof(BitsPerPixel) => p with { BitsPerPixel = v.GetInt32() },
                    nameof(KeyboardLayout) => p with { KeyboardLayout = v.GetUInt32() },
                    nameof(ClientName) => p with { ClientName = v.GetString() },
                    _ => throw Invalid()
                };
            }
            p.ToOptions();
            return p;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        { throw Invalid(); }
    }

    /// <summary>Only Windows direct endpoint, desktop size and depth are portable to .rdp.</summary>
    public string ToRdp()
    {
        ToOptions();
        string host = Host.Contains(':') ? "[" + Host + "]" : Host;
        return FormattableString.Invariant($"full address:s:{host}\r\nserver port:i:{Port}\r\ndesktopwidth:i:{DesktopWidth}\r\ndesktopheight:i:{DesktopHeight}\r\nsession bpp:i:{BitsPerPixel}\r\nauthentication level:i:1\r\nenablecredsspsupport:i:1\r\nredirectclipboard:i:0\r\nredirectprinters:i:0\r\nredirectsmartcards:i:0\r\ndrivestoredirect:s:\r\n");
    }

    public static RdpProfile Parse(string text, RdpProfile? template = null)
    {
        if (text.Length > Limit || text.Contains('\0')) throw Invalid();
        var p = template ?? new RdpProfile { Host = "" };
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? port = null;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split(':',3);
            if (parts.Length != 3) throw Invalid();
            var key = parts[0].Trim().ToLowerInvariant();
            var value = parts[2].Trim();
            switch (key)
            {
                case "signature": case "signscope": case "loadbalanceinfo": case "gatewayhostname":
                case "remoteapplicationprogram": case "alternate shell": case "alternate full address":
                    if (value.Length != 0) throw Invalid();
                    continue;
                case "gatewayusagemethod":
                    if (value is not ("0" or "4")) throw Invalid();
                    continue;
                case "remoteapplicationmode":
                    if (value is not "0") throw Invalid();
                    continue;
                case "full address":
                    if (!keys.Add(key) || parts[1] != "s") throw Invalid();
                    var host = value;
                    if (host.StartsWith('['))
                    {
                        var close = host.IndexOf(']');
                        if (close < 2 || !host[1..close].Contains(':')) throw Invalid();
                        if (close+1 < host.Length)
                        {
                            if (host[close+1] != ':') throw Invalid();
                            SetPort(host[(close+2)..]);
                        }
                        host = host[1..close];
                    }
                    else if (host.Contains(':') && host.IndexOf(':') == host.LastIndexOf(':'))
                    {
                        int index = host.IndexOf(':');
                        SetPort(host[(index+1)..]);
                        host = host[..index];
                    }
                    p = p with { Host = host };
                    break;
                case "server port": case "desktopwidth": case "desktopheight": case "session bpp":
                    if (!keys.Add(key) || parts[1] != "i") throw Invalid();
                    if (key == "server port") SetPort(value);
                    else p = key switch
                    {
                        "desktopwidth" => p with { DesktopWidth = Number(value) },
                        "desktopheight" => p with { DesktopHeight = Number(value) },
                        _ => p with { BitsPerPixel = Number(value) }
                    };
                    break;
            }
        }
        if (keys.Count == 0) throw Invalid();
        if (port.HasValue) p = p with { Port = port.Value };
        p.ToOptions();
        return p;

        void SetPort(string raw)
        {
            int n = Number(raw);
            if (port.HasValue && port.Value != n) throw Invalid();
            port = n;
        }
        static int Number(string raw) => int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Invalid, ambiguous or unsupported direct connection profile.");
}
