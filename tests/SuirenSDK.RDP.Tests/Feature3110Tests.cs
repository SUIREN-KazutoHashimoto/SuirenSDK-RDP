using SuirenSDK.RDP;

internal static class Feature3110Tests
{
    internal static async Task Run()
    {
        var options=new RdpClientOptions{EnableClipboardFiles=true};
        var a=ClipboardTransferTests.Ready(options);
        var b=ClipboardTransferTests.Ready(options);
        var data=new byte[]{1,2,3,4,5};
        var digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        var events=new Queue<RdpEvent>();
        var offer=a.OfferFiles([new("empty",ReadOnlyMemory<byte>.Empty),new("test.dat",data)]);
        data[0]=99;
        a.Process(b.Process(offer,events).Single(),events);
        b.Process(a.Process(b.RequestData(null),events).Single(),events);
        var files=events.OfType<RdpClipboardFileList>().Single().Files;
        using var dest=new MemoryStream();
        using var empty=new RdpClipboardDownload(files[0],dest);
        using var dl=new RdpClipboardDownload(files[1],dest,digest);
        McsTests.Check(empty.Complete && dl.Size==5 && !dl.Complete,"Multi-file metadata and empty digest");
        while(!dl.Complete)
        {
            events.Clear();
            b.Process(a.Process(b.RequestChunk(files[1],dl.BytesWritten,2),events).Single(),events);
            await dl.AppendAsync((RdpClipboardFileChunk)events.Single());
        }
        McsTests.Check(dl.Sha256==digest && dl.Progress==1 && dest.ToArray()[0]==1 && dest.CanWrite,"Streaming SHA-256 and owned file snapshots");
        using var mismatch=new RdpClipboardDownload(files[1],Stream.Null,new string('0',64));
        try { await mismatch.AppendAsync(new(files[1],0,true,data));throw new Exception(); }
        catch(InvalidDataException){McsTests.Check(!mismatch.Complete,"Digest mismatch never completes");}
        try { a.OfferFiles([new("a",data),new("A",data)]);throw new Exception(); }
        catch(ArgumentException){McsTests.Check(true,"Batch name collisions rejected");}
        using var prefix = new MemoryStream();
        prefix.Write(new byte[]{1,2});
        prefix.Position=1;
        using var resume=await RdpClipboardDownload.ResumeAsync(files[1],prefix,digest);
        McsTests.Check(resume.BytesWritten==2 && prefix.Position==2 && !resume.Complete,"Rehash selected clipboard prefix before resume");
        await resume.AppendAsync(new(files[1],2,true,new byte[]{3,4,5}));
        McsTests.Check(resume.Complete && resume.Sha256==digest,"Resumed transfer checks the whole file");
        prefix.Position=1;
        try { using var invalid=await RdpClipboardDownload.ResumeAsync(files[1],prefix,new string('0',64));throw new Exception(); }
        catch(InvalidDataException) { McsTests.Check(prefix.Position==1 && prefix.CanWrite,"Mismatch restores the borrowed stream position"); }
    }
}
