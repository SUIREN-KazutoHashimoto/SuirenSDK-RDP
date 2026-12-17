using SuirenSDK.RDP;

internal static class Feature3180Tests
{
    internal static async Task Run()
    {
        string[] names = ["APP.Demo"];
        var allow = new RdpApplicationChannels(names);
        names[0] = "APP.Other";
        var options = new RdpClientOptions { ApplicationChannels = allow };
        options.Validate();
        McsTests.Check(allow.Names[0]=="APP.Demo" && options.ChannelNames.SequenceEqual(["drdynvc"]),"DVC registry freezes approved names");
        foreach (var unsafeName in new[]{"rail","APP.\0test","Microsoft::Windows::RDS::DisplayControl"})
        {
            try { _ = new RdpApplicationChannels(unsafeName); throw new Exception(); } catch (ArgumentException) {}
        }
        try { (options with {ViewOnly=true}).Validate(); throw new Exception(); } catch(ArgumentException) {}
        var router = new ApplicationChannels(allow);
        Queue<RdpEvent> events = new();
        byte[] create = [0x10,9,.."APP.Demo\0"u8];
        McsTests.Check(router.Route([0x10,3,.."APP.Other\0"u8],events)![0][^1] != 0 && events.Count==0,
            "DVC declines unregistered names without callbacks");
        try { router.Route(create,events,9); throw new Exception(); } catch(InvalidDataException) {}
        router.Route(create,events);
        var handle = (RdpApplicationChannelOpened)events.Dequeue();
        var data = new byte[65536]; data[^1]=9;
        var packets = router.Send(handle,data);
        foreach (var packet in packets) router.Route(packet,events);
        McsTests.Check(packets.Length>1 && events.Dequeue() is RdpApplicationData message &&
            message.Data.Span.SequenceEqual(data) && !message.ToString().Contains("Demo"),"DVC fragment roundtrip with size bound");
        router.Route([0x40,9],events);
        router.Route(create,events);
        try { router.Send(handle,data); throw new Exception(); }
        catch(InvalidOperationException) { McsTests.Check(true,"DVC stale handle rejected after reopen"); }
        var stream = new ScriptedStream([..ChannelTests.Indication(1008,[0x50,0,1,0]),
            ..ChannelTests.Indication(1008,create),..ChannelTests.Indication(1008,[0x30,9,5]),
            ..ChannelTests.Indication(1008,[0x40,9])]);
        var connection = new McsConnection(stream,1010,1007){ Channels = new Dictionary<string,int>{{"drdynvc",1008}} };
        await using var session = new RdpSession(new(connection,1,1002,new(800,600,16)),new(connection),options:options);
        var opened = (RdpApplicationChannelOpened)await session.ReadEventAsync();
        await session.SendApplicationDataAsync(opened,new byte[]{7});
        McsTests.Check(await session.ReadEventAsync() is RdpApplicationData { Data.Length:1 } &&
              await session.ReadEventAsync() is RdpApplicationChannelClosed closed && ReferenceEquals(closed.Channel,opened) &&
              stream.Sent.Count==4,"Session custom DVC negotiation, reply, data and closure");
    }
}
