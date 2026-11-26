namespace CATunnel.Windows;

internal sealed class TunnelLogPanel : UserControl
{
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 1000 };
    private readonly Func<TunnelLogEntry[]> getEntries;
    private readonly Label intro = new()
    {
        Text = "当前运行期间最近的 150 条事件", Dock = DockStyle.Fill, ForeColor = TrayPalette.Muted,
        TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Margin = Padding.Empty
    };
    private readonly TextBox entries = new()
    {
        AccessibleName = "连接日志", Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        WordWrap = true, ScrollBars = ScrollBars.Vertical, BackColor = TrayPalette.Chrome,
        BorderStyle = BorderStyle.FixedSingle, Text = "暂无连接事件。", Margin = Padding.Empty
    };
    private readonly DashboardButton copy = new("复制日志");
    private Control? host;
    private TunnelLogEntry[] displayedEntries = [];

    public TunnelLogPanel(string name, Func<TunnelLogEntry[]> getEntries)
    {
        this.getEntries = getEntries;
        AccessibleName = $"{name} · 连接日志";
        Dock = DockStyle.Fill;
        Margin = Padding.Empty;
        Font = TrayPalette.Body;
        ForeColor = TrayPalette.Ink;
        BackColor = TrayPalette.Canvas;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty, Padding = new Padding(0, 0, 0, 5)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 109));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        copy.Dock = DockStyle.Fill;
        copy.Margin = new Padding(0, 2, 0, 6);
        copy.Click += (_, _) => CopyEntries();
        layout.Controls.Add(intro, 0, 0);
        layout.Controls.Add(copy, 1, 0);
        layout.Controls.Add(entries, 0, 1);
        layout.SetColumnSpan(entries, 2);
        Controls.Add(layout);
        refresh.Tick += (_, _) => UpdateRefreshTimer();
        Render();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateRefreshTimer();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        refresh.Stop();
        base.OnHandleDestroyed(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdateRefreshTimer();
    }

    protected override void OnParentChanged(EventArgs e)
    {
        if (host is not null)
            host.VisibleChanged -= HostVisibilityChanged;
        host = Parent;
        if (host is not null)
            host.VisibleChanged += HostVisibilityChanged;
        base.OnParentChanged(e);
        UpdateRefreshTimer();
    }

    private void HostVisibilityChanged(object? sender, EventArgs e) => UpdateRefreshTimer();

    private void UpdateRefreshTimer()
    {
        if (host is not null && IsHandleCreated && Visible && !Disposing && !IsDisposed)
        {
            Render();
            refresh.Start();
        }
        else
            refresh.Stop();
    }

    private void Render()
    {
        var log = getEntries();
        copy.Enabled = log.Length > 0;
        if (log.SequenceEqual(displayedEntries))
            return;

        var scrollToEnd = entries.SelectionLength == 0 &&
            (displayedEntries.Length == 0 || entries.SelectionStart == entries.TextLength);
        var oldStart = entries.SelectionStart;
        var oldLength = entries.SelectionLength;
        displayedEntries = log;
        entries.Text = log.Length == 0 ? "暂无连接事件。" : string.Join(Environment.NewLine,
            log.Select(item => $"{item.At:yyyy-MM-dd HH:mm:ss}  {item.Detail}"));
        var start = scrollToEnd ? entries.TextLength : Math.Min(oldStart, entries.TextLength);
        entries.Select(start, Math.Min(oldLength, entries.TextLength - start));
        entries.ScrollToCaret();
    }

    private void CopyEntries()
    {
        if (displayedEntries.Length == 0)
            return;
        try
        {
            Clipboard.SetText(entries.Text);
            intro.Text = $"已复制 {displayedEntries.Length} 条事件";
            intro.ForeColor = TrayPalette.Green;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            intro.Text = "暂时无法写入剪贴板。可选中日志文字后复制。";
            intro.ForeColor = TrayPalette.Red;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (host is not null)
                host.VisibleChanged -= HostVisibilityChanged;
            refresh.Dispose();
        }
        base.Dispose(disposing);
    }
}
