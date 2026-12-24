using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SuirenSDK.RDP;

public sealed record RdpSessionInfo(int Width, int Height, int BitsPerPixel)
{
    public string SecurityProtocol => "TLS + CredSSP (HYBRID)";
    public bool SupportsUnicodeInput { get; init; }
    public IReadOnlyList<RdpMonitorBounds> Monitors { get; init; } = Array.Empty<RdpMonitorBounds>();
    public bool SupportsExtendedMouse { get; init; }
    public bool SupportsHorizontalWheel { get; init; }
    public bool SupportsScanCodes => true;
    public bool ReceivePointerUpdates { get; init; }
    public int MaxFastPathUpdateBytes { get; init; }
    public bool DrawingOrdersEnabled { get; init; }
    public bool SupportsRefreshRect { get; init; }
}

internal sealed record ActiveShare(McsConnection Mcs, uint Id, int ServerId, RdpSessionInfo Info)
{
    internal int ChannelChunkSize { get; init; } = ChannelAssembly.DefaultChunk;
    internal ValueTask SendDataAsync(byte type, byte[] payload, CancellationToken token) =>
        Mcs.SendAsync(SessionActivation.ControlHeader(7, Mcs.UserId, RdpWire.Build(w =>
        {
            w.Write(Id); w.Write((byte)0); w.Write((byte)1);
            w.U16(payload.Length + 18); w.Write(type); w.Write((byte)0); w.U16(0); w.Write(payload);
        })), token);

    // Before Demand Active no share ID is available to validate. Recognize
    // only the exact, uncompressed, zero-source Set Error Info structure.
    internal static bool EarlyErrorInfo(ReadOnlyMemory<byte> data)
    {
        if (data.Length != 22 || !data.Span[..6].SequenceEqual((ReadOnlySpan<byte>)[22, 0, 0x17, 0, 0, 0]) ||
            !data.Span.Slice(14, 4).SequenceEqual((ReadOnlySpan<byte>)[47, 0, 0, 0])) return false;
        uint code = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Span[18..]);
        if (code != 0) throw new RdpException(code);
        return true;
    }

    internal (int Type, PacketReader Body) ReadData(ReadOnlyMemory<byte> pdu)
    {
        var p = new PacketReader(pdu);
        if (p.U16() != pdu.Length) throw new InvalidDataException("Invalid share PDU length.");
        int kind = p.U16();
        int source = p.U16();
        if (kind != 0x17 || p.U32() != Id) throw new InvalidDataException("Unexpected share or data PDU.");
        p.Take(2); p.U16(); // padding, stream priority, advisory uncompressed length
        int type = p.Byte();
        // MS-RDPBCGR 2.2.12.1 and 2.2.5.1.1: Monitor Layout and Set Error Info use
        // pduSource zero. Also handle servers using the normal MCS server ID for these.
        if (source != ServerId && !(source == 0 && type is 55 or 47))
            throw new InvalidDataException("Unexpected share source.");
        if (p.Byte() != 0 || p.U16() != 0) throw new RdpUnsupportedException("Bulk compression was not negotiated.");
        if (type == 47)
        {
            uint code = p.U32();
            p.End();
            if (code != 0) throw new RdpException(code);
        }
        return (type, p);
    }
}

// One MCS indication may contain several complete Share Control PDUs.
internal sealed class ShareReader(McsConnection mcs)
{
    private ReadOnlyMemory<byte> pending;
    private int inactiveFrames;
    private readonly Queue<(bool FastPath, ReadOnlyMemory<byte> Payload, int Channel)> earlyUpdates = new();

    internal void Clear()
    {
        pending = default;
        inactiveFrames = 0;
        earlyUpdates.Clear();
    }

    internal async ValueTask<ReadOnlyMemory<byte>> ReadDemandAsync(CancellationToken token)
    {
        for (int n = 0; n < 4; n++)
        {
            if (pending.IsEmpty) pending = await mcs.ReceiveAsync(token).ConfigureAwait(false);
            var data = TakeShare();
            if (ActiveShare.EarlyErrorInfo(data)) continue;
            if (!ConnectionBroker.IsReferral(data)) return data;
            ConnectionBroker.Parse(data);
        }
        throw new InvalidDataException("Excess broker notices.");
    }

