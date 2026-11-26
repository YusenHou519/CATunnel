using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace CATunnel.Windows;

internal sealed class MainWindow : Form
{
    private static readonly Color Ink = Color.FromArgb(17, 33, 53);
    private static readonly Color Muted = Color.FromArgb(67, 86, 105);
    private static readonly Color Accent = Color.FromArgb(0, 103, 99);
    private static readonly Color Danger = Color.FromArgb(153, 44, 36);
    private static readonly string LogRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CATunnel-Windows", "Logs");

    private readonly TextBox destination = new() { PlaceholderText = "dev@server.example" };
    private readonly NumericUpDown sshPort = PortControl(22, 1);
    private readonly NumericUpDown proxyPort = PortControl(7890, 1);
    private readonly NumericUpDown remotePort = PortControl(17892, 1024);
    private readonly TextBox identity = new() { PlaceholderText = "留空使用默认密钥或 SSH agent" };
    private readonly Button browse = MakeButton("浏览…");
    private readonly CheckBox confirm = new()
    {
        AutoSize = true, Text = "已确认服务器允许反向转发，且不会强制对外监听",
        Margin = new Padding(0, 10, 0, 8)
    };
    private readonly Button connect = MakeButton("连接", primary: true);
    private readonly Button disconnect = MakeButton("断开");
    private readonly Button checkPorts = MakeButton("检查端口");
    private readonly Button openLogs = MakeButton("打开日志目录");
    private readonly Label status = MakeLabel("未连接", Accent);
    private readonly Label route = MakeLabel("", Muted);
    private readonly TextBox logBox = new()
    {
        AccessibleName = "运行日志", Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        WordWrap = true, Dock = DockStyle.Fill, BackColor = Color.FromArgb(21, 32, 47), ForeColor = Color.White,
        BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 0, 0)
    };
    private CancellationTokenSource lifetime = new();

    private Process? tunnel;
    private Task? monitor;
    private Task? operation;
    private TunnelSettings? activeSettings;
    private string? logFile;
    private bool busy;
    private bool closing;
    private bool closeReady;
    private bool logWriteFailed;

    public MainWindow()
    {
        Text = "CATunnel Windows";
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 10F);
        AutoScaleMode = AutoScaleMode.Font;
        BackColor = Color.FromArgb(244, 247, 250);
        ForeColor = Ink;
        ClientSize = new Size(740, 660);
        MinimumSize = Size;
        Icon = SystemIcons.Shield;
        BuildLayout();
        LoadStartupProfile();

        browse.Click += (_, _) => BrowseIdentity();
        confirm.CheckedChanged += (_, _) => RefreshControls();
        destination.TextChanged += (_, _) => confirm.Checked = false;
        sshPort.ValueChanged += (_, _) => confirm.Checked = false;
        proxyPort.ValueChanged += (_, _) => UpdateRoute();
        remotePort.ValueChanged += (_, _) => UpdateRoute();
        connect.Click += async (_, _) => await RunAsync(ConnectAsync);
        disconnect.Click += async (_, _) => await RunAsync(DisconnectAsync);
        checkPorts.Click += async (_, _) => await RunAsync(CheckPortsAsync);
        openLogs.Click += async (_, _) => await RunAsync(OpenLogsAsync);
        FormClosing += CloseWindow;
        FormClosed += (_, _) => lifetime.Dispose();
        UpdateRoute();
        RefreshControls();
        AppendLog("请先启动本机 HTTP / mixed 代理，再填写服务器。打开窗口不会发起连接。");
        AppendLog("连接前请核实 SSH 主机指纹；服务器的 GatewayPorts 应为 no 或 clientspecified。");
    }

    private void BuildLayout()
    {
        var layout = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = 7, Dock = DockStyle.Fill, Padding = new Padding(22, 18, 22, 20)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var row = 0; row < 6; row++)
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var heading = MakeLabel("CATunnel Windows", Ink);
        heading.Font = new Font(Font.FontFamily, 22F, FontStyle.Bold);
        var subtitle = MakeLabel("单服务器 · SSH 反向隧道", Muted);
        subtitle.Margin = new Padding(0, 1, 0, 12);
        var form = new TableLayoutPanel
        {
            ColumnCount = 3, RowCount = 7, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top, BackColor = Color.White, Padding = new Padding(14, 10, 14, 4),
            Margin = new Padding(0, 0, 0, 10)
        };
        for (var column = 0; column < 3; column++)
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3));
        for (var row = 0; row < 7; row++)
            form.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        AddField(form, "SSH 服务器（用户名@实际地址）", destination, 0, 0, 3);
        AddField(form, "SSH 端口", sshPort, 0, 2);
        AddField(form, "Windows 代理端口", proxyPort, 1, 2);
        AddField(form, "远端入口端口", remotePort, 2, 2);
        var keyPicker = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top };
        keyPicker.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        keyPicker.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        identity.AccessibleName = "私钥文件";
        identity.Dock = DockStyle.Top;
        identity.Margin = new Padding(0, 3, 6, 0);
        browse.Margin = Padding.Empty;
        keyPicker.Controls.Add(identity, 0, 0);
        keyPicker.Controls.Add(browse, 1, 0);
        AddField(form, "私钥文件（可选，只需路径）", keyPicker, 0, 4, 3);
        form.Controls.Add(confirm, 0, 6);
        form.SetColumnSpan(confirm, 3);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8)
        };
        buttons.Controls.AddRange([connect, disconnect, checkPorts, openLogs]);
        status.AccessibleName = "连接状态";
        status.Font = new Font(Font, FontStyle.Bold);
        route.Margin = new Padding(0, 0, 0, 6);
        var summary = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            Margin = new Padding(0)
        };
        summary.Controls.AddRange([status, route]);

        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(subtitle, 0, 1);
        layout.Controls.Add(form, 0, 2);
        layout.Controls.Add(buttons, 0, 3);
        layout.Controls.Add(summary, 0, 4);
        layout.Controls.Add(MakeLabel("运行日志", Ink), 0, 5);
        layout.Controls.Add(logBox, 0, 6);
        Controls.Add(layout);
    }

    private static void AddField(TableLayoutPanel table, string caption, Control input, int column, int row, int span = 1)
    {
        var label = MakeLabel(caption, Muted);
        table.Controls.Add(label, column, row);
        table.SetColumnSpan(label, span);
        input.AccessibleName = caption;
        input.Dock = DockStyle.Top;
        input.Margin = new Padding(0, 2, span == 1 ? 8 : 0, 8);
        table.Controls.Add(input, column, row + 1);
        table.SetColumnSpan(input, span);
    }

    private static NumericUpDown PortControl(int value, int minimum) =>
        new() { Minimum = minimum, Maximum = 65535, Value = value };

    private static Label MakeLabel(string text, Color color) =>
        new() { Text = text, AutoSize = true, ForeColor = color, Margin = new Padding(0, 2, 0, 2) };

    private static Button MakeButton(string text, bool primary = false)
    {
        var button = new Button
        {
            Text = text, AutoSize = true, MinimumSize = new Size(80, 34),
            Padding = new Padding(7, 0, 7, 0), Margin = new Padding(0, 0, 8, 0)
        };
        if (primary)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = Accent;
            button.ForeColor = Color.White;
            button.FlatAppearance.BorderSize = 0;
        }
        return button;
    }

    private void BrowseIdentity()
    {
        using var dialog = new OpenFileDialog { Title = "选择 SSH 私钥文件", CheckFileExists = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            identity.Text = dialog.FileName;
    }

    private void LoadStartupProfile()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "profile.json");
        if (!File.Exists(path))
            return;

        try
        {
            using var stream = File.OpenRead(path);
            var profile = JsonSerializer.Deserialize<TunnelSettings>(stream);
            if (profile is null || string.IsNullOrWhiteSpace(profile.Destination)
                || profile.SshPort is < 1 or > 65535 || profile.ProxyPort is < 1 or > 65535
                || profile.RemotePort is < 1024 or > 65535)
                throw new JsonException("缺少服务器地址或端口超出范围。");

            destination.Text = profile.Destination;
            sshPort.Value = profile.SshPort;
            proxyPort.Value = profile.ProxyPort;
            remotePort.Value = profile.RemotePort;
            identity.Text = profile.IdentityFile ?? "";
            AppendLog($"已载入 {profile.Destination} 的预设，尚未连接。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendLog($"无法载入 profile.json，仍可手动填写：{error.Message}");
        }
    }

    private void UpdateRoute() =>
        route.Text = $"远端 127.0.0.1:{remotePort.Value:0}  →  SSH  →  本机 127.0.0.1:{proxyPort.Value:0}";

    private void RefreshControls()
    {
        var editable = !busy && !closing && tunnel is null;
        foreach (var input in new Control[] { destination, sshPort, proxyPort, remotePort, identity, browse, confirm })
            input.Enabled = editable;
        connect.Enabled = editable && confirm.Checked;
        disconnect.Enabled = !busy && !closing && tunnel is not null;
        checkPorts.Enabled = openLogs.Enabled = !busy && !closing;
    }

    private void SetStatus(string text, Color color)
    {
        if (!closing)
        {
            status.Text = text;
            status.ForeColor = color;
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        busy = true;
        RefreshControls();
        try
        {
            operation = action();
            await operation;
        }
        catch (OperationCanceledException) when (closing)
        {
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or TimeoutException
            or IOException or UnauthorizedAccessException or Win32Exception)
        {
            SetStatus("操作未完成 · 请查看日志", Danger);
            AppendLog(error.Message);
        }
        finally
        {
            operation = null;
            busy = false;
            if (!closing)
                RefreshControls();
        }
    }

    private async Task ConnectAsync()
    {
        var settings = new TunnelSettings(destination.Text.Trim(), (int)sshPort.Value,
            (int)proxyPort.Value, (int)remotePort.Value, identity.Text.Trim());
        OpenSsh.Validate(settings);
        SetStatus("连接准备中…", Accent);
        if (!await OpenSsh.CanReachProxyAsync(settings.ProxyPort, lifetime.Token))
            throw new InvalidOperationException($"本机 127.0.0.1:{settings.ProxyPort} 不可达，请先启动代理并核对端口。");
        lifetime.Token.ThrowIfCancellationRequested();

        var directory = Directory.CreateDirectory(Path.Combine(LogRoot,
            $"{DateTime.Now:yyyyMMdd-HHmmss}-gui-{Guid.NewGuid():N}"));
        logFile = Path.Combine(directory.FullName, "session.log");
        logWriteFailed = false;
        AppendLog($"开始连接 {settings.Destination}（SSH 端口 {settings.SshPort}）。");
        var process = new Process { StartInfo = OpenSsh.Forward(settings) };
        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            throw;
        }

        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tunnel = process;
        activeSettings = settings;
        monitor = MonitorAsync(process, OpenSsh.ForwardAcknowledgment(settings), acknowledged);
        SetStatus("等待 SSH 确认转发…", Accent);
        try
        {
            await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(20), lifetime.Token);
            SetStatus("检查远端监听范围…", Accent);
            await OpenSsh.VerifyRemoteListenerAsync(settings, AppendLog, lifetime.Token);
            if (!ReferenceEquals(tunnel, process) || process.HasExited)
                throw new InvalidOperationException("隧道在检查期间退出，请查看 SSH 日志。");
        }
        catch
        {
            await StopTunnelAsync();
            throw;
        }
        SetStatus("已连接 · 远端仅回环监听", Accent);
        AppendLog($"可在远端配置代理 http://127.0.0.1:{settings.RemotePort}。尚未验证代理的端到端联网。");
    }

    private async Task MonitorAsync(Process process, string acknowledgment, TaskCompletionSource ready)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                AppendLog(line);
                if (line.Equals(acknowledgment, StringComparison.Ordinal))
                    ready.TrySetResult();
            }
            await process.WaitForExitAsync();
            AppendLog($"SSH 已退出（退出码 {process.ExitCode}）。");
        }
        catch (IOException error)
        {
            OpenSsh.Stop(process);
            await process.WaitForExitAsync();
            AppendLog($"SSH 日志读取失败：{error.Message}");
        }
        finally
        {
            tunnel = null;
            activeSettings = null;
            process.Dispose();
            ready.TrySetException(new InvalidOperationException("SSH 在确认转发前退出，请查看日志。"));
            if (!busy && !closing)
            {
                SetStatus("连接已结束 · 请查看日志", Danger);
                RefreshControls();
            }
        }
    }

    private async Task StopTunnelAsync()
    {
        if (tunnel is { } process)
        {
            OpenSsh.Stop(process);
            if (monitor is { } pending)
                await pending;
        }
    }

    private async Task DisconnectAsync()
    {
        await StopTunnelAsync();
        SetStatus("已断开", Accent);
        AppendLog("已断开本窗口启动的 SSH 隧道。");
    }

    private async Task CheckPortsAsync()
    {
        var selectedPort = activeSettings?.ProxyPort ?? (int)proxyPort.Value;
        var reachable = await OpenSsh.CanReachProxyAsync(selectedPort, lifetime.Token);
        AppendLog($"本机 127.0.0.1:{selectedPort}：TCP {(reachable ? "可达" : "不可达")}。");
        if (activeSettings is not { } settings)
        {
            SetStatus(reachable ? "未连接 · 本机代理端口可达" : "未连接 · 本机代理端口不可达", reachable ? Accent : Danger);
            AppendLog("未连接：跳过远端端口检查。");
            return;
        }

        try
        {
            await OpenSsh.VerifyRemoteListenerAsync(settings, AppendLog, lifetime.Token);
            if (tunnel is not { HasExited: false })
                throw new InvalidOperationException("隧道在检查期间退出。");
        }
        catch
        {
            await StopTunnelAsync();
            AppendLog("无法确认远端只监听回环地址，隧道已停止。");
            throw;
        }
        SetStatus(reachable ? "已连接 · 端口检查通过" : "已连接 · 本机代理端口不可达", reachable ? Accent : Danger);
        AppendLog("端口检查不是端到端 HTTP 代理测试。");
    }

    private Task OpenLogsAsync()
    {
        var directory = logFile is null ? LogRoot : Path.GetDirectoryName(logFile)!;
        Directory.CreateDirectory(directory);
        using var explorer = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private void AppendLog(string message)
    {
        var entry = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        if (logFile is not null && !logWriteFailed)
        {
            try
            {
                File.AppendAllText(logFile, entry);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logWriteFailed = true;
                entry += $"无法写入日志文件：{error.Message}{Environment.NewLine}";
            }
        }
        if (!closing)
        {
            if (logBox.TextLength > 60000)
                logBox.Text = logBox.Text[^30000..];
            logBox.AppendText(entry);
        }
    }

    private async void CloseWindow(object? sender, FormClosingEventArgs args)
    {
        if (closeReady)
            return;
        args.Cancel = true;
        if (closing)
            return;
        closing = true;
        RefreshControls();
        lifetime.Cancel();
        try
        {
            if (operation is { } pending)
            {
                try { await pending; } catch (Exception) { }
            }
            await StopTunnelAsync();
            closeReady = true;
            BeginInvoke(Close);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            MessageBox.Show(this, error.Message, "无法停止 SSH 隧道", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            lifetime.Dispose();
            lifetime = new CancellationTokenSource();
            closing = false;
            RefreshControls();
        }
    }
}
