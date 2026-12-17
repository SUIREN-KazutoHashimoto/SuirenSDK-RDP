namespace SuirenSDK.RDP;

public enum RdpContactPhase { Down, Update, Up, Cancel }
[Flags]
public enum RdpPenButtons { None=0, Barrel=1, Eraser=2, Inverted=4 }

public readonly record struct RdpContact(byte Id, int X, int Y, RdpContactPhase Phase, int? Pressure = null)
{
    /// <summary>Pen-only optional state. Use None to explicitly release all buttons.</summary>
    public RdpPenButtons? Buttons { get; init; }
    public int? Rotation { get; init; }
    public int? TiltX { get; init; }
    public int? TiltY { get; init; }
}
public sealed record RdpTouchReady(bool SupportsPen, int MaximumContacts) : RdpEvent;
public sealed record RdpTouchSuspended : RdpEvent;

public sealed partial class RdpSession
{
    private readonly TouchInput? touch;
    public ValueTask SendTouchFrameAsync(IReadOnlyList<RdpContact> contacts,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        if (contacts.Count is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(contacts));
        return SendContacts(contacts.ToArray(),false,token);
    }
    public ValueTask SendPenAsync(RdpContact contact,CancellationToken token=default) =>
        SendContacts([contact],true,token);

    private async ValueTask SendContacts(RdpContact[] contacts,bool pen,CancellationToken token)
    {
        if (touch == null || ViewOnly) throw new RdpException(RdpError.Unsupported);
        await SendChannelMessageAsync("drdynvc",()=>touch.Frame(contacts,pen,Info),token).ConfigureAwait(false);
        Volatile.Write(ref lastInput,System.Diagnostics.Stopwatch.GetTimestamp());
    }
}

/// <summary>Call from a single local IME event loop. Never buffers pre-edit strings.</summary>
public sealed class RdpImeComposition
{
    public bool IsComposing { get; private set; }
    public void Begin() => IsComposing=true;
    public void Cancel() => IsComposing=false;
    public ValueTask CommitAsync(RdpSession session,string result,CancellationToken token=default)
    {
        if (!IsComposing) throw new InvalidOperationException("Composition has ended.");
        IsComposing=false;
        return session.SendCommittedTextAsync(result,token);
    }
}

// MS-RDPEI 2.2.3. Negotiate v1.0.1 or v2.0 with timestamp injection disabled.
internal sealed class TouchInput
{
    internal uint? Channel { get; private set; }
    private bool ready, suspended, pen;
    private int fingers, stylus;
    private static InvalidDataException Bad() => new("Invalid touch channel state.");

    internal byte[][]? Route(byte[] data,Queue<RdpEvent> events,uint? display,uint? audio,uint? gfx)
    {
        var p=new PacketReader(data);
        int header=p.Byte(), command=header>>4;
        uint id=(header & 3) switch {0=>(uint)p.Byte(),1=>(uint)p.U16(),2=>p.U32(),_=>throw Bad()};
        if(command==1)
        {
            if(id==Channel || id==display || id==audio || id==gfx) throw Bad();
            if(!p.Take(p.Remaining).Span.SequenceEqual("Microsoft::Windows::RDS::Input\0"u8)) return null;
            bool available=Channel==null;
            if(available) Channel=id;
            return [RdpWire.Build(w=>{DisplayControl.Prefix(w,1,id); w.Write(available?0u:0xc0000001u);})];
        }
        if(id!=Channel) return null;
        if(command==4)
        {
            p.End();
            Channel=null; ready=suspended=pen=false; fingers=stylus=0;
            events.Enqueue(new RdpTouchSuspended());
            return [RdpWire.Build(w=>DisplayControl.Prefix(w,4,id))];
        }
        if(command!=3) throw Bad();
        int size=p.Remaining, kind=p.U16();
        if(p.U32()!=size) throw Bad();
        if(kind==1 && !ready)
        {
            uint version=p.U32();
            if(version is not (0x10001 or 0x20000 or 0x30000)) throw Bad();
            if(version==0x30000 && p.Remaining==4) p.U32();
            p.End();
            pen=version>=0x20000;
            ready=true;
            events.Enqueue(new RdpTouchReady(pen,10));
            return [Packet(2,w=>{ w.Write(2u); w.Write(pen?0x20000u:0x10001u); w.U16(10); })];
        }
        if(!ready) throw Bad();
        if(kind==6) { p.Byte(); p.End(); return []; }
        p.End();
        if(kind==4 && !suspended)
        {
            suspended=true; fingers=stylus=0; events.Enqueue(new RdpTouchSuspended()); return [];
        }
        if(kind==5 && suspended)
        {
            suspended=false; events.Enqueue(new RdpTouchReady(pen,10)); return [];
        }
        throw Bad();
    }

