#if WINDOWS
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SuirenSDK.RDP;

internal static class GuiConsumer
{
    [STAThread]
    public static void Main()
    {
        using var desktop = new RdpDesktopBuffer(new(320, 240, 16));
        desktop.Apply(new RdpBitmap(20, 18, 1, 2, new byte[] { 0, 0, 255, 255, 255, 0, 0, 255 }));
        using var image = new Bitmap(desktop.Width, desktop.Height, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, image.Width, image.Height);
        var locked = image.LockBits(rect, ImageLockMode.WriteOnly, image.PixelFormat);
        try
        {
            if (locked.Stride != desktop.Stride) throw new Exception("Unexpected test bitmap stride.");
            var snapshot = new byte[locked.Stride * desktop.Height];
            desktop.CopyRegionTo(new RdpRegion(0, 0, desktop.Width, desktop.Height), snapshot, locked.Stride);
            Marshal.Copy(snapshot, 0, locked.Scan0, snapshot.Length);
        }
        finally { image.UnlockBits(locked); }

        using var control = new System.Windows.Forms.PictureBox { Size = image.Size, Image = image };
        using var rendered = new Bitmap(image.Width, image.Height);
        control.DrawToBitmap(rendered, rect);
        if (rendered.GetPixel(20, 18).ToArgb() != Color.Red.ToArgb() ||
            rendered.GetPixel(20, 19).ToArgb() != Color.Blue.ToArgb())
            throw new Exception("Unexpected rendered patch.");
        Console.WriteLine("PASS WinForms PackageReference paints synthetic BGRA updates");
    }
}
#endif
