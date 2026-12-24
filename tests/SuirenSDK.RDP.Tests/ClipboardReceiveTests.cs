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

    // MS-RDPECLIP Appendix A, note 1. This trailer is outside dataLen.
    // It is unrelated to the allocation padding inside a packed file list.
    private static byte[] WithTrailer(byte[] message) => [..message, 0x81, 0x28, 0x53, 0x7f];

    private static void WriteFragments(MemoryStream wire, byte[] message)
    {
        for (int offset = 0; offset < message.Length;)
        {
            int count = Math.Min(1600, message.Length - offset);
            int flags = 0x10 | (offset == 0 ? 1 : 0) | (offset + count == message.Length ? 2 : 0);
            wire.Write(Indication(1008, message[offset..(offset + count)], flags, message.Length));
            offset += count;
        }
    }

    private static async Task LargeFile(int chunkSize, bool trailer)
    {
        // Final response splits the four trailing bytes across channel fragments.
        var file = new byte[1048576 + 1586];
        for (int i = 0; i < file.Length; i++) file[i] = (byte)(i * 17 + 7);
        byte[] list = List();
        BitConverter.GetBytes(file.Length).CopyTo(list, 80);
        using var wire = new MemoryStream();
        WriteFragments(wire, Pdu(7,0,[1,0,0,0,1,0,12,0,2,0,0,0,14,0,0,0]));
        WriteFragments(wire, Pdu(1,0,[]));
        WriteFragments(wire, Pdu(3,1,[]));
        WriteFragments(wire, Files);
        WriteFragments(wire, list);
        uint id = 0;
        for (int offset = 0; offset < file.Length; offset += chunkSize)
        {
            int count = Math.Min(chunkSize, file.Length - offset);
            byte[] response = Pdu(9,1,[..BitConverter.GetBytes(++id),..file.AsSpan(offset, count)]);
            WriteFragments(wire, trailer ? WithTrailer(response) : response);
        }
        WriteFragments(wire, Files);
        var mcs = new McsConnection(new ScriptedStream(wire.ToArray()),1010,1007)
            { Channels = new Dictionary<string,int> { ["cliprdr"] = 1008 } };
        await using var session = new RdpSession(new(mcs,1,1002,new(1912,936,32)),new(mcs),
            options: new RdpClientOptions { EnableClipboardFiles = true, BitsPerPixel = 32 });
        await Start(session);
        var descriptor = ((RdpClipboardFileList)await session.ReadEventAsync()).Files.Single();
        using var output = new MemoryStream();
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
        using var download = new RdpClipboardDownload(descriptor, output, hash);
        for (int i = 0; i < id; i++)
        {
            await download.RequestNextAsync(session, chunkSize);
            var chunk = (RdpClipboardFileChunk)await session.ReadEventAsync();
            if (!chunk.Success || chunk.Data.Length != Math.Min(chunkSize, file.Length - download.BytesWritten))
                throw new Exception("Unexpected file data boundary");
            await download.AppendAsync(chunk);
        }
        await Continued(session);
        McsTests.Check(download.Complete && download.Sha256 == hash && output.ToArray().AsSpan().SequenceEqual(file),
            $"Clipboard file over 1 MiB, {chunkSize} byte requests, trailer={trailer}, exact hash and live session");
    }

    private static async Task TrailerChecks()
    {
        foreach (int size in new[] { 65536, 1048576 })
        {
            await LargeFile(size, false);
            await LargeFile(size, true);
        }
        // Do not strip the last four bytes when they are inside dataLen.
        var list = List(4);
        BitConverter.GetBytes(4).CopyTo(list,80);
        await using (var session = Open(WithTrailer(list), WithTrailer(Pdu(9,2,[1,0,0,0])),
            Pdu(9,1,[2,0,0,0,0x81,0x28,0x53,0x7f]), WithTrailer(Files)))
        {
            await Start(session);
            var file = ((RdpClipboardFileList)await session.ReadEventAsync()).Files.Single();
            await session.RequestClipboardFileChunkAsync(file, 0);
            if (await session.ReadEventAsync() is not RdpClipboardFileChunk
                { Success:false, FailureCode:"RemoteRejected", Data.IsEmpty:true })
                throw new Exception("Failed response returned trailer bytes");
            await session.RequestClipboardFileChunkAsync(file, 0);
            var part = (RdpClipboardFileChunk)await session.ReadEventAsync();
            await Continued(session);
            McsTests.Check(part.IsLast && part.Data.Span.SequenceEqual(new byte[]{0x81,0x28,0x53,0x7f}),
                "Clipboard distinguishes file list alignment, rejected responses and real final bytes");
        }
        var response = Pdu(9,1,[1,0,0,0,42,43,44]);
        await Fatal(response[..^1], 9, "ClipboardLength");
        foreach (var count in new[]{1,3,5,8}) await Fatal([..response,..new byte[count]], 9, "ClipboardLength");
        await Fatal([9,0,1,0,255,255,255,255,1,0,0,0], 9, "ClipboardLength");
        await Fatal(WithTrailer(Pdu(9,1,[])), 9, "ClipboardFileResponse");
        await Fatal(WithTrailer(Pdu(9,1,[2,0,0,0,42])), 9, "ClipboardFileResponse");
    }

    private static async Task MaxPayload()
    {
        byte[] image = new byte[TextClipboard.MaxData];
        image[^1] = 0x27;
        using var wire = new MemoryStream();
        WriteFragments(wire, WithTrailer(Pdu(7,0,[1,0,0,0,1,0,12,0,2,0,0,0,2,0,0,0])));
        WriteFragments(wire, WithTrailer(Pdu(1,0,[])));
        WriteFragments(wire, WithTrailer(Pdu(3,1,[])));
        WriteFragments(wire, WithTrailer(Pdu(2,0,[8,0,0,0,0,0])));
        WriteFragments(wire, WithTrailer(Pdu(5,1,image)));
        var mcs = new McsConnection(new ScriptedStream(wire.ToArray()),1010,1007)
            { Channels = new Dictionary<string,int> { ["cliprdr"] = 1008 } };
        await using var session = new RdpSession(new(mcs,1,1002,new(800,600,16)),new(mcs),
            options: new RdpClientOptions { EnableClipboardImages = true });
        if (await session.ReadEventAsync() is not RdpClipboardReady ||
            await session.ReadEventAsync() is not RdpClipboardFormatsChanged { HasDib:true })
            throw new Exception("Clipboard capabilities or format list lost");
        await session.RequestClipboardDataAsync(RdpClipboardFormat.Dib);
        var result = (RdpClipboardData)await session.ReadEventAsync();
        McsTests.Check(result.Success && result.Data.Span.SequenceEqual(image),
            "Full 4 MiB clipboard payload can carry a separate four-byte trailer");
        var clip = ClipboardTransferTests.Ready(new RdpClientOptions { EnableClipboardImages = true });
        var events = new Queue<RdpEvent>();
        clip.Process(Pdu(2,0,[8,0,0,0,0,0]), events);
        clip.RequestData(RdpClipboardFormat.Dib);
        try { clip.Process(Pdu(5,1,new byte[TextClipboard.MaxData + 1]),events); throw new Exception("Payload exceeded its limit"); }
        catch (InvalidDataException)
        {
            McsTests.Check(!events.OfType<RdpClipboardData>().Any(), "Trailer allowance does not increase the payload limit");
        }
    }

    internal static async Task RunAsync()
    {
        await TrailerChecks();
        await MaxPayload();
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
