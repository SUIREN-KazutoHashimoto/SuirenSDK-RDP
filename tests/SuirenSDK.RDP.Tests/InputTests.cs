using SuirenSDK.RDP;

internal static class InputTests
{
    internal static async Task RunAsync()
    {
        var stream = new ScriptedStream([]);
        var mcs = new McsConnection(stream, 1010, 1007);
        var info = new RdpSessionInfo(800, 600, 16) { SupportsExtendedMouse = true, SupportsUnicodeInput = true,
            SupportsHorizontalWheel = true };
        await using var session = new RdpSession(new(mcs, 1, 1002, info), new(mcs));
        await session.SendPointerAsync(1, 2, RdpPointerAction.X1Down);
        await session.SendPointerAsync(1, 2, RdpPointerAction.X2Up);
        McsTests.Check(stream.Sent[0].AsSpan()[^8..].SequenceEqual(Convert.FromHexString("0280018001000200")) &&
            stream.Sent[1].AsSpan()[^8..].SequenceEqual(Convert.FromHexString("0280020001000200")), "Negotiated extended mouse buttons");

        await session.SendKeyAsync(0x1d, true);
        await session.SendKeyChordAsync([new(0x1d), new(0x38), new(0x53, true)]);
        var chord = Events(stream.Sent[^1], 4);
        Key(chord, 0, 0x38); Key(chord, 0x100, 0x53);
        Key(chord, 0xc100, 0x53); Key(chord, 0xc000, 0x38);
        chord.End();
        McsTests.Check(true, "Chord preserves held Ctrl and releases extended keys in reverse order");
        await session.SendKeyAsync(0x1e, true);
        await session.ReleasePressedKeysAsync();
        var release = Events(stream.Sent[^1], 2);
        Key(release, 0xc000, 0x1e); Key(release, 0xc000, 0x1d); release.End();
        int count = stream.Sent.Count;
        await session.ReleasePressedKeysAsync();
        try { await session.SendKeyChordAsync([new(1), new(1)]); throw new Exception(); } catch (ArgumentException) { }
        try { await session.SendCommittedTextAsync(new string('A', 70) + "\udc00"); throw new Exception(); } catch (ArgumentException) { }
        McsTests.Check(stream.Sent.Count == count && !session.IsClosed, "Idempotent focus loss and no partial invalid IME or chord input");
        await session.SendKeyChordAsync([RdpJapaneseKeys.Convert]);
        var jis = Events(stream.Sent[^1], 2);
        Key(jis, 0, 0x79); Key(jis, 0xc000, 0x79); jis.End();
        McsTests.Check(RdpJapaneseKeys.Yen.Code == 0x7d && RdpJapaneseKeys.NonConvert.Code == 0x7b &&
            RdpJapaneseKeys.Hiragana.Code == 0x70 && RdpJapaneseKeys.Backslash.Code == 0x73 &&
            RdpJapaneseKeys.HalfFullWidth.Code == 0x29, "JIS 106/109 conversion and symbol scan codes");

        await session.SendCommittedTextAsync(new string('あ', 63) + "😀い");
        var first = Events(stream.Sent[^2], 126);
        first.Take(126 * 12); first.End();
        var second = Events(stream.Sent[^1], 6);
        foreach (char c in "😀い")
        {
            Key(second, 0, c, 5); Key(second, 0x8000, c, 5);
        }
        second.End();
        McsTests.Check(true, "IME chunking preserves UTF-16 surrogate pairs");
        await session.SendScrollAsync(12, 13, -493, true);
        var scroll = Events(stream.Sent[^1], 3);
        foreach (int step in new[] { -240, -240, -13 })
            if (scroll.U32() != 0 || scroll.U16() != 0x8001 || scroll.U16() != (0x400 | (step & 511)) ||
                scroll.U16() != 12 || scroll.U16() != 13) throw new Exception("Wrong wheel input.");
        scroll.End();
        McsTests.Check(true, "High resolution wheel preserves partial deltas and orientation");

        var basic = new McsConnection(new ScriptedStream([]), 1010, 1007);
        await using var other = new RdpSession(new(basic, 1, 1002, new(800, 600, 16)), new(basic));
        try { await other.SendPointerAsync(0, 0, RdpPointerAction.X1Up); throw new Exception(); }
        catch (RdpException ex) when (ex.Error == RdpError.Unsupported)
        { McsTests.Check(!other.IsClosed, "Unnegotiated X buttons stay local"); }
    }

    private static PacketReader Events(byte[] data, int count)
    {
        var p = new PacketReader(data.AsMemory(data.Length - count * 12 - 4));
        if (p.U16() != count || p.U16() != 0) throw new Exception("Invalid input batch.");
        return p;
    }

    private static void Key(PacketReader p, int flags, int code, int type = 4)
    {
        if (p.U32() != 0 || p.U16() != type || p.U16() != flags || p.U16() != code || p.U16() != 0)
            throw new Exception("Invalid input transition.");
    }
}
