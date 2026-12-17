using System.Buffers.Binary;

namespace SuirenSDK.RDP;

/// <summary>Streaming PCM16 mono/stereo conversion with rational sample timing. A box filter
/// integrates source samples over each output period. Use one instance per stream and direction.
/// Intended for voice; higher fidelity music playback can use an application resampler instead.</summary>
public sealed class RdpPcmConverter
{
    public RdpPcmFormat Input { get; }
    public RdpPcmFormat Output { get; }
    private long left, right;
    private int filled;

    public RdpPcmConverter(RdpPcmFormat input, RdpPcmFormat output)
    {
        static RdpPcmFormat Check(RdpPcmFormat value) =>
            value is { Channels:1 or 2, SampleRate:>=8000 and <=48000 }
                ? value : throw new ArgumentException("Expected mono/stereo PCM at 8 to 48 kHz.");
        Input = Check(input);
        Output = Check(output);
    }

    public byte[] Convert(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length > 1024*1024 || pcm.Length % Input.BytesPerFrame != 0)
            throw new ArgumentException("Supply complete PCM frames up to one MiB.");
        long frames = ((long)(pcm.Length/Input.BytesPerFrame)*Output.SampleRate + filled)/Input.SampleRate;
        byte[] result = new byte[checked((int)frames * Output.BytesPerFrame)];
        int offset = 0;
        for (int pos=0;pos<pcm.Length;pos+=Input.BytesPerFrame)
        {
            int a=BinaryPrimitives.ReadInt16LittleEndian(pcm[pos..]);
            int b=Input.Channels==2 ? BinaryPrimitives.ReadInt16LittleEndian(pcm[(pos+2)..]) : a;
            int remaining = Output.SampleRate;
            while (remaining>0)
            {
                int n = Math.Min(remaining,Input.SampleRate-filled);
                left += (long)a*n;
                right += (long)b*n;
                remaining-=n;
                filled+=n;
                if (filled!=Input.SampleRate) continue;
                if (Output.Channels==1)
                    BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(offset),(short)((left+right)/(2*filled)));
                else
                {
                    BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(offset),(short)(left/filled));
                    BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(offset+2),(short)(right/filled));
                }
                offset+=Output.BytesPerFrame;
                Reset();
            }
        }
        return result;
    }

    /// <summary>Discard the partial output frame before switching sources.</summary>
    public void Reset() { left=right=filled=0; }
}