    internal async ValueTask<ReadOnlyMemory<byte>> NextActivationAsync(CancellationToken token, bool awaitingDemand = false)
    {
        // Do not expose graphics until the complete server activation sequence is validated.
        while (true)
        {
            var (fastPath, payload, channel) = await ReadOneAsync(token).ConfigureAwait(false);
            if (!fastPath && channel == 0) return payload;
            if (earlyUpdates.Count + inactiveFrames >= 32) throw new InvalidDataException("Too many updates during activation.");
            // MS-RDPBCGR 3.2.5.5.1: graphics are disabled after Deactivate All.
            // A frame preceding the next Demand Active cannot describe the new desktop.
            // Keep the wire frame limit and preserve channel traffic in arrival order.
            if (awaitingDemand && fastPath)
            {
                inactiveFrames++;
                continue;
            }
            earlyUpdates.Enqueue((fastPath, payload, channel)); // 32 frames of less than 32 KiB each
        }
    }

    internal ValueTask<(bool FastPath, ReadOnlyMemory<byte> Payload, int Channel)> NextOutputAsync(CancellationToken token)
    {
        inactiveFrames = 0;
        return earlyUpdates.TryDequeue(out var early) ? ValueTask.FromResult(early) : ReadOneAsync(token);
    }

    private async ValueTask<(bool FastPath, ReadOnlyMemory<byte> Payload, int Channel)> ReadOneAsync(CancellationToken token)
    {
        if (pending.IsEmpty)
        {
            bool fastPath;
            byte[] frame;
            if (mcs.Tunnel is { Ready: true } tunnel)
            {
                (fastPath, frame, bool side) = await tunnel.NextAsync(mcs.Stream, token).ConfigureAwait(false);
                if (side) { mcs.Traffic.Receive(frame.Length); return (false, frame, -1); }
            }
            else (fastPath, frame) = await RdpWire.ReadFrameAsync(mcs.Stream, token, allowFastPath: true).ConfigureAwait(false);
            if (fastPath) { mcs.Traffic.Receive(frame.Length); return (true, frame, 0); }
            var data = mcs.ParseIndication(frame, out int channel);
            if (channel != mcs.IoChannel) return (false, data, channel);
            pending = data;
        }
        return (false, TakeShare(), 0);
    }

    private ReadOnlyMemory<byte> TakeShare()
    {
        var r = new PacketReader(pending);
        int length = r.U16();
        if (length < 6 || length > pending.Length) throw new InvalidDataException("Invalid share boundary.");
        var pdu = pending[..length];
        pending = pending[length..];
        return pdu;
    }
}

internal static class SessionActivation
{
    internal static async Task<(ActiveShare Share, ShareReader Reader)> OpenAsync(McsConnection mcs,
        RdpClientOptions options, IPAddress address, CancellationToken token, IProgress<RdpStage>? progress = null, string licenseUser = "")
    {
        await mcs.SendAsync(ClientInfo(options, address), token).ConfigureAwait(false);
        progress?.Report(RdpStage.ClientInfoSent);
        var license = await mcs.ReceiveAsync(token).ConfigureAwait(false);
        if (ConnectionBroker.IsReferral(license))
        {
            ConnectionBroker.Parse(license);
            license = await mcs.ReceiveAsync(token).ConfigureAwait(false);
        }
        if (options.Licensing is not null && license.Length >= 8 && license.Span[4] == 1)
            await RdsLicensing.ExchangeAsync(mcs, license, options, licenseUser, token).ConfigureAwait(false);
        else RequireValidLicense(license);
        progress?.Report(RdpStage.LicenseAccepted);
        var reader = new ShareReader(mcs);
        var demand = await reader.ReadDemandAsync(token).ConfigureAwait(false);
        return (await ActivateAsync(mcs, reader, options, demand, token, progress).ConfigureAwait(false), reader);
    }

