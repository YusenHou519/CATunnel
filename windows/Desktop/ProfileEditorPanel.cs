namespace CATunnel.Windows;

internal sealed class ProfileEditorPanel : Panel
{
    private readonly TextBox alias = Field("SSH 别名 / 配置名");
    private readonly TextBox name = Field("显示名称");
    private readonly TextBox host = Field("主机名或 IP", 253);
    private readonly TextBox user = Field("SSH 用户");
    private readonly TextBox identity = Field("私钥路径", 1024);
    private readonly NumericUpDown sshPort = Port("SSH 端口", 22);
    private readonly NumericUpDown remotePort = Port("Linux 代理端口", 17892, 1024);
    private readonly NumericUpDown localPort = Port("Windows 代理端口", 7890);
    private readonly CheckBox useAlias = Option("使用 Windows OpenSSH 配置中的别名");
    private readonly CheckBox autoConnect = Option("CATunnel 启动时连接本服务器");
    private readonly CheckBox autoReconnect = Option("断线或 Windows 唤醒后自动重连");
    private readonly CheckBox retryConflicts = Option("远端转发建立失败后也持续重试");
    private readonly CheckBox assessRisk = Option("手动检测时允许将出口 IP 发送至 Net.Coffee 查询风险");
    private readonly CheckBox syncSource = Option("保留与扫描到的 SSH 配置的同步关联");
    private readonly DashboardButton browse = new("浏览…") { Dock = DockStyle.Fill, Margin = new Padding(5, 1, 1, 2) };
    private readonly DashboardButton saveButton = new("保存", primary: true) { Size = new Size(95, 35) };
    private readonly DashboardButton cancelButton = new("取消") { Size = new Size(95, 35) };
    private readonly DashboardButton removeButton = new("删除服务器") { Size = new Size(112, 35) };
    private readonly Label note = new()
    {
        Dock = DockStyle.Fill, Font = TrayPalette.Small, ForeColor = TrayPalette.Muted,
        TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false
    };
    private ManagedProfile? original;
    private bool canChangeEndpoint;
    private bool confirmRemoval;

    public int PreferredPanelHeight { get; }
    public IButtonControl SaveButton => saveButton;
    public IButtonControl CancelButton => cancelButton;

