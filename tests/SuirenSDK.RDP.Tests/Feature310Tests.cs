using SuirenSDK.RDP;

internal static class Feature310Tests
{
    internal static void Run()
    {
        var p = RdpProfile.Parse("full address:s:[::1]:3390\r\ndesktopwidth:i:1280\r\nredirectclipboard:i:1\r\nusername:s:test\r\npassword 51:b:0101\r\nauthentication level:i:0");
        var o = p.ToOptions();
        McsTests.Check(p.Host == "::1" && p.Port == 3390 && o.Width == 1280 && RdpProfile.Parse(p.ToRdp()) == p,"IPv6 profile round trip");
        McsTests.Check(!o.EnableClipboardText && o.Devices == null && o.OnSelfSignedCertificate == null && !p.ToJson().Contains("test"),"Untrusted settings never become options");
        var q = RdpProfile.FromJson("{\"ClientName\":\"テスト\",\"KeyboardLayout\":1041}", p);
        McsTests.Check(q.Port==3390 && q.ClientName=="テスト" && p.ClientName==null && RdpProfile.FromJson(q.ToJson())==q,"Profile template immutable and JSON round trip");
        McsTests.Check(q.ToString()==nameof(RdpProfile),"Profile diagnostics hide host and client name");
        foreach(var invalid in new[]{"full address:s:bad/user","full address:s:host:0","full address:s:host:34\nserver port:i:35","full address:s:x\nFULL ADDRESS:s:y","signature:s:test","gatewayhostname:s:target","desktopwidth:i:100","session bpp:i:8","full address:s:x\0"})
        {
            try { RdpProfile.Parse(invalid,p); throw new Exception("Invalid profile accepted"); }
            catch(Exception ex) when(ex is ArgumentException or InvalidDataException) {}
        }
        foreach(var invalid in new[]{"{\"Password\":\"x\"}","{\"Host\":\"a\",\"Host\":\"b\"}","{\"Port\":\"1\"}","{}"})
        {
            try { RdpProfile.FromJson(invalid); throw new Exception("Invalid JSON accepted"); }
            catch(Exception ex) when(ex is ArgumentException or InvalidDataException) {}
        }
        McsTests.Check(true,"Duplicate, invalid, signed or redirected profiles rejected");
        var folder=Directory.CreateTempSubdirectory();
        try
        {
            string r=Path.Combine(folder.FullName,"x.rdp"),j=Path.Combine(folder.FullName,"x.json");
            p.Save(r); q.Save(j);
            McsTests.Check(RdpProfile.Load(r)==p && RdpProfile.Load(j)==q && File.ReadAllBytes(r)[0]==255,"Windows UTF16 and UTF8 disk round trip");
            try { p.Save(r); throw new Exception("Overwrite allowed"); } catch(IOException){}
            File.WriteAllBytes(r,new byte[262145]);
            try { RdpProfile.Load(r); throw new Exception("Oversize accepted"); } catch(InvalidDataException){}
            McsTests.Check(true,"Existing files and import size protected");
        }
        finally { folder.Delete(true); }
    }
}
