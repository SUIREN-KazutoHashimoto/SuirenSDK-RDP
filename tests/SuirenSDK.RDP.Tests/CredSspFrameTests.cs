using SuirenSDK.RDP;

internal static class CredSspFrameTests
{
    internal static async Task RunAsync()
    {
        using var fragmented = new OneByteStream(Convert.FromHexString("3005A0030201063005A003020106"));
        for (int i = 0; i < 2; i++)
        {
            var frame = await CredSspFrame.ReadAsync(fragmented, default);
            if (!frame.SequenceEqual(Convert.FromHexString("3005A003020106")))
                throw new Exception("CredSSP frame bytes differed.");
        }
        if (fragmented.ReadByte() != -1) throw new Exception("Unexpected trailing bytes.");
        Console.WriteLine("PASS CredSSP fragmented frames preserve boundaries");

        byte[] longFrame = new byte[131];
        longFrame[0] = 0x30;
        longFrame[1] = 0x81;
        longFrame[2] = 0x80;
        using var longStream = new OneByteStream(longFrame);
        if (!(await CredSspFrame.ReadAsync(longStream, default)).SequenceEqual(longFrame))
            throw new Exception("Canonical long-form length not preserved.");
        Console.WriteLine("PASS CredSSP canonical long length");

        foreach (string bad in new[] { "3101", "3080", "30817F", "30820080", "3083020001", "3000" })
        {
            using var invalid = new OneByteStream(Convert.FromHexString(bad));
            try { await CredSspFrame.ReadAsync(invalid, default); throw new Exception("Invalid CredSSP frame accepted."); }
            catch (InvalidDataException) { }
        }
        Console.WriteLine("PASS CredSSP invalid and oversized lengths rejected before body read");
    }
}