    // Both an initial activation and a server-initiated reactivation must reach Font Map.
    internal static async Task<ActiveShare> ActivateAsync(McsConnection mcs, ShareReader reader,
        RdpClientOptions options, ReadOnlyMemory<byte> demand, CancellationToken token, IProgress<RdpStage>? progress)
    {
        var share = DemandActive(mcs, options, demand);
        progress?.Report(RdpStage.CapabilitiesReceived);
        await mcs.SendAsync(ConfirmActive(share, options), token).ConfigureAwait(false);
        progress?.Report(RdpStage.FastPathOutputAdvertised);
        await share.SendDataAsync(31, RdpWire.Build(w => { w.U16(1); w.U16(share.ServerId); }), token).ConfigureAwait(false);
        await share.SendDataAsync(20, [4, 0, 0, 0, 0, 0, 0, 0], token).ConfigureAwait(false); // cooperate
        await share.SendDataAsync(20, [1, 0, 0, 0, 0, 0, 0, 0], token).ConfigureAwait(false); // request control
        await share.SendDataAsync(39, [0, 0, 0, 0, 3, 0, 0x32, 0], token).ConfigureAwait(false);

        progress?.Report(RdpStage.ActivationRequestsSent);
        int stage = 0, emptyNotices = 0;
        while (stage < 4)
        {
            string check = "Frame";
            int? received = null;
            RdpStage milestone;
            try
            {
                var data = await reader.NextActivationAsync(token).ConfigureAwait(false);
                check = "ShareHeader";
                if (data.Length >= 15 && data.Span[2] == 0x17 && data.Span[3] == 0) received = data.Span[14];
                var (type, body) = share.ReadData(data);
                // ERRINFO_NONE is advisory and must not count as an activation step.
                if (type == 47 && ++emptyNotices <= 4) continue;
                if (type == 55 && options.EnableDisplayControl && share.Info.Monitors.Count == 0)
                {
                    check = "MonitorLayout";
                    var bounds = MonitorLayout.Parse(body, share.Info);
                    share = share with { Info = share.Info with { Monitors = bounds } };
                    milestone = RdpStage.MonitorLayoutReceived;
                }
                else
                {
                    check = "Sequence";
                    // MS-RDPBCGR 3.2.5.3.19-22: ignore targetUser, grantId/controlId and
                    // Font Map fields. Still validate message types, actions and exact sizes.
                    switch (stage)
                    {
                        case 0 when type == 31:
                            check = "Synchronize";
                            body.Expect([1, 0]); body.U16();
                            milestone = RdpStage.ServerSynchronized;
                            break;
                        case 1 when type == 20:
                            check = "Cooperate";
                            body.Expect([4, 0]); body.Take(6);
                            milestone = RdpStage.ControlCooperated;
                            break;
                        case 2 when type == 20:
                            check = "GrantedControl";
                            body.Expect([2, 0]); body.Take(6);
                            milestone = RdpStage.ControlGranted;
                            break;
                        case 3 when type == 40:
                            check = "FontMap";
                            body.Take(8);
                            milestone = RdpStage.FontMapReceived;
                            break;
                        default: throw new InvalidDataException("Unexpected RDP activation sequence.");
                    }
                    body.End();
                    stage++;
                }
            }
            catch (InvalidDataException error)
            {
                // Only internal phase names and a one-byte PDU type can leave this boundary.
                string expected = stage switch { 0 => "Synchronize", 1 => "Cooperate", 2 => "GrantedControl", _ => "FontMap" };
                error.Data[ActivationDetail] = $"Activation={expected} Check={check} PduType={received?.ToString() ?? "unknown"}.";
                throw;
            }
            progress?.Report(milestone);
        }
        return share;
    }

    private static readonly object ActivationDetail = new();
    internal static string? Detail(InvalidDataException error) => error.Data[ActivationDetail] as string;

    private static byte[] ClientInfo(RdpClientOptions options, IPAddress address) => RdpWire.Build(w =>
    {
        w.Write(0x40u); // Basic security header: SEC_INFO_PKT inside TLS.
        w.Write(options.KeyboardLayout & 0xffff); w.Write(0x00000151u | (options.RemoteAppAlias is null ? 0u : 0x8000u) | (options.EnableAudioInput ? 0x00200000u : 0u)); // mouse, Unicode, logon notify, Windows key
        w.Write(new byte[20]); // Five empty string lengths and five UTF-16 terminators. NLA delegated credentials.
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        bool ipv6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        w.U16(ipv6 ? 23 : 2);
        WriteString(w, new IPAddress(address.GetAddressBytes()).ToString(), 80);
        WriteString(w, AppContext.BaseDirectory, 512);
    });

