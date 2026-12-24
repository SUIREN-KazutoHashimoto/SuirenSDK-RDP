using SuirenSDK.RDP;

internal static partial class SessionTests
{
    private static byte[] Active(int x, int y, bool fragments = false, byte[]? early = null)
    {
        byte[] general = Convert.FromHexString("010018000100030000020000000000000000000000000000");
        byte[] bitmap = Convert.FromHexString("02001C00200001000100010020035802000000000100000001000000");
        BitConverter.GetBytes((ushort)x).CopyTo(bitmap, 12);
        BitConverter.GetBytes((ushort)y).CopyTo(bitmap, 14);
        byte[] combined = [3, 0, 0, 0, .. general, .. bitmap, 13, 0, 88, 0, 1, 0, .. new byte[82]];
        if (fragments) combined = [4, ..combined.AsSpan(1), 26,0,8,0,0,0,64,0];
        var demand = Control(1, RdpWire.Build(w =>
        {
            w.Write(ShareId); w.U16(0); w.U16(combined.Length); w.Write(combined); w.Write(0u);
        }));
        var monitor = Data(55, RdpWire.Build(w =>
        {
            foreach (int field in new[] { 1, 0, 0, x - 1, y - 1, 1 }) w.Write(field);
        }));
        monitor[4] = monitor[5] = 0;
        byte[] start = early is { Length: > 0 } ? [..Indication(demand), ..early] : [];
        if (start.Length != 0) demand = [];
        return [..start, ..Indication([.. demand, .. monitor, .. Data(31, [1, 0, 0, 0]),
            .. Data(20, [4, 0, 0, 0, 0, 0, 0, 0]), .. Data(20, [2, 0, 0, 0, 0, 0, 0, 0]),
            .. Data(40, [1, 0, 2, 0, 0, 0, 0, 0])])];
    }

    private static byte[] Tile(int x, int y, bool planar)
    {
        byte[] sample = planar ? [0x30, 0x13, 11, 0x13, 22, 0x13, 33] :
            [33, 22, 11, 0, 33, 22, 11, 0, 33, 22, 11, 0, 33, 22, 11, 0];
        var pixels = RdpWire.Build(w =>
        {
            foreach (int n in new[] { 1, 1, x - 4, y - 1, x - 1, y - 1, 4, 1, 32, planar ? 0x401 : 0, sample.Length })
                w.U16(n);
            w.Write(sample);
        });
        return [0, (byte)(pixels.Length + 5), 1, (byte)pixels.Length, 0, .. pixels];
    }
}
