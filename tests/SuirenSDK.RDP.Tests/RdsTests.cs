using System.Numerics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SuirenSDK.RDP;

internal static class RdsTests
{
    internal static async Task RunAsync()
    {
        Broker();
        Rail();
        await IntegratedRail();
        Licensing();
    }

    private static void Reject<T>(Action operation, string text) where T : Exception
    {
        try { operation(); }
        catch (T) { McsTests.Check(true, text); return; }
        throw new Exception("Expected rejection.");
    }

    private static void Broker()
    {
        var request = ConnectionBroker.ConnectionRequest("Collection01");
        McsTests.Check(request[3] == request.Length && request[4] == request.Length - 5 &&
            request.AsSpan(11,request.Length - 19).SequenceEqual("tsv://MS Terminal Services Plugin.1.Collection01\r\n"u8) &&
            request.AsSpan()[^8..].SequenceEqual(SecurityNegotiation.CreateRequest().AsSpan()[^8..]),
            "Broker routing token keeps explicit NLA and correct X.224 lengths");
        Reject<ArgumentException>(() => ConnectionBroker.ConnectionRequest("app\r\nother"),"Broker blocks unexpected token delimiters");
        var redirected = new RdpClientOptions { BrokerSessionId = 15 };
        McsTests.Check(McsConnection.ConnectInitial(redirected).AsSpan().EndsWith(
            Convert.FromHexString("04C00C00170000000F000000")), "Broker session ID in cluster block");
        Reject<ArgumentException>(() => (redirected with { CollectionName = "collection" }).Validate(),
            "Broker session and initial routing cannot be combined");
        static byte[] Referral(string name, uint extra = 0)
        {
            var fqdn = Encoding.Unicode.GetBytes(name + "\0");
            return SessionActivation.ControlHeader(10, 1002, RdpWire.Build(w =>
            {
                w.U16(0); w.U16(0x400); w.U16(24 + fqdn.Length); w.Write(15u); w.Write(0x110u | extra);
                w.Write(4); w.Write("demo"u8); w.Write(fqdn.Length); w.Write(fqdn);
            }));
        }
        try { ConnectionBroker.Parse(Referral("target.example.org")); throw new Exception("Missing broker referral."); }
        catch (RdpBrokerReferralException e)
        {
            McsTests.Check(e is { TargetFqdn:"target.example.org",SessionId:15 } &&
                !e.ToString().Contains("target.example.org") && !e.ToString().Contains("demo"),
                "Broker exposes an untrusted FQDN without replaying or logging peer data");
        }
        ConnectionBroker.Parse(Referral("target.example.org",128));
        Reject<InvalidDataException>(() => ConnectionBroker.Parse(Referral("host.invalid/path")),
            "Broker rejects a non-DNS target");
    }

    private static void Rail()
    {
        var app = new RemoteProgram("editor");
        var events = new Queue<RdpEvent>();
        var info = new RdpSessionInfo(800,600,16);
        byte[] handshake = [5,0,8,0,1,0,0,0];
        var sent = app.Process(handshake,info,events);
        byte[] alias = Encoding.Unicode.GetBytes("||editor");
        McsTests.Check(sent.Count == 4 && sent[3].AsSpan(12).SequenceEqual(alias) &&
            sent.Select(x => (int)x[0]).SequenceEqual([5,11,3,1]) && events.Count == 0,
            "RemoteApp handshake, client status, work area and alias request do not imply launch");
        Reject<InvalidDataException>(() => app.Process(handshake,info,events),"RemoteApp handshake cannot replay EXEC");
        Reject<ArgumentException>(() => new RdpClientOptions { RemoteAppAlias = @"C:\example.exe" }.Validate(),
            "RemoteApp accepts published aliases only");
        byte[] result = [128,0,32,0,0,0,3,0,0,0,0,0,0,0,16,0,..alias];
        var mismatch = result.ToArray();
        mismatch[^2]++;
        Reject<InvalidDataException>(() => app.Process(mismatch,info,events),"RemoteApp rejects unrelated launch result");
        app.Process(result,info,events);
        McsTests.Check(events.Dequeue() is RdpRemoteAppResult { Launched:false, Result:3 },"RemoteApp preserves server policy denial");
        var windows = new DrawingOrders(info,events);
        var create = RdpWire.Build(w =>
        {
            w.Write((byte)0x2e); w.U16(37); w.Write(0x11000c04u); w.Write(42u);
            w.U16(8); w.Write(Encoding.Unicode.GetBytes("Test"));
            w.Write(-4); w.Write(5); w.Write(400); w.Write(250);
        });
        var remove = Convert.FromHexString("2E0B00000000212A000000");
        windows.Decode(new((byte[])[..create,..remove]),2);
        var window = (RdpRemoteWindow)events.Dequeue();
        McsTests.Check(window is { Created:true, Id:42, Title:"Test", X:-4, Y:5, Width:400, Height:250 } &&
            !window.ToString().Contains("Test") && events.Dequeue() is RdpRemoteWindow { Id:42,Deleted:true },
            "RemoteApp window lifecycle preserves negative offsets and redacts titles");
    }

