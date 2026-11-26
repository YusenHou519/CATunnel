using System.ComponentModel;

namespace CATunnel.Windows;

internal sealed class ServerSetupPanel : UserControl
{
    private readonly Func<TunnelSnapshot?> getSnapshot;
    private readonly Action<ManagedProfile> saveProfile;
    private TunnelSnapshot snapshot;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ComboBox python = new()
    {
        AccessibleName = "服务器上的 Python 路径", DropDownStyle = ComboBoxStyle.DropDown,
        MaxLength = 1024, Dock = DockStyle.Fill, Margin = new Padding(0, 5, 8, 0)
    };
    private readonly DashboardButton findPython = ActionButton("查找 Python", 116);
    private readonly DashboardButton readiness = ActionButton("检查连接准备", 132);
    private readonly DashboardButton inspect = ActionButton("只读检查固定入口", 158);
    private readonly DashboardButton switchTemporary = ActionButton("改用临时转发", 132);
    private readonly DashboardButton install = ActionButton("安装并启用", 118, primary: true);
    private readonly DashboardButton save = ActionButton("保存 Python", 114);
    private readonly DashboardButton confirmInstall = ActionButton("确认安装", 111, primary: true);
    private readonly DashboardButton cancelInstall = ActionButton("取消", 78);
    private readonly Label mode = Label("", TrayPalette.Small, TrayPalette.Muted, 0);
    private readonly Label status = new() { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 4) };
    private readonly TextBox report = new()
    {
        AccessibleName = "检查结果", Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        WordWrap = true, Dock = DockStyle.Fill, BackColor = TrayPalette.Canvas, ForeColor = TrayPalette.Ink,
        BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 0, 0)
    };
    private readonly FlowLayoutPanel editActions;
    private readonly FlowLayoutPanel confirmActions;
    private bool busy;
    private bool installing;
    private (ManagedProfile Profile, string? Python)? pendingInstall;
    private string? disconnectedPythonDraft;

    public bool CanCollapse => !installing;
    public event EventHandler? BusyChanged;
    private string PythonInput => snapshot.CanChangeMode ? python.Text : snapshot.Profile.FixedEntryPythonPath ?? "";

    public ServerSetupPanel(TunnelSnapshot snapshot, Func<TunnelSnapshot?> getSnapshot, Action<ManagedProfile> saveProfile)
    {
        this.snapshot = snapshot;
        this.getSnapshot = getSnapshot;
        this.saveProfile = saveProfile;
        SuspendLayout();
        Name = "ServerSetupPanel";
        AccessibleName = "固定入口设置";
        Font = TrayPalette.Body;
        BackColor = TrayPalette.Canvas;
        ForeColor = TrayPalette.Ink;
        Margin = Padding.Empty;
        Size = new Size(760, 360);
        AutoScaleMode = AutoScaleMode.Inherit;
        python.Text = snapshot.Profile.FixedEntryPythonPath ?? "";
        editActions = ActionRow(install, save, switchTemporary);
        confirmActions = ActionRow(confirmInstall, cancelInstall);
        BuildLayout();
        RefreshActions();
        ResumeLayout(performLayout: true);

        findPython.Click += async (_, _) => await ExecuteAsync("正在查找服务器上的 Python…", DiscoverAsync);
        readiness.Click += async (_, _) => await ExecuteAsync("正在检查本机端口和 SSH…", CheckReadinessAsync);
        inspect.Click += async (_, _) => await ExecuteAsync("正在检查固定入口及后端…", InspectAsync);
        install.Click += (_, _) => AskToInstall();
        confirmInstall.Click += async (_, _) => await InstallAsync();
        cancelInstall.Click += (_, _) =>
        {
            pendingInstall = null;
            status.Text = "";
            report.Clear();
            RefreshActions();
            install.Focus();
        };
        save.Click += (_, _) => SaveProfile();
        switchTemporary.Click += (_, _) => SaveProfile(fixedEntry: false);
    }

    private void BuildLayout()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(1, 5, 1, 8)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var row = 0; row < 7; row++)
            layout.RowStyles.Add(row == 6 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(mode, 0, 0);
        layout.Controls.Add(Label("服务器上的 Python 3.9 或更高版本（留空使用 python3）", TrayPalette.Strong, TrayPalette.Ink, 10), 0, 1);

        var interpreter = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        interpreter.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        interpreter.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        interpreter.Controls.Add(python, 0, 0);
        interpreter.Controls.Add(findPython, 1, 0);
        layout.Controls.Add(interpreter, 0, 2);
        layout.Controls.Add(ActionRow(readiness, inspect), 0, 3);
        var editing = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        editing.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        editing.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        editing.Controls.Add(editActions, 0, 0);
        editing.Controls.Add(confirmActions, 1, 0);
        layout.Controls.Add(editing, 0, 4);
        layout.Controls.Add(status, 0, 5);
        layout.Controls.Add(report, 0, 6);
        Controls.Add(layout);
    }

    public void UpdateSnapshot(TunnelSnapshot current)
    {
        var previous = snapshot;
        snapshot = current;
        if (previous.Profile == current.Profile && previous.CanChangeMode == current.CanChangeMode)
            return;
        var priorPath = previous.Profile.FixedEntryPythonPath ?? "";
        var savedPath = current.Profile.FixedEntryPythonPath ?? "";
        if (!current.CanChangeMode)
        {
            if (previous.CanChangeMode)
                disconnectedPythonDraft = python.Text == priorPath ? null : python.Text;
            if (!SameInstallationTarget(previous.Profile, current.Profile))
                disconnectedPythonDraft = null;
            python.Text = savedPath;
        }
        else if (!previous.CanChangeMode)
        {
            python.Text = SameInstallationTarget(previous.Profile, current.Profile) ? disconnectedPythonDraft ?? savedPath : savedPath;
            disconnectedPythonDraft = null;
        }
        else if (priorPath != savedPath && python.Text == priorPath)
            python.Text = savedPath;
        if (pendingInstall is { } pending &&
            (!current.CanChangeMode || !SameInstallationTarget(pending.Profile, current.Profile)))
        {
            pendingInstall = null;
            ShowReport("连接状态已变更", "请确认已断开隧道，再重新发起安装。", success: false);
        }
        RefreshActions();
    }

    private TunnelSnapshot? ReadSnapshot()
    {
        var current = getSnapshot();
        if (current is not null)
            UpdateSnapshot(current);
        return current;
    }

    private async Task DiscoverAsync(CancellationToken token)
    {
        var requested = snapshot;
        var profile = requested.Profile;
        var input = PythonInput;
        if (!ServerSetupService.TryNormalizePython(input, out var existing))
            existing = profile.FixedEntryPythonPath;
        var result = await ServerSetupService.FindPythonAsync(profile, existing, token);
        if (IsDisposed || token.IsCancellationRequested)
            return;
        if (result.Error is { } error)
        {
            ShowReport("Python 查找未完成", error, success: false);
            return;
        }
        var currentInput = PythonInput;
        python.Items.Clear();
        python.Items.AddRange(result.Candidates.Select(item => (object)item.Path).ToArray());
        python.Text = currentInput;
        if (requested.CanChangeMode && snapshot.CanChangeMode && input == currentInput &&
            string.IsNullOrWhiteSpace(input) && result.Candidates.FirstOrDefault() is { } first)
            python.Text = first.Path;
        var found = result.Candidates.Count > 0;
        var detail = found ? string.Join(Environment.NewLine,
            result.Candidates.Select(item => $"Python {item.Version}  ·  {item.Path}")) :
            "常用位置未找到可运行的 Linux Python 3.9 或更高版本。可手动填写服务器上的绝对路径。";
        ShowReport(found ? "发现可用 Python" : "未找到可用 Python", detail, found);
    }

    private async Task CheckReadinessAsync(CancellationToken token)
    {
        var profile = snapshot.Profile;
        string? path = null;
        if (profile.UseFixedEntry && !TryReadPython(out path))
            return;
        var result = await ServerSetupService.CheckReadinessAsync(profile, path, token);
        if (!IsDisposed && !token.IsCancellationRequested)
            ShowReport(result.Success ? "连接准备检查通过" : "连接准备检查发现问题", result.Detail, result.Success);
    }

    private async Task InspectAsync(CancellationToken token)
    {
        if (!TryReadPython(out var path))
            return;
        var result = await ServerSetupService.InspectAsync(snapshot.Profile, path, snapshot.BackendPort, token);
        if (!IsDisposed && !token.IsCancellationRequested)
            ShowReport(result.Success ? "固定入口检查通过" : "固定入口检查发现问题", result.Detail, result.Success);
    }

    private void AskToInstall()
    {
        if (busy || ReadSnapshot() is not { CanChangeMode: true } current || !TryReadPython(out var path))
            return;
        var profile = current.Profile;
        pendingInstall = (profile, path);
        status.ForeColor = TrayPalette.Amber;
        status.Text = $"确认在 {(profile.DisplayName ?? profile.Alias)} 上安装并启动转接程序？";
        report.Text = $"转接程序会在服务器的 127.0.0.1:{profile.RemotePort} 监听。安装成功后，此配置将使用固定入口。";
        RefreshActions();
        cancelInstall.Focus();
    }

    private async Task InstallAsync()
    {
        if (busy || ReadSnapshot() is not { CanChangeMode: true } current ||
            pendingInstall is not { } pending || !SameInstallationTarget(pending.Profile, current.Profile))
            return;
        pendingInstall = null;

        await ExecuteAsync("正在安装并核实转接程序…", async token =>
        {
            var result = await ServerSetupService.InstallAsync(current.Profile, pending.Python, token);
            if (IsDisposed || token.IsCancellationRequested)
                return;
            if (!result.Success)
            {
                ShowReport("固定入口安装未完成", result.Detail, success: false);
                return;
            }
            var latest = ReadSnapshot();
            if (latest is not { CanChangeMode: true } || !SameInstallationTarget(pending.Profile, latest.Profile))
            {
                ShowReport("转接程序已安装", result.Detail + " 连接状态或 SSH 配置已变更，请保持隧道断开后再启用固定入口。", success: false);
                return;
            }
            SaveSelection(latest.Profile with { FixedEntryPythonPath = pending.Python, UseFixedEntry = true },
                "固定入口已安装并启用", result.Detail, installed: true);
        }, writing: true);
    }

    private async Task ExecuteAsync(string heading, Func<CancellationToken, Task> action, bool writing = false)
    {
        if (busy || (!writing && ReadSnapshot() is null))
            return;
        busy = true;
        installing = writing;
        var token = lifetime.Token;
        status.ForeColor = TrayPalette.Muted;
        status.Text = heading;
        report.Clear();
        RefreshActions();
        try
        {
            if (writing)
                BusyChanged?.Invoke(this, EventArgs.Empty);
            await action(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or Win32Exception)
        {
            if (!IsDisposed && !token.IsCancellationRequested)
                ShowReport("无法完成操作", !File.Exists(ProfileSsh.Executable) ? "找不到 Windows OpenSSH 客户端。" :
                    "CATunnel 未能完成此次请求。请核实 SSH 配置、服务器连通性和应用安装文件。", success: false);
        }
        finally
        {
            busy = false;
            installing = false;
            if (!IsDisposed)
            {
                RefreshActions();
                if (writing)
                    BusyChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void SaveProfile(bool? fixedEntry = null)
    {
        if (busy || ReadSnapshot() is not { CanChangeMode: true } current || !TryReadPython(out var path))
            return;
        SaveSelection(current.Profile with { FixedEntryPythonPath = path, UseFixedEntry = fixedEntry ?? current.Profile.UseFixedEntry },
            fixedEntry == false && current.Profile.UseFixedEntry ? "已切换为临时转发" : "已保存 Python 设置", "");
    }

    private void SaveSelection(ManagedProfile updated, string heading, string detail, bool installed = false)
    {
        try
        {
            saveProfile(updated);
            ReadSnapshot();
            ShowReport(heading, detail, success: true);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            ShowReport(installed ? "转接程序已安装，配置保存失败" : "无法保存固定入口设置", error.Message, success: false);
        }
    }

    private bool TryReadPython(out string? path)
    {
        if (ServerSetupService.TryNormalizePython(PythonInput, out path))
            return true;
        ShowReport("Python 路径无效", "请输入服务器上 Python 的绝对路径，或留空使用 PATH 中的 python3。", success: false);
        python.Focus();
        return false;
    }

    private void RefreshActions()
    {
        var canWrite = snapshot.CanChangeMode;
        var confirming = pendingInstall is not null;
        mode.Text = $"{(snapshot.Profile.UseFixedEntry ? "固定入口" : "临时转发")}  ·  远端 127.0.0.1:{snapshot.Profile.RemotePort}" +
            (canWrite ? "" : "  ·  断开隧道后可修改设置");
        findPython.Enabled = readiness.Enabled = inspect.Enabled = !busy && !confirming;
        python.Enabled = !busy && !confirming && canWrite;
        install.Enabled = save.Enabled = switchTemporary.Enabled = !busy;
        switchTemporary.Visible = snapshot.Profile.UseFixedEntry;
        editActions.Visible = canWrite && !confirming;
        confirmActions.Visible = canWrite && confirming;
    }

    private static bool SameInstallationTarget(ManagedProfile before, ManagedProfile after) =>
        before.Alias == after.Alias && before.HostName == after.HostName && before.UserName == after.UserName &&
        before.SshPort == after.SshPort && before.IdentityFile == after.IdentityFile && before.RemotePort == after.RemotePort;

    private void ShowReport(string heading, string detail, bool success)
    {
        status.ForeColor = success ? TrayPalette.Green : TrayPalette.Red;
        status.Text = heading;
        report.Text = detail;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            lifetime.Cancel();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Label Label(string text, Font font, Color color, int top) => new()
    {
        Text = text, AutoSize = true, Font = font, ForeColor = color,
        UseMnemonic = false, Dock = DockStyle.Fill, Margin = new Padding(0, top, 0, 0)
    };

    private static DashboardButton ActionButton(string text, int width, bool primary = false) => new(text, primary)
    {
        Size = new Size(width, 37), Margin = new Padding(0, 0, 7, 0)
    };

    private static FlowLayoutPanel ActionRow(params Control[] buttons)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 0),
            WrapContents = false
        };
        row.Controls.AddRange(buttons);
        return row;
    }
}
