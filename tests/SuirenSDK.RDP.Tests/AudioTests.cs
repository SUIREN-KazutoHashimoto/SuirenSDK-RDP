using SuirenSDK.RDP;
using static ChannelTests;

internal static class AudioTests
{
    internal static async Task RunAsync()
    {
        var options = new RdpClientOptions { EnableAudioInput = true, EnableAudioOutput = true };
        McsTests.Check(new RdpClientOptions().ChannelNames.Length == 0 &&
            options.ChannelNames.SequenceEqual(["drdynvc", "rdpsnd"]) &&
            (options with { EnableAudioOutput = false, EnableDisplayControl = true }).ChannelNames.SequenceEqual(["drdynvc"]),
            "Audio channels require independent opt-in and reuse the DVC transport");
        byte[] format = Convert.FromHexString("0100020080BB000000EE0200040010000000");
        byte[] formats = [7, 0, 38, 0, .. new byte[14], 1, 0, 0, 8, 0, 0, .. format];
        byte[] modern = [13, 0, 16, 0, 42, 0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0, 2, 3, 4, 5];
        byte[] info = [2, 0, 16, 0, 43, 0, 0, 0, 3, 0, 0, 0, 9, 8, 7, 6];
        var stream = new ScriptedStream([
            .. Indication(1008, formats), .. Indication(1008, [6, 0, 4, 0, 44, 0, 4, 0]),
            .. Indication(1008, modern), .. Indication(1008, info), .. Indication(1008, [0, 0, 0, 0, 5, 4, 3, 2]),
            .. Indication(1008, [1, 0, 0, 0]), .. Indication(1009, [0x50, 0, 1, 0]),
            .. Indication(1009, [0x10, 8, .. "AUDIO_INPUT\0"u8]),
            .. Indication(1009, [0x30, 8, 1, 2, 0, 0, 0]),
            .. Indication(1009, [0x20, 8, 27, 2, 1, 0, 0, 0]),
            .. Indication(1009, [0x30, 8, 0, 0, 0, 0, .. format]),
            .. Indication(1009, [0x30, 8, 3, 0, 2, 0, 0, 0, 0, 0, 0]),
            .. Indication(1009, [0x30, 8, 7, 0, 0, 0, 0]), .. Indication(1009, [0x40, 8])]);
        var mcs = new McsConnection(stream, 1010, 1007)
            { Channels = new Dictionary<string, int> { ["rdpsnd"] = 1008, ["drdynvc"] = 1009 } };
        await using var session = new RdpSession(new(mcs, 1, 1002, new(800, 600, 16)), new(mcs), options: options);
        var ready = (RdpAudioOutputReady)await session.ReadEventAsync();
        McsTests.Check(ready.Formats.Single() == new RdpPcmFormat(48000, 2) && stream.Sent.Count == 2 &&
            stream.Sent[0].AsSpan()[^18..].SequenceEqual(format) && stream.Sent[1][^8] == 12,
            "RDPSND 48 kHz PCM stereo and quality negotiation");
        var a = (RdpAudioBlock)await session.ReadEventAsync();
        var b = (RdpAudioBlock)await session.ReadEventAsync();
        McsTests.Check(stream.Sent.Count == 3 && a.Pcm.Span.SequenceEqual(new byte[] { 2, 3, 4, 5 }) &&
            b.Pcm.Span.SequenceEqual(new byte[] { 9, 8, 7, 6, 5, 4, 3, 2 }), "Training, Wave2 and split Wave delivery before acknowledgement");
        try { await session.ConfirmAudioAsync(b); throw new Exception(); } catch (InvalidOperationException) { }
        await session.ConfirmAudioAsync(a);
        await session.ConfirmAudioAsync(b);
        McsTests.Check(stream.Sent[3][^2] == 2 && stream.Sent[4][^2] == 3 &&
            await session.ReadEventAsync() is RdpAudioOutputClosed, "Confirm played blocks once in order");
        var active = (RdpAudioInputReady)await session.ReadEventAsync();
        McsTests.Check(active.PacketBytes == 2048 && active.Format == a.Format &&
            stream.Sent[^4].AsSpan()[^3..].SequenceEqual(new byte[] { 0x30, 8, 5 }) &&
            stream.Sent[^3][^27] == 2 && stream.Sent[^2][^5] == 7 && stream.Sent[^1][^5] == 4,
            "AUDIO_INPUT version, fragmented format negotiation and open response");
        int before = stream.Sent.Count;
        try { await session.SendAudioAsync(active, new byte[1]); throw new Exception(); } catch (ArgumentException) { }
        await session.SendAudioAsync(active, new byte[active.PacketBytes]);
        McsTests.Check(stream.Sent.Count == before + 3 && stream.Sent[^3][^1] == 5 &&
            stream.Sent[^2].AsSpan()[^1594..][..5].SequenceEqual(new byte[] { 0x24, 8, 1, 8, 6 }) &&
            stream.Sent[^1][^461] == 0x30, "Application PCM packet follows DATA_INCOMING and uses DVC DATA_FIRST and DATA");
        _ = (RdpAudioInputReady)await session.ReadEventAsync();
        try { await session.SendAudioAsync(active, new byte[2048]); throw new Exception(); }
        catch (InvalidOperationException) { McsTests.Check(session.IsActive, "Reject stale audio input after format change"); }
        McsTests.Check(await session.ReadEventAsync() is RdpAudioInputClosed && session.IsActive,
            "Audio channel shutdown leaves graphics active");
        var receiver = new AudioOutput();
        var events = new Queue<RdpEvent>();
        receiver.Process(formats, events);
        modern[2] = 15;
        try { receiver.Process(modern[..^1], events); throw new Exception(); }
        catch (InvalidDataException) { McsTests.Check(true, "Reject unaligned PCM frames"); }
    }
}
