using System.Drawing.Drawing2D;

namespace CATunnel.Windows;

internal static class TrayPalette
{
    public static readonly Color Canvas = Color.White;
    public static readonly Color Chrome = Color.FromArgb(245, 247, 250);
    public static readonly Color Ink = Color.FromArgb(25, 35, 49);
    public static readonly Color Muted = Color.FromArgb(86, 100, 119);
    public static readonly Color Line = Color.FromArgb(223, 230, 238);
    public static readonly Color Blue = Color.FromArgb(0, 91, 203);
    public static readonly Color Green = Color.FromArgb(19, 116, 71);
    public static readonly Color Amber = Color.FromArgb(142, 87, 7);
    public static readonly Color Red = Color.FromArgb(177, 45, 53);
    public static readonly Font Body = new("Segoe UI", 11F);
    public static readonly Font Small = new("Segoe UI", 10F);
    public static readonly Font Strong = new("Segoe UI Semibold", 11F);
    public static readonly Font Server = new("Segoe UI Semibold", 18F);
    public static readonly Font Title = new("Segoe UI Semibold", 25F);

    public static GraphicsPath Rounded(RectangleF box, float radius)
    {
        var path = new GraphicsPath();
        var diameter = Math.Min(radius * 2, Math.Min(box.Width, box.Height));
        path.AddArc(box.Left, box.Top, diameter, diameter, 180, 90);
        path.AddArc(box.Right - diameter, box.Top, diameter, diameter, 270, 90);
        path.AddArc(box.Right - diameter, box.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(box.Left, box.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class DashboardButton : Button
{
    public DashboardButton(string label, bool primary = false)
    {
        Text = label;
        AccessibleName = label;
        Font = TrayPalette.Strong;
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        UseVisualStyleBackColor = false;
        SetPrimary(primary);
    }

    public void SetPrimary(bool primary)
    {
        BackColor = primary ? TrayPalette.Blue : TrayPalette.Canvas;
        ForeColor = primary ? Color.White : TrayPalette.Ink;
        FlatAppearance.BorderSize = 1;
        FlatAppearance.BorderColor = primary ? TrayPalette.Blue : TrayPalette.Line;
        FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(0, 77, 174) : Color.FromArgb(243, 247, 252);
        FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(0, 69, 154) : Color.FromArgb(231, 240, 252);
    }

    public void SetSelected(bool selected)
    {
        SetPrimary(false);
        if (!selected)
            return;
        BackColor = Color.FromArgb(234, 243, 255);
        ForeColor = TrayPalette.Blue;
        FlatAppearance.BorderColor = Color.FromArgb(168, 205, 253);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width < 2 || Height < 2)
            return;
        using var outline = TrayPalette.Rounded(ClientRectangle, 8 * DeviceDpi / 96F);
        Region = new Region(outline);
    }
}

internal sealed class DashboardCard : Panel
{
    public DashboardCard()
    {
        BackColor = TrayPalette.Canvas;
        Padding = new Padding(17, 7, 17, 7);
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (ClientSize.Width < 2 || ClientSize.Height < 2)
            return;
        using var pen = new Pen(TrayPalette.Line);
        using var outline = TrayPalette.Rounded(new RectangleF(.5F, .5F, Width - 1, Height - 1), 10 * DeviceDpi / 96F);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.DrawPath(pen, outline);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width < 2 || Height < 2)
            return;
        using var outline = TrayPalette.Rounded(ClientRectangle, 10 * DeviceDpi / 96F);
        Region = new Region(outline);
    }
}

internal sealed class StatusDot : Control
{
    private Color color = TrayPalette.Muted;

    public StatusDot()
    {
        Size = new Size(12, 12);
        TabStop = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public void SetColor(Color next)
    {
        if (color == next)
            return;
        color = next;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var fill = new SolidBrush(color);
        var diameter = 8 * DeviceDpi / 96F;
        e.Graphics.FillEllipse(fill, (Width - diameter) / 2, (Height - diameter) / 2, diameter, diameter);
    }
}
