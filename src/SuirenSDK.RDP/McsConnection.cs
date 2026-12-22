using System.Formats.Asn1;
using System.Text;

namespace SuirenSDK.RDP;

internal sealed record McsConnection(Stream Stream, int UserId, int IoChannel)
{
    internal System.Net.Sockets.Socket? DirectSocket { get; init; }
    internal RdpPeerCertificate? Peer { get; init; }
    internal RemoteGuardChannel? Guard { get; init; }
    internal RdpConnectionSecurity? Security { get; init; }
    internal IReadOnlyDictionary<string, int> Channels { get; init; } = new Dictionary<string, int>();
    internal int MessageChannel { get; init; }
    internal uint Transports { get; init; }
    internal ReliableTunnel? Tunnel { get; init; }
    internal TrafficCounter Traffic { get; } = new();
    private const int UserBase = 1001;
    private enum ConnectResult { Successful = 0 }

    internal static async Task<McsConnection> OpenAsync(Stream stream, RdpClientOptions options,
        CancellationToken token, IProgress<RdpStage>? progress = null)
    {
        await RdpWire.WriteAsync(stream, ConnectInitial(options), token).ConfigureAwait(false);
        var names = options.ChannelNames;
        var ids = new int[names.Length];
        int io = ParseResponse(await RdpWire.ReadAsync(stream, token).ConfigureAwait(false), ids, out int messageId, out uint transports);
        if (!options.EnableReliableUdp) { messageId = 0; transports = 0; }
        progress?.Report(RdpStage.McsConnectConfirmed);
        await RdpWire.WriteAsync(stream, [0x04, 1, 0, 1, 0], token).ConfigureAwait(false);
        await RdpWire.WriteAsync(stream, [0x28], token).ConfigureAwait(false);
        var attach = new PacketReader(await RdpWire.ReadAsync(stream, token).ConfigureAwait(false));
        attach.Expect([0x2e, 0]);
        int encodedUser = attach.Big16();
        attach.End();
        int user = UserBase + encodedUser;
        if (user > ushort.MaxValue || user == io || user == messageId || ids.Contains(user)) throw new InvalidDataException("Invalid MCS user ID.");
        progress?.Report(RdpStage.McsUserAttached);
        foreach (int channel in new[] { user, io, messageId }.Where(c => c != 0).Concat(ids))
        {
            byte[] join = RdpWire.Build(w => { w.Write((byte)0x38); w.Big16(encodedUser); w.Big16(channel); });
            await RdpWire.WriteAsync(stream, join, token).ConfigureAwait(false);
            var confirm = new PacketReader(await RdpWire.ReadAsync(stream, token).ConfigureAwait(false));
            confirm.Expect([0x3e, 0]);
            if (confirm.Big16() != encodedUser || confirm.Big16() != channel || confirm.Big16() != channel)
                throw new InvalidDataException("MCS channel join did not match the requested channel.");
            confirm.End();
        }
        return new(stream, user, io) { MessageChannel = messageId, Transports = transports, Channels = names.Zip(ids).ToDictionary(x => x.First, x => x.Second) };
    }

