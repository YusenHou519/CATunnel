using System.ComponentModel;
using System.Diagnostics;

namespace CATunnel.Windows;

internal sealed class NetworkResultsPanel : UserControl
{
    private readonly ComboBox reportSelector = new()
    {
        AccessibleName = "检测记录", Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList,
        Font = TrayPalette.Body, Margin = new Padding(0, 2, 12, 5)
    };
    private readonly DataGridView results = new()
    {
        AccessibleName = "各服务检测结果", Dock = DockStyle.Fill, ReadOnly = true,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        RowHeadersVisible = false, AutoGenerateColumns = false, MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
        BackgroundColor = TrayPalette.Canvas, BorderStyle = BorderStyle.None,
        GridColor = TrayPalette.Line, EnableHeadersVisualStyles = false, Margin = Padding.Empty
    };
    private readonly Label checkStatus = MakeLabel(TrayPalette.Small, TrayPalette.Blue);
    private readonly Label empty = MakeLabel(TrayPalette.Body, TrayPalette.Muted);
    private readonly Label exitIpLabel = MakeLabel(TrayPalette.Strong, TrayPalette.Ink);
    private readonly Label riskLabel = MakeLabel(TrayPalette.Small, TrayPalette.Muted);
    private readonly DashboardButton openPing0 = new("打开 Ping0");
    private readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 400 };
    private readonly Func<IReadOnlyList<NetworkReport>> readReports;
    private readonly Func<bool> isChecking;
    private IReadOnlyList<NetworkReport> reports = [];
    private DateTimeOffset? chosenTime;
    private Control? host;
    private bool checking;
    private bool browserError;

    public NetworkResultsPanel(
        string displayName, Func<IReadOnlyList<NetworkReport>> readReports, Func<bool> isChecking)
    {
        this.readReports = readReports;
        this.isChecking = isChecking;
        AccessibleName = $"{displayName} · 网络检测";
        Dock = DockStyle.Fill;
        Margin = Padding.Empty;
        BackColor = TrayPalette.Canvas;
        ForeColor = TrayPalette.Ink;
        Font = TrayPalette.Body;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty, Padding = new Padding(0, 1, 0, 4)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 57));

        var toolbar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty
        };
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        toolbar.Controls.Add(reportSelector, 0, 0);
        checkStatus.AutoEllipsis = true;
        toolbar.Controls.Add(checkStatus, 1, 0);
        root.Controls.Add(toolbar, 0, 0);

        ConfigureGrid();
        var data = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        empty.TextAlign = ContentAlignment.MiddleCenter;
        data.Controls.Add(results);
        data.Controls.Add(empty);
        empty.BringToFront();
        root.Controls.Add(data, 0, 1);
        root.Controls.Add(CreateAddressSummary(), 0, 2);
        Controls.Add(root);

        reportSelector.SelectedIndexChanged += (_, _) => RenderReport();
        reportSelector.SelectionChangeCommitted += (_, _) => chosenTime = SelectedReport?.At;
        refreshTimer.Tick += (_, _) => UpdateRefreshTimer();
        RefreshReports();
    }

    public void FollowLatest()
    {
        chosenTime = null;
        browserError = false;
        RefreshReports();
        reportSelector.SelectedIndex = 0;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateRefreshTimer();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        refreshTimer.Stop();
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
            RefreshReports();
            refreshTimer.Start();
        }
        else
            refreshTimer.Stop();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (host is not null)
                host.VisibleChanged -= HostVisibilityChanged;
            refreshTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private void RefreshReports()
    {
        var ordered = readReports().OrderByDescending(report => report.At).ToArray();
        checking = isChecking();
        RenderStatus();
        empty.Visible = ordered.Length == 0;
        results.Visible = ordered.Length > 0;
        empty.Text = checking ? "正在检测代理连通性…" : "暂无检测记录。连接服务器后可点击「检测」。";
        if (reportSelector.Items.Count > 0 && reports.SequenceEqual(ordered))
            return;

        reports = ordered;
        var index = Array.FindIndex(ordered, report => report.At == chosenTime);
        if (index < 0)
            chosenTime = null;
        reportSelector.BeginUpdate();
        try
        {
            reportSelector.Items.Clear();
            for (var i = 0; i < reports.Count; i++)
            {
                var timestamp = reports[i].At.ToLocalTime();
                reportSelector.Items.Add($"{(i == 0 ? "最近一次" : "历史记录")}  ·  {timestamp:yyyy-MM-dd HH:mm:ss}");
            }
            if (reports.Count == 0)
                reportSelector.Items.Add("尚无检测记录");
            reportSelector.Enabled = reports.Count > 1;
            reportSelector.SelectedIndex = Math.Max(index, 0);
        }
        finally
        {
            reportSelector.EndUpdate();
        }
    }

    private void ConfigureGrid()
    {
        results.ColumnHeadersDefaultCellStyle.BackColor = TrayPalette.Chrome;
        results.ColumnHeadersDefaultCellStyle.ForeColor = TrayPalette.Muted;
        results.ColumnHeadersDefaultCellStyle.Font = TrayPalette.Strong;
        results.ColumnHeadersDefaultCellStyle.Padding = new Padding(8, 5, 6, 5);
        results.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        results.DefaultCellStyle.ForeColor = TrayPalette.Ink;
        results.DefaultCellStyle.BackColor = TrayPalette.Canvas;
        results.DefaultCellStyle.SelectionForeColor = TrayPalette.Ink;
        results.DefaultCellStyle.SelectionBackColor = Color.FromArgb(232, 242, 254);
        results.DefaultCellStyle.Font = TrayPalette.Small;
        results.DefaultCellStyle.Padding = new Padding(8, 4, 6, 4);
        results.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        AddColumn("服务", 20);
        AddColumn("状态", 12);
        AddColumn("HTTP", 10);
        AddColumn("耗时", 12);
        AddColumn("详情", 46);
    }

    private void AddColumn(string title, int weight)
    {
        var column = new DataGridViewTextBoxColumn
        {
            HeaderText = title, Name = title, SortMode = DataGridViewColumnSortMode.NotSortable,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = weight,
            DefaultCellStyle = { WrapMode = DataGridViewTriState.True }
        };
        results.Columns.Add(column);
    }

    private Control CreateAddressSummary()
    {
        var info = new TableLayoutPanel
        {
            BackColor = TrayPalette.Chrome, Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2,
            Padding = new Padding(10, 4, 8, 4), Margin = new Padding(0, 4, 0, 0)
        };
        info.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        info.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
        info.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        info.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        info.Controls.Add(exitIpLabel, 0, 0);
        info.Controls.Add(riskLabel, 0, 1);
        openPing0.Dock = DockStyle.Fill;
        openPing0.Margin = new Padding(5, 5, 0, 5);
        openPing0.Click += (_, _) => OpenPing0();
        info.Controls.Add(openPing0, 1, 0);
        info.SetRowSpan(openPing0, 2);
        return info;
    }

    private NetworkReport? SelectedReport => reports.ElementAtOrDefault(reportSelector.SelectedIndex);

    private void RenderReport()
    {
        var report = SelectedReport;
        results.Rows.Clear();
        if (report is not null)
        {
            foreach (var result in report.Results)
            {
                var elapsed = result.Latency is { } duration ? $"{duration.TotalMilliseconds:N0} ms" : "—";
                var row = results.Rows.Add(result.Service, result.Status, result.HttpStatus?.ToString() ?? "—",
                    elapsed, result.Detail);
                var color = result.Available ? TrayPalette.Green : result.Restricted ? TrayPalette.Amber : TrayPalette.Red;
                var status = results.Rows[row].Cells[1].Style;
                status.ForeColor = color;
                status.SelectionForeColor = color;
            }
        }
        results.ClearSelection();

        var prefix = reportSelector.SelectedIndex > 0 ? "历史出口 IP" : "Claude 出口 IP";
        var country = report?.Country is { } code ? $"  ·  {code}" : "";
        exitIpLabel.Text = $"{prefix}  {report?.ExitIp ?? "—"}{country}";
        riskLabel.Text = report?.Risk is { } risk ? $"Net.Coffee  ·  {risk}" : "Net.Coffee  ·  本次未查询";
        riskLabel.AutoEllipsis = true;
        openPing0.Text = report?.ExitIp is null ? "打开 Ping0" : "在 Ping0 查看";
        openPing0.AccessibleName = openPing0.Text;
    }

    private void OpenPing0()
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(NetworkDiagnostics.Ping0Url(SelectedReport?.ExitIp))
            {
                UseShellExecute = true
            });
            browserError = false;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            browserError = true;
        }
        RenderStatus();
    }

    private void RenderStatus()
    {
        checkStatus.Text = browserError ? "无法打开默认浏览器。" : checking ? "正在检测…" : "";
        checkStatus.ForeColor = browserError ? TrayPalette.Red : TrayPalette.Blue;
    }

    private static Label MakeLabel(Font font, Color color) => new()
    {
        AutoSize = false, Dock = DockStyle.Fill, Font = font, ForeColor = color,
        TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty, UseMnemonic = false
    };
}
