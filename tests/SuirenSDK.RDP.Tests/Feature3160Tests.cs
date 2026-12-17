using SuirenSDK.RDP;

internal static class Feature3160Tests
{
    internal static async Task Run()
    {
        var policy=new RdpConnectionPolicy("server.example.org");
        var approved=new RdpClientOptions{KerberosOnly=true};
        policy.Validate("SERVER.example.org",3389,approved);
        int invoked=0;
        foreach(var item in new[]{("server.example.org.bad",3389,approved),("server.example.org",3390,approved),("server.example.org",3389,new RdpClientOptions()),("server.example.org",3389,approved with { EnableClipboardFiles=true })})
        {
            try { await RdpClient.ConnectAuthorizedAsync(item.Item1,item.Item2,item.Item3,policy,_=>{invoked++;throw new Exception();}); throw new Exception(); }
            catch(RdpException e) when(e.Error==RdpError.Configuration){}
        }
        McsTests.Check(invoked==0 && !policy.ToString().Contains("example"),"Policy precedes credentials and masks endpoint");
        using var leaf=TlsTests.CreateServerCertificate();
        var info=RdpPeerCertificate.Read(leaf);
        McsTests.Check(info.Sha256.Length==64 && info.NotAfter>info.NotBefore && !info.ToString().Contains(info.Sha256),"Certificate metadata redacted by default");
        new RdpGatewayOptions("gw.example.org"){UseWindowsAuthentication=true,ClientCertificate=leaf}.Validate();
        using var pub=System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(leaf.RawData);
        try { new RdpGatewayOptions("gw.example.org"){UseWindowsAuthentication=true,ClientCertificate=pub}.Validate();throw new Exception(); }
        catch(ArgumentException){McsTests.Check(true,"Gateway client certificate requires private key");}
    }
}
