using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CATunnel.Windows;

internal static class TunnelBrand
{
    // Vector artwork follows CATunnel's existing site icon in its original 64×64 coordinates.
    public static Icon CreateIcon(int pixels = 32)
    {
        using var bitmap = new Bitmap(pixels, pixels, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.ScaleTransform(pixels / 64F, pixels / 64F);

        using var background = new GraphicsPath();
        background.AddArc(0, 0, 28, 28, 180, 90);
        background.AddArc(36, 0, 28, 28, 270, 90);
        background.AddArc(36, 36, 28, 28, 0, 90);
        background.AddArc(0, 36, 28, 28, 90, 90);
        background.CloseFigure();
        using var paper = new SolidBrush(Color.FromArgb(245, 236, 218));
        graphics.FillPath(paper, background);

        using var outline = new Pen(Color.FromArgb(138, 65, 48), 4) { LineJoin = LineJoin.Round };
        DrawArch(graphics, outline, 14, 50);
        DrawArch(graphics, outline, 23, 41);
        using var road = new Pen(Color.FromArgb(165, 135, 77), 3F) { LineJoin = LineJoin.Round };
        graphics.DrawLine(road, 8, 49, 56, 49);
        graphics.DrawLines(road, new Point[] { new(28, 49), new(32, 34), new(36, 49) });

        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static void DrawArch(Graphics graphics, Pen outline, int left, int right)
    {
        var diameter = right - left;
        using var arch = new GraphicsPath();
        arch.AddLine(left, 49, left, 31);
        arch.AddArc(left, 31 - diameter / 2, diameter, diameter, 180, 180);
        arch.AddLine(right, 31, right, 49);
        graphics.DrawPath(outline, arch);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