    internal static byte[] ConnectInitial(RdpClientOptions options)
    {
        string name = options.Validate();
        byte[] blocks = RdpWire.Build(w =>
        {
            w.U16(0xc001); w.U16(216); w.Write(0x00080004u);
            w.U16(options.Width); w.U16(options.Height); w.U16(0xca01); w.U16(0xaa03);
            w.Write(options.KeyboardLayout); w.Write(1u);
            var clientName = new byte[32];
            Encoding.Unicode.GetBytes(name, clientName);
            w.Write(clientName);
            options.WriteKeyboard(w);
            // 32 bpp is requested via WANT_32BPP_SESSION with a 24-bit fallback.
            int depth = options.BitsPerPixel;
            w.U16(depth == 16 ? 0xca03 : 0xca04); w.U16(1); w.Write(0u);
            w.U16(Math.Min(depth, 24)); w.U16(depth switch { 16 => 2, 24 => 3, _ => 11 });
            // MS-RDPBCGR 3.3.5.7.1: the server must withhold Set Error Info unless
            // we advertise RNS_UD_CS_SUPPORT_ERRINFO_PDU in earlyCapabilityFlags.
            w.U16(0x0001 | (depth == 32 ? 2 : 0) | (options.EnableDisplayControl ? 0x40 : 0) |
                (options.EnableGraphicsPipeline ? 0x100 : 0));
            w.Write(new byte[64]); w.Write((byte)0); w.Write((byte)0); w.Write(2u);
            w.U16(0xc002); w.U16(12); w.Write(0u); w.Write(0u); // External TLS security.
            var names = options.ChannelNames;
            w.U16(0xc003); w.U16(8 + 12 * names.Length); w.Write((uint)names.Length);
            foreach (var channelName in names)
            {
                w.Write(Encoding.ASCII.GetBytes(channelName.PadRight(8, '\0')));
                w.Write(channelName == "cliprdr" ? 0x80200000u : 0x80000000u); // Show protocol for cliprdr.
            }
            if (options.CollectionName is not null || options.BrokerSessionId.HasValue)
            {
                w.U16(0xc004); w.U16(12);
                w.Write(options.BrokerSessionId.HasValue ? 0x17u : 0x15u);
                w.Write(options.BrokerSessionId.GetValueOrDefault());
            }
            if (options.EnableReliableUdp)
            {
                w.U16(0xc006); w.U16(8); w.Write(0u);
                w.U16(0xc00a); w.U16(8); w.Write(1u); // UDPFECR only
            }
        });
        byte[] conference = RdpWire.Build(w =>
        {
            w.Write(new byte[] { 0, 8, 0, 16, 0, 1, 0xc0, 0 });
            w.Write("Duca"u8); w.PerLength(blocks.Length); w.Write(blocks);
        });
        byte[] gcc = RdpWire.Build(w =>
        {
            w.Write(new byte[] { 0, 5, 0, 20, 124, 0, 1 });
            w.PerLength(conference.Length); w.Write(conference);
        });
        var ber = new AsnWriter(AsnEncodingRules.BER);
        using (ber.PushSequence(new Asn1Tag(TagClass.Application, 101, true)))
        {
            ber.WriteOctetString([1]); ber.WriteOctetString([1]); ber.WriteBoolean(true);
            Parameters(34, 2, 0, 65535);
            Parameters(1, 1, 1, 1056);
            Parameters(65535, 65535, 65535, 65535);
            ber.WriteOctetString(gcc);
        }
        return ber.Encode();

        void Parameters(int channels, int users, int tokens, int size)
        {
            using (ber.PushSequence())
                foreach (int value in new[] { channels, users, tokens, 1, 0, 1, size, 2 })
                    ber.WriteInteger(value);
        }
    }

    internal static int ParseResponse(byte[] message) => ParseResponse(message, [], out _, out _);

    private static int ParseResponse(byte[] message, int[] ids, out int messageId, out uint transports)
    {
        messageId = 0;
        transports = 0;
        bool messageSeen = false, transportsSeen = false;
        try
        {
            var reader = new AsnReader(message, AsnEncodingRules.BER);
            var response = reader.ReadSequence(new Asn1Tag(TagClass.Application, 102, true));
            if (response.ReadEnumeratedValue<ConnectResult>() != ConnectResult.Successful)
                throw new RdpNegotiationException("Server rejected MCS Connect Initial.");
            response.ReadInteger();
            var parameters = response.ReadSequence();
            for (int i = 0; i < 8; i++) parameters.ReadInteger();
            parameters.ThrowIfNotEmpty();
            var gcc = new PacketReader(response.ReadOctetString());
            response.ThrowIfNotEmpty();
            reader.ThrowIfNotEmpty();
            gcc.Expect([0, 5, 0, 20, 124, 0, 1]);
            gcc.PerLength(); // T.124 connectPDU length is ignored per MS-RDPBCGR 2.2.1.4.
            gcc.Expect([0x14]); gcc.Big16(); // conference nodeID
            gcc.Expect([1, 1, 0, 1, 0xc0, 0]);
            gcc.Expect("McDn"u8);
            var blocks = new PacketReader(gcc.Take(gcc.PerLength()));
            gcc.End();
            bool core = false, security = false;
            int channel = 0;
            while (blocks.Remaining > 0)
            {
                int type = blocks.U16();
                var block = new PacketReader(blocks.Take(blocks.U16() - 4));
                switch (type)
                {
                    case 0x0c04:
                        if (messageSeen) throw new InvalidDataException("Duplicate message channel.");
                        messageSeen = true;
                        messageId = block.U16();
                        block.End();
                        break;
                    case 0x0c08:
                        if (transportsSeen) throw new InvalidDataException("Duplicate transport block.");
                        transportsSeen = true;
                        transports = block.U32();
                        block.End();
                        break;
                    case 0x0c01:
                        if (core || block.Remaining is not (8 or 12) || block.U32() < 0x80004 ||
                            block.U32() != 3)
                            throw new InvalidDataException("Invalid GCC core settings or protocol echo.");
                        core = true;
                        break;
                    case 0x0c02:
                        if (security || block.U32() != 0 || block.U32() != 0)
                            throw new InvalidDataException("Unexpected GCC security settings under TLS.");
                        block.End();
                        security = true;
                        break;
                    case 0x0c03:
                        if (channel != 0 || (channel = block.U16()) < UserBase || block.U16() != ids.Length)
                            throw new InvalidDataException("Unexpected GCC channel assignment.");
                        for (int i = 0; i < ids.Length; i++)
                        {
                            int id = block.U16();
                            if (id < UserBase || id == channel || ids.Contains(id))
                                throw new InvalidDataException("Invalid static channel ID.");
                            ids[i] = id;
                        }
                        if ((ids.Length & 1) != 0) block.U16();
                        block.End();
                        break;
                }
            }
            if (messageId != 0 && (messageId < UserBase || channel == messageId || ids.Contains(messageId)))
                throw new InvalidDataException("Invalid MCS message channel.");
            if (!core || !security || channel == 0) throw new InvalidDataException("Incomplete GCC server settings.");
            return channel;
        }
        catch (AsnContentException e) { throw new InvalidDataException("Invalid MCS Connect Response.", e); }
    }

