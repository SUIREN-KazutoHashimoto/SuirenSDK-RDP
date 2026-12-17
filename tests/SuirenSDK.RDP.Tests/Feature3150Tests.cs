using SuirenSDK.RDP;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
internal static class Feature3150Tests
{
    internal static async Task Run()
    {
        var proxy=new Uri("socks5://proxy.example.org:1080");
        var gateway=new RdpGatewayOptions("gateway.example.org"){UseWindowsAuthentication=true,Proxy=proxy};
        gateway.Validate();
        var policy=new GatewayProxy(proxy);
        McsTests.Check(!policy.IsBypassed(new Uri("https://localhost")) && policy.GetProxy(new Uri("https://server.example.org"))==proxy && policy.Credentials==null,"Explicit proxy never falls back to direct");
        using var cert=TlsTests.CreateServerCertificate();
        var pin=cert.GetCertHashString(HashAlgorithmName.SHA256);
        McsTests.Check(GatewayProxy.Matches(pin,cert,SslPolicyErrors.None) && !GatewayProxy.Matches(pin,cert,SslPolicyErrors.RemoteCertificateChainErrors) && !GatewayProxy.Matches(new string('0',64),cert,SslPolicyErrors.None),"Gateway pin requires valid PKI and exact leaf");
        try { new RdpClientOptions{AddressMode=RdpAddressMode.IPv4Only,Gateway=gateway}.Validate();throw new Exception(); } catch(ArgumentException){}
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client=new Socket(SocketType.Stream,ProtocolType.Tcp);
        await RdpClient.ConnectAddressAsync(client,"127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,RdpAddressMode.IPv4Only,stop.Token);
        using var accepted=await listener.AcceptSocketAsync(stop.Token);
        McsTests.Check(accepted.Connected,"Explicit IPv4 mode on loopback");
    }
}
