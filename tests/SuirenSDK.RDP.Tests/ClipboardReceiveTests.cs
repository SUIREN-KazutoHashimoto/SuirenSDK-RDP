using System.Text;
using SuirenSDK.RDP;
using static ChannelTests;

internal static class ClipboardReceiveTests
{
    private static byte[] Pdu(int type, int flags, byte[] bytes) => RdpWire.Build(w =>
    {
        w.U16(type); w.U16(flags); w.Write(bytes.Length); w.Write(bytes);
    });

    private static byte[] Files => Pdu(2, 0, [3, 192, 0, 0, .. Encoding.Unicode.GetBytes("FileGroupDescriptorW\0")]);

    // One independent FILEDESCRIPTORW with a known size, no access to the local filesystem.
    private static byte[] List(int padding = 0, string name = "synthetic-only.txt", uint attributes = 0x80)
    {
        var data = new byte[596 + padding];
        data[0] = 1;
        data[4] = 0x44;
        BitConverter.GetBytes(attributes).CopyTo(data, 40);
        data[72] = 3;
        Encoding.Unicode.GetBytes(name).CopyTo(data, 76);
        return Pdu(5, 1, data);
    }

    private static RdpSession Open(params byte[][] replies)
    {
        byte[][] start = [Pdu(7, 0, [1,0,0,0,1,0,12,0,2,0,0,0,14,0,0,0]), Pdu(1,0,[]), Pdu(3,1,[]), Files];
        var stream = new ScriptedStream(start.Concat(replies).SelectMany(b => Indication(1008, b)).ToArray());
        var mcs = new McsConnection(stream, 1010, 1007) { Channels = new Dictionary<string,int> { ["cliprdr"] = 1008 } };
        return new(new(mcs, 1, 1002, new(1920,1080,32)), new(mcs),
            options: new RdpClientOptions { EnableClipboardFiles = true, BitsPerPixel = 32, GraphicsMode = RdpGraphicsMode.Avc444V2 });
    }

    private static async Task Start(RdpSession session)
    {
        if (await session.ReadEventAsync() is not RdpClipboardReady ||
            await session.ReadEventAsync() is not RdpClipboardFormatsChanged { HasFiles: true })
            throw new Exception("No remote clipboard file offer");
        await session.RequestClipboardFilesAsync();
    }
    private static async Task Continued(RdpSession session)
    {
        if (await session.ReadEventAsync() is not RdpClipboardFormatsChanged { HasFiles:true } ||
            session.FailureReport != null || !session.IsActive)
            throw new Exception("Clipboard failure escaped to the desktop");
    }

    private static async Task ListFailure(byte[] input, string code)
    {
        await using var session = Open(input, Files);
        await Start(session);
        var result = (RdpClipboardFileList)await session.ReadEventAsync();
        if (result.Success || result.Files.Count != 0 || result.FailureCode != code ||
            result.ToString().Contains("synthetic-only")) throw new Exception("Unexpected file list result");
        await Continued(session);
        McsTests.Check(true, $"Clipboard rejects the entire list without a session failure ({code})");
    }

    private static async Task RangeFailure(int flags, byte[] bytes, string code)
    {
        await using var session = Open(List(), Pdu(9, flags, [1,0,0,0,..bytes]),
            Pdu(9,1,[2,0,0,0,5,6,7]), Files);
        await Start(session);
        var file = ((RdpClipboardFileList)await session.ReadEventAsync()).Files.Single();
        using var output = new MemoryStream();
        using var download = new RdpClipboardDownload(file, output);
        await download.RequestNextAsync(session, 2);
        var part = (RdpClipboardFileChunk)await session.ReadEventAsync();
        if (part.Success || !part.Data.IsEmpty || part.IsLast || part.FailureCode != code || part.Offset != 0)
            throw new Exception("Rejected range returned data");
        try { await download.AppendAsync(part); throw new Exception("Failed range committed"); }
        catch (InvalidDataException) { }
        if (output.Length != 0 || download.Complete) throw new Exception("Incomplete download marked as complete");
        await session.RequestClipboardFileChunkAsync(file, 0);
        if (await session.ReadEventAsync() is not RdpClipboardFileChunk { IsLast:true, Data.Length:3, FailureCode:null })
            throw new Exception("Subsequent range unavailable");
        await Continued(session);
        McsTests.Check(true, $"Clipboard range fails without delivering bytes, new request succeeds ({code})");
    }

    private static async Task Fatal(byte[] response, int type, string check)
    {
        await using var session = Open(List(), response);
        await Start(session);
        var file = ((RdpClipboardFileList)await session.ReadEventAsync()).Files.Single();
        await session.RequestClipboardFileChunkAsync(file, 0);
        try { await session.ReadEventAsync(); throw new Exception("Unmatched message accepted"); }
        catch (RdpException ex) when (ex.Error == RdpError.InvalidMessage)
        {
            var report = session.FailureReport;
            McsTests.Check(report is { Channel:"Clipboard", Receive:"VirtualChannel", Command:null, Codec:null } &&
                report.MessageType == type && report.Check == check && ReferenceEquals(report, ex.FailureReport) &&
                !report.ToJson().Contains("synthetic-only") && !ex.Message.Contains("synthetic-only") &&
                ex.Message.Contains("Check=" + check), $"Clipboard protocol diagnostic is specific and redacted ({check})");
        }
    }

    internal static async Task RunAsync()
    {
        foreach (int padding in new[]{0,4,12})
        {
            await using var session = Open(List(padding), Pdu(9,1,[1,0,0,0,42]), Pdu(9,1,[2,0,0,0,43,44]), Files);
            await Start(session);
            var list = (RdpClipboardFileList)await session.ReadEventAsync();
            if (!list.Success || list.FailureCode != null || list.Files.Single().Size != 3) throw new Exception("File descriptor lost");
            using var output = new MemoryStream();
            using var download = new RdpClipboardDownload(list.Files.Single(), output);
            for (int i = 0; i < 2; i++)
            {
                await download.RequestNextAsync(session);
                await download.AppendAsync((RdpClipboardFileChunk)await session.ReadEventAsync());
            }
            await Continued(session);
            McsTests.Check(download.Complete && output.ToArray().AsSpan().SequenceEqual(new byte[]{42,43,44}),
                $"Single remote file with {padding} zero fill bytes and short first range");
        }
        var dirty = List(4);
        dirty[^1] = 1;
        await ListFailure(dirty, "FileListPadding");
        await ListFailure(List(1), "FileListLength");
        await ListFailure(List(16), "FileListLength");
        await ListFailure(Pdu(5,1,[1,0,0,0]), "FileListLength");
        await ListFailure(Pdu(5,1,[129,0,0,0]), "FileListCount");
        await ListFailure(List(4,"../synthetic-only.txt"), "FileName");
        await ListFailure(List(0,attributes:0x10), "FileDescriptor");
        await ListFailure(Pdu(5,2,[]), "RemoteRejected");
        var pair = Pdu(5,1,[2,0,0,0,..List()[12..],..List(4)[12..]]);
        await ListFailure(pair, "FileName");
        await RangeFailure(1, [], "EmptyRange");
        await RangeFailure(1, [1,2,3], "RangeLength");
        await RangeFailure(2, [], "RemoteRejected");
        await Fatal(Pdu(9,1,[2,0,0,0,.."synthetic-only"u8]), 9, "ClipboardFileResponse");
        await Fatal([..Pdu(9,1,[1,0,0,0]),.."synthetic-only"u8], 9, "ClipboardLength");
        await Fatal([9,0,1,0], 9, "ClipboardHeader");
    }
}