    internal ValueTask SendAsync(byte[] data, CancellationToken token) => SendChannelAsync(IoChannel, data, token);

    internal async ValueTask SendChannelAsync(int channel, byte[] data, CancellationToken token)
    {
        await RdpWire.WriteAsync(Stream, RdpWire.Build(w =>
        {
            w.Write((byte)0x64); w.Big16(UserId - UserBase); w.Big16(channel);
            w.Write((byte)0x70); w.PerLength(data.Length); w.Write(data);
        }), token).ConfigureAwait(false);
        Traffic.Send(data.Length);
    }

    internal async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token)
    {
        int emptyNotices = 0;
        for (int attempts = 0; attempts <= 2;)
        {
            var body = ParseIndication(await RdpWire.ReadAsync(Stream, token).ConfigureAwait(false), out int id);
            if (id == IoChannel)
            {
                if (!ActiveShare.EarlyErrorInfo(body)) return body;
                if (++emptyNotices > 4) throw new InvalidDataException("Excess empty server notices.");
                continue;
            }
            attempts++;
            if (id != MessageChannel || Tunnel is null) throw new InvalidDataException("Expected global channel.");
            var reply = await Tunnel.InitiateAsync(body, (Transports & 1) != 0, (Transports & 0x200) != 0, token)
                .ConfigureAwait(false);
            if (reply is not null) await SendChannelAsync(id, reply, token).ConfigureAwait(false);
        }
        throw new InvalidDataException("Unexpected number of multitransport requests.");
    }

    internal ReadOnlyMemory<byte> ParseIndication(ReadOnlyMemory<byte> frame)
    {
        var payload = ParseIndication(frame, out int id);
        if (id != IoChannel) throw new InvalidDataException("Expected global channel.");
        return payload;
    }

    internal ReadOnlyMemory<byte> ParseIndication(ReadOnlyMemory<byte> frame, out int id)
    {
        var pdu = new PacketReader(frame);
        int opcode = pdu.Byte();
        if (opcode == 0x21) throw new ProviderDisconnectException();
        if (opcode != 0x68) throw new InvalidDataException("Expected MCS Send Data Indication.");
        pdu.Big16(); // server initiator
        id = pdu.Big16();
        if ((id != IoChannel && (MessageChannel == 0 || id != MessageChannel) && !Channels.Values.Contains(id)) || (pdu.Byte() & 0x30) != 0x30)
            throw new RdpUnsupportedException("Unsupported channel or segmented MCS message.");
        var data = pdu.Take(pdu.PerLength());
        pdu.End();
        Traffic.Receive(data.Length);
        return data;
    }
}
