using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SuirenSDK.RDP;

public enum RdpAddressMode { Automatic, IPv4Only, IPv6Only }

internal sealed class GatewayProxy(Uri origin) : IWebProxy
{
    public Uri GetProxy(Uri destination) => origin;
    public bool IsBypassed(Uri host) => false;
    public ICredentials? Credentials
    {
        get => null;
        set { if (value != null) throw new NotSupportedException("Proxy credentials not supported."); }
    }

    internal static bool Matches(string sha256,X509Certificate? certificate,SslPolicyErrors errors) =>
        errors == SslPolicyErrors.None && certificate != null &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(sha256),certificate.GetCertHash(HashAlgorithmName.SHA256));
}

public static partial class RdpClient
{
    internal static async ValueTask ConnectAddressAsync(Socket socket,string host,int port,RdpAddressMode mode,CancellationToken token)
    {
        if(mode==RdpAddressMode.Automatic)
        {
            await socket.ConnectAsync(host,port,token).ConfigureAwait(false);
            return;
        }
        var family=mode switch
        {
            RdpAddressMode.IPv4Only => AddressFamily.InterNetwork,
            RdpAddressMode.IPv6Only => AddressFamily.InterNetworkV6,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        var addresses=await Dns.GetHostAddressesAsync(host,family,token).ConfigureAwait(false);
        var selected=addresses.Where(ip=>ip.AddressFamily==family && !ip.IsIPv4MappedToIPv6).ToArray();
        if(selected.Length==0) throw new SocketException((int)SocketError.HostNotFound);
        await socket.ConnectAsync(selected,port,token).ConfigureAwait(false);
    }
}