    private byte[] Packet(int kind,Action<BinaryWriter> write)
    {
        var payload=RdpWire.Build(write);
        return RdpWire.Build(w=>
        {
            DisplayControl.Prefix(w,3,Channel!.Value);
            w.U16(kind); w.Write(6+payload.Length); w.Write(payload);
        });
    }

    internal byte[] Frame(RdpContact[] contacts,bool isPen,RdpSessionInfo info)
    {
        if (!ready || suspended || (isPen && !pen)) throw new InvalidOperationException("Touch or pen unavailable.");
        if(contacts.Length<1 || contacts.Length>(isPen?1:10)) throw new ArgumentException("Invalid contact count.");
        int prior=isPen?stylus:fingers, seen=0, next=0;
        var packet=Packet(isPen?8:3,w=>
        {
            w.Write((byte)0); w.Write((byte)1); w.Write((byte)contacts.Length); w.Write((byte)0);
            foreach(var c in contacts)
            {
                if(c.Id>=(isPen?1:10) || (uint)c.X>=info.Width || (uint)c.Y>=info.Height ||
                    c.Pressure is < 0 or > 1024) throw new ArgumentOutOfRangeException(nameof(contacts));
                int bit=1<<c.Id;
                if ((seen & bit)!=0 || ((prior & bit)==0)!=(c.Phase==RdpContactPhase.Down))
                    throw new ArgumentException("Invalid contact sequence.");
                seen|=bit;
                if(c.Phase is RdpContactPhase.Down or RdpContactPhase.Update) next|=bit;
                int flags=c.Phase switch
                {
                    RdpContactPhase.Down=>25, RdpContactPhase.Update=>26, RdpContactPhase.Up=>4,
                    RdpContactPhase.Cancel=>36, _=>throw new ArgumentOutOfRangeException(nameof(contacts))
                };
                int penFields = (c.Buttons.HasValue ? 1 : 0) | (c.Rotation.HasValue ? 4 : 0) |
                    (c.TiltX.HasValue ? 8 : 0) | (c.TiltY.HasValue ? 16 : 0);
                if ((!isPen && penFields!=0) || c.Rotation is < 0 or > 359 || c.TiltX is < -90 or > 90 ||
                    c.TiltY is < -90 or > 90 || c.Buttons is { } buttons && (uint)buttons>7)
                    throw new ArgumentOutOfRangeException(nameof(contacts));
                w.Write(c.Id);
                w.Write((byte)(penFields | (c.Pressure.HasValue ? (isPen?2:4) : 0)));
                Number(w,c.X,true); Number(w,c.Y,true); Number(w,flags,false);
                if(c.Buttons.HasValue) w.Write((byte)c.Buttons.Value);
                if(c.Pressure.HasValue) Number(w,c.Pressure.Value,false);
                if(c.Rotation.HasValue) ShortNumber(w,c.Rotation.Value,false);
                if(c.TiltX.HasValue) ShortNumber(w,c.TiltX.Value,true);
                if(c.TiltY.HasValue) ShortNumber(w,c.TiltY.Value,true);
            }
        });
        if((prior & ~seen)!=0) throw new ArgumentException("A frame omitted an active contact.");
        if(isPen) stylus=next; else fingers=next;
        return packet;
    }
    // TWO_BYTE_SIGNED_INTEGER and TWO_BYTE_UNSIGNED_INTEGER (MS-RDPEI 2.2.2.1-2).
    private static void ShortNumber(BinaryWriter w,int value,bool signed)
    {
        int magnitude=Math.Abs(value), sign=value<0?64:0;
        if(magnitude<(signed?64:128)) w.Write((byte)(sign|magnitude));
        else { w.Write((byte)(128|sign|(magnitude>>8))); w.Write((byte)magnitude); }
    }
    // Positive subrange of the signed and unsigned variable-width integers.
    private static void Number(BinaryWriter w,int value,bool signed)
    {
        if(value<(signed?32:64)) w.Write((byte)value);
        else { w.Write((byte)(0x40 | value>>8)); w.Write((byte)value); }
    }
}
