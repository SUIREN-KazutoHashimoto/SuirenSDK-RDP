using System.Buffers.Binary;
using System.Text;
using SuirenSDK.RDP;

internal static class McsTests
{
    // BER/PER Connect Response using the public MS-RDPBCGR 4.1.4 layout with
    // TLS external security, zero requested static channels, and I/O channel 1007.
    internal static byte[] Response => Convert.FromHexString(
        "7F665A0A0100020100301A020122020103020100020101020100020101020300FFF8020102" +
        "0436000500147C00012A14760A01010001C0004D63446E20" +
        "010C0C000400080003000000020C0C000000000000000000030C0800EF030000");

    internal static byte[] Frame(byte[] pdu)
    {
        int length = 7 + pdu.Length;
        return [3, 0, (byte)(length >> 8), (byte)length, 2, 0xf0, 0x80, .. pdu];
    }

    internal static async Task RunAsync()
    {
        var options = new RdpClientOptions { ClientName = "試験", KeyboardLayout = 0x0411 };
        byte[] request = McsConnection.ConnectInitial(options);
        int core = request.AsSpan().IndexOf(Convert.FromHexString("01C0D800"));
        Check(core > 0 && request.AsSpan(core + 24, 32).SequenceEqual(
            Encoding.Unicode.GetBytes("試験".PadRight(16, '\0'))) &&
            BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(core + 16)) == 0x411 &&
            BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(core + 212)) == 2 &&
            Encoding.ASCII.GetString(request).Contains("Duca"), "GCC core layout, name, selected protocol");
        Check(request.AsSpan(core + 56, 12).SequenceEqual(Convert.FromHexString("07000000020000000C000000")),
            "Japanese HKL advertises JIS keyboard type and subtype");
        Check(McsConnection.ParseResponse(Response) == 1007, "BER/PER GCC server channel assignment");
        byte[] differentProtocols = Response;
        int coreBlock = Array.IndexOf(differentProtocols, (byte)0x0c, differentProtocols.Length - 32) - 1;
        differentProtocols[coreBlock + 8] = 1;
        try { McsConnection.ParseResponse(differentProtocols); throw new Exception("Wrong protocol echo."); }
        catch (InvalidDataException) { Check(true, "GCC protocol echo binds the original negotiation request"); }
        byte[] attach = Frame([0x2e, 0, 0, 9]);
        byte[] joinUser = Frame([0x3e, 0, 0, 9, 3, 0xf2, 3, 0xf2]);
        byte[] joinIo = Frame([0x3e, 0, 0, 9, 3, 0xef, 3, 0xef]);
        var stream = new ScriptedStream([.. Frame(Response), .. attach, .. joinUser, .. joinIo]);
        using var log = new StringWriter();
        var mcs = await McsConnection.OpenAsync(stream, options, default, new StageOutput(TextWriter.Null, log));
        Check(log.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split(' ')[^1]).SequenceEqual(["McsConnectConfirmed", "McsUserAttached"]) &&
            !log.ToString().Contains("試験"), "MCS debug stages exclude client name and channel identifiers");
        using var ordinary = new StringWriter();
        var quiet = new StageOutput(ordinary, null);
        foreach (var stage in Enum.GetValues<RdpStage>()) quiet.Report(stage);
        quiet.Mark(CliStage.LogonNotification);
        Check(ordinary.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .SequenceEqual(["TcpConnected", "CredentialsDelegated", "ChannelsJoined", "SessionActive"]),
            "CLI with debug disabled preserves ordinary progress output");
        Check(mcs is { UserId: 1010, IoChannel: 1007 } && stream.Sent.Count == 5 &&
            stream.Sent[3].SequenceEqual(Frame([0x38, 0, 9, 3, 0xf2])) &&
            stream.Sent[4].SequenceEqual(Frame([0x38, 0, 9, 3, 0xef])), "MCS attach and both correlated joins");
        joinIo[^1]++;
        var mismatch = new ScriptedStream([.. Frame(Response), .. attach, .. joinUser, .. joinIo]);
        try { await McsConnection.OpenAsync(mismatch, options, default); throw new Exception("Join accepted."); }
        catch (InvalidDataException) { Check(true, "Mismatched join fails before session readiness"); }
        var denial = new ScriptedStream(new CredSspRequest { ErrorCode = 0xc000006d }.Encode());
        try { await McsConnection.OpenAsync(denial, options, default); throw new Exception("Denial accepted."); }
        catch (System.Security.Authentication.AuthenticationException) { Check(true, "Post-delegation server denial"); }
        foreach (var name in new[] { "", "1234567890123456", "a\0b", "\ud800" })
        {
            try { (options with { ClientName = name }).Validate(); throw new Exception("Invalid name."); }
            catch (ArgumentException) { }
        }
        Check(true, "Fixed UTF-16 client name bounds");
    }

    internal static void Check(bool value, string name)
    {
        if (!value) throw new Exception("Failed: " + name);
        Console.WriteLine("PASS " + name);
    }
}

internal sealed class ScriptedStream(byte[] incoming) : MemoryStream(incoming)
{
    internal List<byte[]> Sent { get; } = [];
    public override ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token = default) =>
        base.ReadAsync(data[..Math.Min(3, data.Length)], token);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Sent.Add(data.ToArray());
        return ValueTask.CompletedTask;
    }
}