    public ProfileEditorPanel(ManagedProfile? original, bool canChangeEndpoint,
        Func<IReadOnlyList<ManagedProfile>> getProfiles, Action<ManagedProfile> save, Action? remove, Action close)
    {
        this.original = original;
        this.canChangeEndpoint = canChangeEndpoint;
        Font = TrayPalette.Body;
        BackColor = TrayPalette.Canvas;
        ForeColor = TrayPalette.Ink;
        Margin = Padding.Empty;

        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 4, Padding = new Padding(0, 4, 0, 3), Margin = Padding.Empty
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 154));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 129));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        var height = table.Padding.Vertical;

        if (original is not null)
        {
            alias.Text = original.Alias;
            name.Text = original.DisplayName ?? "";
            host.Text = original.HostName ?? "";
            user.Text = original.UserName ?? "";
            identity.Text = original.IdentityFile ?? "";
            sshPort.Value = original.SshPort ?? 22;
            remotePort.Value = original.RemotePort;
            localPort.Value = original.LocalPort;
            autoConnect.Checked = original.AutoConnect;
            retryConflicts.Checked = original.KeepRetryingForwardingFailure;
            assessRisk.Checked = original.AssessIpRisk;
            syncSource.Checked = original.ImportedAlias is not null;
        }
        alias.ReadOnly = original is not null;
        useAlias.Checked = original?.HostName is null;
        autoReconnect.Checked = original?.AutoReconnect ?? true;
        browse.Click += (_, _) =>
        {
            using var picker = new OpenFileDialog { Title = "选择 SSH 私钥", CheckFileExists = true };
            if (picker.ShowDialog(this) == DialogResult.OK)
                identity.Text = picker.FileName;
        };
        var identityRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        identityRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        identityRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 83));
        identityRow.Controls.Add(identity, 0, 0);
        identityRow.Controls.Add(browse, 1, 0);

        AddPair("SSH 别名 / 配置名", alias, "显示名称", name);
        AddWide(useAlias, 29);
        AddPair("主机名或 IP", host, "SSH 用户", user);
        AddPair("SSH 端口", sshPort, "私钥路径", identityRow);
        AddPair("远端代理端口", remotePort, "本机代理端口", localPort);
        AddWide(autoConnect, 28);
        AddWide(autoReconnect, 28);
        AddWide(retryConflicts, 28);
        AddWide(assessRisk, 28);
        if (original?.ImportedAlias is not null)
            AddWide(syncSource, 28);
        AddWide(note, 40);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Margin = Padding.Empty
        };
        footer.Controls.AddRange([saveButton, cancelButton]);
        if (remove is not null)
            footer.Controls.Add(removeButton);
        AddWide(footer, 44);
        PreferredPanelHeight = height;
        Height = PreferredPanelHeight;
        Controls.Add(table);

        saveButton.Click += (_, _) => Save(getProfiles, save);
        cancelButton.Click += (_, _) =>
        {
            if (confirmRemoval)
                SetRemovalConfirmation(false);
            else
                close();
        };
        removeButton.Click += (_, _) =>
        {
            if (!this.canChangeEndpoint || remove is null)
                return;
            if (!confirmRemoval)
            {
                SetRemovalConfirmation(true);
                return;
            }
            try
            {
                remove();
                if (!IsDisposed)
                    SetRemovalConfirmation(false);
            }
            catch (Exception error) when (IsConfigurationError(error))
            {
                SetRemovalConfirmation(false);
                ShowStatus($"无法删除服务器。{error.Message}", TrayPalette.Red);
            }
        };
        useAlias.CheckedChanged += (_, _) => UpdateFields();
        autoReconnect.CheckedChanged += (_, _) => UpdateFields();
        UpdateFields();
        ShowAvailability();

        int AddRow(int rowHeight)
        {
            var row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, rowHeight));
            height += rowHeight;
            return row;
        }

        void AddField(string title, Control control, int row, int column)
        {
            table.Controls.Add(new Label
            {
                Text = title, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(column == 0 ? 0 : 13, 0, 0, 0), UseMnemonic = false
            }, column, row);
            if (control is NumericUpDown port)
            {
                var field = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
                port.Location = new Point(2, 3);
                field.Controls.Add(port);
                control = field;
            }
            table.Controls.Add(control, column + 1, row);
        }

        void AddPair(string firstLabel, Control first, string secondLabel, Control second)
        {
            var row = AddRow(36);
            AddField(firstLabel, first, row, 0);
            AddField(secondLabel, second, row, 2);
        }

        void AddWide(Control control, int rowHeight)
        {
            table.Controls.Add(control, 0, AddRow(rowHeight));
            table.SetColumnSpan(control, 4);
        }
    }

    public void UpdateAvailability(bool canChangeEndpoint)
    {
        if (this.canChangeEndpoint == canChangeEndpoint)
            return;
        this.canChangeEndpoint = canChangeEndpoint;
        if (!canChangeEndpoint)
            SetRemovalConfirmation(false);
        UpdateFields();
        ShowAvailability();
    }

    private void UpdateFields()
    {
        useAlias.Enabled = canChangeEndpoint;
        host.Enabled = user.Enabled = sshPort.Enabled = identity.Enabled = browse.Enabled = canChangeEndpoint && !useAlias.Checked;
        remotePort.Enabled = localPort.Enabled = removeButton.Enabled = canChangeEndpoint;
        syncSource.Enabled = canChangeEndpoint && !useAlias.Checked && original?.ImportedAlias is not null;
        retryConflicts.Enabled = autoReconnect.Checked;
    }

    private void Save(Func<IReadOnlyList<ManagedProfile>> getProfiles, Action<ManagedProfile> save)
    {
        try
        {
            var profiles = getProfiles();
            if (original is not null && profiles.FirstOrDefault(item =>
                    item.Alias.Equals(original.Alias, StringComparison.OrdinalIgnoreCase)) != original)
            {
                ShowStatus("配置已更新。请折叠后重新打开设置再保存。", TrayPalette.Amber);
                return;
            }

            var profile = ReadDraft();
            var ignoredEndpointChanges = false;
            if (original is not null && !canChangeEndpoint)
            {
                var policies = original with
                {
                    DisplayName = profile.DisplayName, AutoConnect = profile.AutoConnect,
                    AutoReconnect = profile.AutoReconnect, KeepRetryingForwardingFailure = profile.KeepRetryingForwardingFailure,
                    AssessIpRisk = profile.AssessIpRisk
                };
                ignoredEndpointChanges = policies != profile;
                profile = policies;
            }
            var others = original is null ? profiles : profiles.Where(item =>
                !item.Alias.Equals(original.Alias, StringComparison.OrdinalIgnoreCase)).ToArray();
            TraySettings.ValidateProfiles([.. others, profile]);
            save(profile);
            if (IsDisposed)
                return;
            original = profile;
            UpdateFields();
            ShowStatus(ignoredEndpointChanges ? "名称和策略已保存。请先断开隧道，再保存连接参数。" : "设置已保存。",
                ignoredEndpointChanges ? TrayPalette.Amber : TrayPalette.Green);
        }
        catch (Exception error) when (IsConfigurationError(error))
        {
            ShowStatus(error.Message, TrayPalette.Red);
        }
    }

    private ManagedProfile ReadDraft()
    {
        var hostValue = useAlias.Checked ? null : host.Text.Trim();
        var sshPortValue = useAlias.Checked ? (int?)null : (int)sshPort.Value;
        if (original?.SshPort is null && sshPortValue == 22)
            sshPortValue = null;
        var profile = new ManagedProfile(alias.Text.Trim(), (int)remotePort.Value, (int)localPort.Value, autoConnect.Checked,
            original?.UseFixedEntry ?? false, original?.FixedEntryPythonPath, Optional(name.Text), hostValue,
            useAlias.Checked ? null : Optional(user.Text), sshPortValue, useAlias.Checked ? null : Optional(identity.Text),
            syncSource.Checked && !useAlias.Checked ? original?.ImportedAlias : null, autoReconnect.Checked,
            retryConflicts.Checked, assessRisk.Checked);
        if (original is not null && (!string.Equals(profile.HostName, original.HostName, StringComparison.OrdinalIgnoreCase) ||
            (profile.UserName, profile.SshPort, profile.RemotePort) != (original.UserName, original.SshPort, original.RemotePort)))
            profile = profile with { UseFixedEntry = false, FixedEntryPythonPath = null };
        return profile;
    }

    private void SetRemovalConfirmation(bool active)
    {
        confirmRemoval = active;
        removeButton.Text = active ? "确认删除" : "删除服务器";
        removeButton.AccessibleName = removeButton.Text;
        cancelButton.Text = active ? "取消删除" : "取消";
        cancelButton.AccessibleName = cancelButton.Text;
        saveButton.Enabled = !active;
        if (active)
            ShowStatus("再次点击「确认删除」会从 CATunnel 移除这台服务器。", TrayPalette.Red);
        else
            ShowAvailability();
    }

    private void ShowAvailability() => ShowStatus(canChangeEndpoint
        ? "SSH 主机指纹必须已通过本机 OpenSSH 验证。"
        : "隧道运行期间可修改名称和策略。断开后可修改连接参数或删除服务器。", TrayPalette.Muted);

    private void ShowStatus(string message, Color color)
    {
        note.Text = message;
        note.ForeColor = color;
    }

    private static bool IsConfigurationError(Exception error) => error is
        InvalidOperationException or IOException or UnauthorizedAccessException or System.Security.SecurityException;
    private static string? Optional(string value) => value.Trim() is { Length: > 0 } result ? result : null;
    private static TextBox Field(string name, int limit = 127) => new()
        { AccessibleName = name, Dock = DockStyle.Fill, MaxLength = limit, Margin = new Padding(2, 4, 2, 2) };
    private static CheckBox Option(string name) => new() { Text = name, Dock = DockStyle.Fill, Margin = Padding.Empty };
    private static NumericUpDown Port(string name, int value, int minimum = 1) => new()
        { AccessibleName = name, Minimum = minimum, Maximum = 65535, Value = value, Width = 99 };
}