    private static async Task IntegratedRail()
    {
        byte[] alias = Encoding.Unicode.GetBytes("||editor");
        var wire = new ScriptedStream([..ChannelTests.Indication(1008,[5,0,8,0,1,0,0,0]),
            ..ChannelTests.Indication(1008,[128,0,32,0,0,0,0,0,0,0,0,0,0,0,16,0,..alias])]);
        var connection = new McsConnection(wire,1010,1007){ Channels = new Dictionary<string,int> { ["rail"] = 1008 } };
        var options = new RdpClientOptions { RemoteAppAlias = "editor" };
        await using var session = new RdpSession(new(connection,1,1002,new(800,600,16)),new(connection),options:options);
        McsTests.Check(await session.ReadEventAsync() is RdpRemoteAppResult { Launched:true } && wire.Sent.Count == 4 &&
            options.ChannelNames.SequenceEqual(["rail"]), "RAIL launches only after a matching server result via ReadEventAsync");
    }

    private sealed class Store : IRdpLicenseStore
    {
        internal byte[]? Stored, Copy;
        internal int Reads;
        public byte[]? Read(RdpLicenseKey key)
        {
            Reads++;
            return Copy = Stored?.ToArray();
        }
        public void Write(RdpLicenseKey key,ReadOnlyMemory<byte> license) => Stored = license.ToArray();
    }

    private static byte[] License(int kind, byte[] body) => RdpWire.Build(w =>
    {
        w.Write(128); w.Write((byte)kind); w.Write((byte)3); w.U16(body.Length+4); w.Write(body);
    });
    private static void Write(BinaryWriter w,byte[] data)
    {
        w.Write(data.Length); w.Write(data);
    }

