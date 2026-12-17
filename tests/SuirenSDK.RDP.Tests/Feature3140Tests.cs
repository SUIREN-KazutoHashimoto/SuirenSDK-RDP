using SuirenSDK.RDP;

internal static class Feature3140Tests
{
    internal static void Run()
    {
        byte[] samples=[0xff,0x7f,0,0x80,0,0x20];
        RdpPcmGain.Apply(samples,2);
        McsTests.Check(samples.AsSpan().SequenceEqual(new byte[]{255,127,0,128,0,64}),"Signed gain saturates both channels without overflow");
        var queue=new RdpAudioPlayout {Muted=true};
        var first=new RdpAudioBlock(new(8000,1),samples);
        McsTests.Check(queue.TryQueue(first) && !queue.TryQueue(first),"Duplicate audio block rejected");
        McsTests.Check(queue.TryTake(out var output,true) && output.Block==first && output.Pcm.Span.IndexOfAnyExcept((byte)0)<0 && first.Pcm.Span[0]==255,"Muted playback preserves original confirmation identity");
        for(int n=0;n<32;n++) if(!queue.TryQueue(new RdpAudioBlock(new(8000,1),new byte[1600]))) throw new Exception();
        McsTests.Check(!queue.TryQueue(first) && queue.TargetDelay.TotalMilliseconds is >=20 and <=200,"Adaptive queue and latency bounded");
        queue.Reset();
        McsTests.Check(queue.Count==0 && queue.TargetDelay.TotalMilliseconds==20,"Renegotiation discards stale audio");
        try { RdpPcmGain.Apply(samples,double.NaN); throw new Exception(); } catch(ArgumentException){}
        var down=new RdpPcmConverter(new(16000,2),new(8000,1));
        McsTests.Check(down.Convert(new byte[]{1,0,3,0}).Length==0 &&
            down.Convert(new byte[]{5,0,7,0}).SequenceEqual(new byte[]{4,0}),"PCM box filter combines stereo across packets");
        var up=new RdpPcmConverter(new(44100,1),new(48000,2));
        byte[] wave=Enumerable.Range(0,882).Select(v=>(byte)v).ToArray();
        var joined=up.Convert(wave);
        up.Reset();
        var pieces=wave.Chunk(14).SelectMany(p=>up.Convert(p)).ToArray();
        McsTests.Check(joined.Length==480*4 && joined.SequenceEqual(pieces) && joined[0]==joined[2] && joined[1]==joined[3],
            "PCM mono expansion and 44.1 to 48 kHz duration independent of packet boundaries");
        try{up.Convert(new byte[1]);throw new Exception();} catch(ArgumentException){McsTests.Check(true,"Partial PCM frame rejected");}
    }
}
