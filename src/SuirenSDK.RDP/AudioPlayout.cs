using System.Buffers.Binary;
using System.Diagnostics;

namespace SuirenSDK.RDP;

public static class RdpPcmGain
{
    /// <summary>Interleaved little-endian PCM16. A gain of zero mutes the buffer.</summary>
    public static void Apply(Span<byte> pcm,double gain)
    {
        if (!double.IsFinite(gain) || gain is < 0 or > 4 || pcm.Length%2!=0)
            throw new ArgumentException("Invalid gain or PCM16 length.");
        if (gain==1) return;
        if (gain==0) { pcm.Clear(); return; }
        for(int n=0;n<pcm.Length;n+=2)
        {
            double value=BinaryPrimitives.ReadInt16LittleEndian(pcm[n..])*gain;
            BinaryPrimitives.WriteInt16LittleEndian(pcm[n..],(short)Math.Clamp(Math.Round(value),short.MinValue,short.MaxValue));
        }
    }
}

public sealed record RdpAudioPlayback(RdpAudioBlock Block,ReadOnlyMemory<byte> Pcm,TimeSpan QueueDelay)
{
    public override string ToString()=>nameof(RdpAudioPlayback);
}

/// <summary>Per-session bounded queue. Drain on an audio timer, and confirm the original
/// blocks in order, including those deliberately discarded when switching devices.</summary>
public sealed class RdpAudioPlayout
{
    private readonly Queue<(RdpAudioBlock Block,long Arrival,double Duration)> pending = new();
    private double jitter, next, previousDuration;
    private long? previous;
    private double gain=1;
    private bool mute;
    public int Count { get { lock(pending) return pending.Count; } }
    public double Gain
    {
        get { lock(pending) return gain; }
        set
        {
            if (!double.IsFinite(value) || value is <0 or >4) throw new ArgumentOutOfRangeException(nameof(value));
            lock(pending) gain=value;
        }
    }
    public bool Muted { get { lock(pending) return mute; } set { lock(pending) mute=value; } }
    public TimeSpan TargetDelay { get { lock(pending) return TimeSpan.FromMilliseconds(Math.Min(200,20+4*jitter)); } }

    public bool TryQueue(RdpAudioBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        lock(pending)
        {
            if(pending.Count>=32 || pending.Any(p=>ReferenceEquals(p.Block,block))) return false;
            long now=Stopwatch.GetTimestamp();
            double duration=1000.0*block.Pcm.Length/block.Format.BytesPerFrame/block.Format.SampleRate;
            if(previous is long prev)
            {
                double delta=Stopwatch.GetElapsedTime(prev,now).TotalMilliseconds;
                jitter+=(Math.Min(250,Math.Abs(delta-previousDuration))-jitter)/16;
            }
            previous=now;previousDuration=duration;
            if(pending.Count==0 && now>next+Stopwatch.Frequency/20.0)
                next=now+TargetDelay.TotalSeconds*Stopwatch.Frequency;
            pending.Enqueue((block,now,duration));
            return true;
        }
    }

    public bool TryTake([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RdpAudioPlayback? playback,bool drain=false)
    {
        lock(pending)
        {
            playback=null;
            long now=Stopwatch.GetTimestamp();
            if(pending.Count==0 || !drain && now<next) return false;
            var (block,arrival,duration)=pending.Dequeue();
            next=Math.Max(next,now-Stopwatch.Frequency/50d)+Stopwatch.Frequency*duration/1000;
            byte[] copy=block.Pcm.ToArray();
            RdpPcmGain.Apply(copy,mute?0:gain);
            playback=new(block,copy,Stopwatch.GetElapsedTime(arrival,now));
            if (drain && pending.Count==0) ResetClock();
            return true;
        }
    }

    /// <summary>Forget old blocks on channel close or format renegotiation.</summary>
    public void Reset() { lock(pending) { pending.Clear(); ResetClock(); } }
    private void ResetClock() { previous=null; previousDuration=next=jitter=0; }
}