    private static void WriteString(BinaryWriter w, string value, int limit)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(value + "\0");
        if (bytes.Length > limit) throw new ArgumentException("Client Info string exceeds the protocol limit.");
        w.U16(bytes.Length); w.Write(bytes);
    }

    internal static void RequireValidLicense(ReadOnlyMemory<byte> data)
    {
        var p = new PacketReader(data);
        if ((p.U16() & ~0x0200) != 0x80) throw new InvalidDataException("Expected licensing security header.");
        p.U16();
        if (p.Byte() != 0xff) throw new RdpUnsupportedException("Server requires a licensing exchange.");
        if ((p.Byte() & 15) is not (2 or 3) || p.U16() != data.Length - 4 ||
            p.U32() != 7 || p.U32() != 2)
            throw new RdpNegotiationException("Server did not return a valid-client license result.");
        p.U16(); p.Take(p.U16()); p.End();
    }

    private static ActiveShare DemandActive(McsConnection mcs, RdpClientOptions options, ReadOnlyMemory<byte> data)
    {
        var p = new PacketReader(data);
        if (p.U16() != data.Length || p.U16() != 0x11) throw new InvalidDataException("Expected Demand Active.");
        int source = p.U16();
        uint id = p.U32();
        int nameLength = p.U16(), capsLength = p.U16();
        p.Take(nameLength);
        var caps = new PacketReader(p.Take(capsLength));
        p.U32(); p.End(); // sessionId
        int count = caps.U16(); caps.U16();
        RdpSessionInfo? info = null;
        bool general = false, refreshRect = false;
        int inputFlags = -1, maxUpdate = 0, chunkLimit = 0;
        bool orderCapability = false, rail = false, windows = false;
        for (int i = 0; i < count; i++)
        {
            int type = caps.U16();
            var cap = new PacketReader(caps.Take(caps.U16() - 4));
            switch (type)
            {
                case 23:
                    if (options.RemoteAppAlias is not null) rail = cap.Remaining == 4 && (cap.U32() & 1) != 0;
                    break;
                case 24:
                    if (options.RemoteAppAlias is not null) windows = cap.Remaining == 7 && cap.U32() is 1 or 2;
                    break;
                case 1:
                    if (general || cap.Remaining != 20) throw new InvalidDataException("Invalid General capability.");
                    cap.Take(4); general = cap.U16() == 0x200;
                    cap.Take(12);
                    refreshRect = cap.Byte() != 0; // TS_GENERAL_CAPABILITYSET, server-only refreshRectSupport
                    cap.Byte(); // suppressOutputSupport is independent.
                    break;
                case 2:
                    if (info is not null || cap.Remaining != 24) throw new InvalidDataException("Invalid Bitmap capability.");
                    int bpp = cap.U16(); cap.Take(6);
                    int width = cap.U16(), height = cap.U16();
                    cap.Take(4);
                    if (!MonitorLayout.Fits(width, height) || bpp is not (16 or 24 or 32) ||
                        bpp > options.BitsPerPixel || cap.U16() != 1)
                        throw new RdpUnsupportedException("Unsupported negotiated desktop mode.");
                    info = new(width, height, bpp) { ReceivePointerUpdates = options.ReceivePointerUpdates };
                    break;
                case 3 when options.EnableDrawingOrders:
                    if (cap.Remaining != 84 || orderCapability) throw new InvalidDataException("Invalid Order capability.");
                    orderCapability = true;
                    break;
                case 20: // TS_VIRTUALCHANNEL_CAPABILITYSET, MS-RDPBCGR 2.2.7.1.10
                    if (chunkLimit != 0 || cap.Remaining is not (4 or 8))
                        throw new InvalidDataException("Invalid virtual channel capability.");
                    cap.U32(); // Client leaves bulk compression disabled.
                    uint chunk = cap.Remaining == 4 ? cap.U32() : ChannelAssembly.DefaultChunk;
                    if (chunk is < ChannelAssembly.DefaultChunk or > ChannelAssembly.MaxChunk)
                        throw new InvalidDataException("Invalid virtual channel chunk limit.");
                    chunkLimit = (int)chunk;
                    break;
                case 26 when options.EnableMultifragmentUpdates:
                    if (maxUpdate != 0 || cap.Remaining != 4 || cap.U32() == 0)
                        throw new InvalidDataException("Invalid Multifragment Update capability.");
                    maxUpdate = FastPathFragments.Limit;
                    break;
                case 13:
                    if (inputFlags >= 0 || cap.Remaining != 84) throw new InvalidDataException("Invalid Input capability.");
                    inputFlags = cap.U16();
                    break;
            }
        }
        caps.End();
        if (options.RemoteAppAlias is not null && (!rail || !windows))
            throw new RdpUnsupportedException("RemoteApp capabilities not available.");
        if (!general || inputFlags < 0 || (inputFlags & 1) == 0 || info is null) throw new RdpUnsupportedException("Required server capabilities missing.");
        return new(mcs, id, source, info with
        {
            MaxFastPathUpdateBytes = maxUpdate,
            DrawingOrdersEnabled = options.EnableDrawingOrders && orderCapability && info.BitsPerPixel >= 24,
            SupportsRefreshRect = refreshRect,
            SupportsUnicodeInput = (inputFlags & 0x10) != 0,
            SupportsExtendedMouse = (inputFlags & 4) != 0,
            SupportsHorizontalWheel = (inputFlags & 0x100) != 0
        }) { ChannelChunkSize = chunkLimit == 0 ? ChannelAssembly.DefaultChunk : chunkLimit };
    }

    internal static byte[] ControlHeader(int type, int source, byte[] body) => RdpWire.Build(w =>
    {
        w.U16(6 + body.Length); w.U16(0x10 | type); w.U16(source); w.Write(body);
    });

    private static byte[] ConfirmActive(ActiveShare share, RdpClientOptions options)
    {
        byte[] caps = RdpWire.Build(w =>
        {
            w.U16((share.Info.MaxFastPathUpdateBytes > 0 ? 12 : 11) + (options.RemoteAppAlias is null ? 0 : 2)); w.U16(0);
            w.U16(1); w.U16(24); // General: no bulk compression.
            w.U16(1); w.U16(3); w.U16(0x200); w.U16(0); w.U16(0);
            // MS-RDPBCGR Appendix A <24>, <25>, <36>: Windows requires both fast-path output
            // and long credentials. Also accept bitmap compression without a compression header.
            w.U16(0x0001 | 0x0004 | 0x0400); w.Write(new byte[8]);
            w.U16(2); w.U16(28); w.U16(share.Info.BitsPerPixel); w.U16(1); w.U16(1); w.U16(1);
            w.U16(share.Info.Width); w.U16(share.Info.Height); w.U16(0); w.U16(options.EnableDisplayControl ? 1 : 0);
            w.U16(1); w.Write((byte)0); w.Write((byte)(share.Info.BitsPerPixel == 32 ? 8 : 0)); // DRAW_ALLOW_SKIP_ALPHA
            w.U16(1); w.U16(0);
            w.U16(3); w.U16(88);
            w.Write(new byte[20]); w.U16(1); w.U16(20); w.U16(0); w.U16(1);
            w.U16(0); w.U16(0x2a);
            var support = new byte[32];
            if (share.Info.DrawingOrdersEnabled) support[3] = support[10] = 1; // MEMBLT, OPAQUERECT
            w.Write(support); w.Write(new byte[20]);
            w.U16(4); w.U16(40); w.Write(new byte[24]); // Non-persistent revision 1 cache.
            for (int i = 0; i < 3; i++)
            {
                w.U16(share.Info.DrawingOrdersEnabled ? DrawingOrders.Slots : 0);
                w.U16(share.Info.DrawingOrdersEnabled ? DrawingOrders.CellSize(i, share.Info.BitsPerPixel) : 0);
            }
            // Advertise 24-bit color pointers only. Omit the arbitrary-depth cache extension.
            w.U16(8); w.U16(8);
            w.U16(options.ReceivePointerUpdates ? 1 : 0);
            w.U16(options.ReceivePointerUpdates ? PointerUpdates.Slots : 0);
            w.U16(13); w.U16(88);
            w.U16(1 | (share.Info.SupportsExtendedMouse ? 4 : 0) | (share.Info.SupportsUnicodeInput ? 0x10 : 0) | (share.Info.SupportsHorizontalWheel ? 0x100 : 0));
            w.U16(0); w.Write(options.KeyboardLayout);
            options.WriteKeyboard(w);
            // Remaining MS-RDPBCGR 2.2.7.1 capability sets explicitly disable their optional features.
            w.U16(15); w.U16(8); w.Write(0u); // brush cache
            w.U16(16); w.U16(52); w.Write(new byte[48]); // glyph caches
            w.U16(17); w.U16(12); w.Write(0UL); // offscreen bitmap cache
            // Both peers must include VCChunkSize before larger chunks are allowed.
            w.U16(20); w.U16(share.ChannelChunkSize > ChannelAssembly.DefaultChunk ? 12 : 8); w.Write(0u);
            if (share.ChannelChunkSize > ChannelAssembly.DefaultChunk) w.Write(share.ChannelChunkSize);
            w.U16(12); w.U16(8); w.Write(0u); // sound
            if (options.RemoteAppAlias is not null)
            {
                w.U16(23); w.U16(8); w.Write(1u);
                w.U16(24); w.U16(11); w.Write(1u); w.Write((byte)0); w.U16(0);
            }
            if (share.Info.MaxFastPathUpdateBytes > 0)
            {
                w.U16(26); w.U16(8); w.Write((uint)share.Info.MaxFastPathUpdateBytes);
            }
        });
        return ControlHeader(3, share.Mcs.UserId, RdpWire.Build(w =>
        {
            w.Write(share.Id); w.U16(share.ServerId); w.U16(4); w.U16(caps.Length);
            w.Write("RDP\0"u8); w.Write(caps);
        }));
    }
}