    private static void Licensing()
    {
        var random = Enumerable.Range(0,32).Select(x => (byte)x).ToArray();
        var known = RdsLicensing.Keys(Enumerable.Range(0,48).Select(x => (byte)x).ToArray(),random,random.Reverse().ToArray());
        McsTests.Check(Convert.ToHexString(known.Mac) == "4D09C49EC8B5BAEBF80521706DA77B34" &&
            Convert.ToHexString(known.Key) == "29B61D4BDE6A1E577AC3FBAB1935BC28" &&
            Convert.ToHexString(RdsLicensing.Sign(known.Mac,"abc"u8.ToArray())) == "275F8542F30C44636EEF21242C2BD83F" &&
            Convert.ToHexString(RdsLicensing.Crypt("Key"u8.ToArray(),"Plaintext"u8)) == "BBF316E8D940AF0AD3",
            "RDS license encryption, key derivation and integrity vectors");
        using var privateKey = RSA.Create(2048);
        var signing = new CertificateRequest("CN=lab.example.org",privateKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var cert = signing.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        byte[] chain = RdpWire.Build(w =>
        {
            w.Write(2); w.Write(2); Write(w,cert.RawData); Write(w,cert.RawData); w.Write(new byte[16]);
        });
        byte[] company = Encoding.Unicode.GetBytes("Test\0"), product = Encoding.Unicode.GetBytes("RDS\0");
        var request = License(1,RdpWire.Build(w =>
        {
            w.Write(random); w.Write(1); Write(w,company); Write(w,product); w.U16(13); w.U16(4); w.Write(1);
            w.U16(3); w.U16(chain.Length); w.Write(chain); w.Write(1); w.U16(14); w.U16(4); w.Write("lab\0"u8);
        }));
        var store = new Store();
        var settings = new RdpLicenseOptions(store,cert.GetCertHashString(HashAlgorithmName.SHA256),random[..16]);
        using var denied = new RdsLicensing();
        Reject<AuthenticationException>(() => denied.Begin(request, settings with { CertificateSha256 = new string('0',64) }, "user","pc"),
            "RDS license key pin mismatch aborts before store access");
        McsTests.Check(store.Reads == 0 && new RdpClientOptions().Licensing is null, "CAL exchange requires explicit configuration");
        using var disabled = new RdsLicensing();
        Reject<RdpUnsupportedException>(() => disabled.Begin(request,settings,"user","pc"),"CAL issuance defaults to disabled");

        // Temporary in-memory keys only. No Windows license store is touched.
        using var exchange = new RdsLicensing();
        byte[] clientRequest = exchange.Begin(request,settings with { RequestNewLicense = true },"user","pc");
        McsTests.Check(clientRequest[4] == 0x13 && clientRequest.Length > 300,"CAL request has a fresh RSA-encrypted premaster");
        var parameters = privateKey.ExportParameters(true);
        var premaster = new byte[48];
        var recovered = BigInteger.ModPow(new BigInteger(clientRequest.AsSpan(52,256),true,false),
            new BigInteger(parameters.D!,true,true),new BigInteger(parameters.Modulus!,true,true));
        if (!recovered.TryWriteBytes(premaster,out _,true,false)) throw new Exception("Invalid premaster.");
        var (salt,key) = RdsLicensing.Keys(premaster,clientRequest[16..48],random);
        byte[] Protect(int kind,byte[] clear) => License(kind,RdpWire.Build(w =>
        {
            if (kind == 2) w.Write(0);
            w.U16(9); w.U16(clear.Length); w.Write(RdsLicensing.Crypt(key,clear)); w.Write(RdsLicensing.Sign(salt,clear));
        }));
        byte[] challenge = Protect(2,"validation"u8.ToArray());
        var reply = exchange.Continue(challenge,store)!;
        McsTests.Check(reply[4] == 0x15 && RdsLicensing.Crypt(key, reply.AsSpan(12,18)).AsSpan(8).SequenceEqual("validation"u8),
            "CAL platform challenge binds the actual verified challenge");
        Reject<InvalidDataException>(() => exchange.Continue(challenge,store),"CAL rejects duplicate platform challenge");
        byte[] issue = Protect(3,RdpWire.Build(w =>
        {
            w.Write(1); Write(w,"lab\0"u8.ToArray()); Write(w,company); Write(w,product); Write(w,[1,2,3,4]);
        }));
        var corrupt = issue.ToArray(); corrupt[^1] ^= 1;
        Reject<AuthenticationException>(() => exchange.Continue(corrupt,store),"CAL rejects altered MAC before storage");
        McsTests.Check(store.Stored is null && exchange.Continue(issue,store) is null &&
            store.Stored!.SequenceEqual(new byte[] {1,2,3,4}), "CAL persists only a verified product and scope match");
        using var next = new RdsLicensing();
        McsTests.Check(next.Begin(request,settings,"user","pc")[4] == 0x12 && store.Copy!.All(x => x == 0),
            "CAL reuses a matching license and clears the transient copy");
        McsTests.Check(next.Continue(Convert.FromHexString("80000000FF031000070000000200000004000000"),store) is null,
            "CAL accepts server valid-client confirmation only after sending license data");
    }
}
