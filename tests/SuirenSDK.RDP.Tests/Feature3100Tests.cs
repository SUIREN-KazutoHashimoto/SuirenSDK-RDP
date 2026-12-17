using SuirenSDK.RDP;

internal static class Feature3100Tests
{
    internal static void Run()
    {
        var policy=new RdpClipboardPolicy{Send=RdpClipboardKinds.Text,Receive=RdpClipboardKinds.Files,FileExtensions=".txt;.md",MaximumFileBytes=4};
        var o=new RdpClientOptions{EnableClipboardText=true,EnableClipboardFiles=true,EnableClipboardImages=true,ClipboardPolicy=policy};
        o.Validate();
        var local=ClipboardTransferTests.Ready(o);
        var remote=ClipboardTransferTests.Ready(o with {ClipboardPolicy=new()});
        var events=new Queue<RdpEvent>();
        var other=new Queue<RdpEvent>();
        void Send(byte[] advert)=>remote.Process(local.Process(advert,events).Single(),other);
        Send(remote.Offer("one"));
        McsTests.Check(events.Dequeue() is RdpClipboardFormatsChanged {HasUnicodeText:false},"Receive direction hides disallowed text");
        try {local.Request();throw new Exception();}catch(InvalidOperationException){}
        try {local.OfferData(RdpClipboardFormat.Dib,new byte[16]);throw new Exception();}catch(RdpException){}
        try {local.OfferFile("x.txt",new byte[1]);throw new Exception();}catch(RdpException){}
        McsTests.Check(local.Offer("local").Length>8,"Send permits text only");
        local.Process([3,0,1,0,0,0,0,0],events); events.Clear();
        foreach(var (name,size,ok) in new[]{("x.TXT",4,true),("x.txt.exe",4,false),("x.md",5,false)})
        {
            Send(remote.OfferFile(name,new byte[size]));
            events.Clear();
            local.Process(remote.Process(local.RequestData(null),other).Single(),events);
            var result=(RdpClipboardFileList)events.Dequeue();
            McsTests.Check(result.Success==ok && result.Files.Count==(ok?1:0),"File policy enforces exact extension and byte limit");
        }
        try {(o with {ClipboardPolicy=policy with{FileExtensions=".txt;*"}}).Validate(); throw new Exception();}catch(ArgumentException){McsTests.Check(true,"Invalid extension list rejected");}
    }
}
