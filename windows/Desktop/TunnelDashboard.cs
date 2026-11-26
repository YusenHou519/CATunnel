using System.Text.RegularExpressions;

namespace CATunnel.Windows;

internal enum ServerSection { Settings, FixedEntry, Network, Log }

internal sealed class TunnelDashboard : Form
{
    private readonly TunnelManager manager;
    private readonly DesktopContext actions;
    private readonly Dictionary<string, ServerCard> cards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Panel viewport = new()
    {
        AutoScroll = true, BackColor = TrayPalette.Chrome, Dock = DockStyle.Fill,
        Padding = new Padding(28, 12, 28, 8), Margin = Padding.Empty, TabStop = false
    };
    private readonly TableLayoutPanel serverList = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
        ColumnCount = 1, RowCount = 1, Margin = Padding.Empty
    };
    private readonly Label emptyList = MakeLabel(TrayPalette.Body, TrayPalette.Muted);
    private string[] orderedAliases = [];
    private readonly ToolTip tips = new() { InitialDelay = 420, AutoPopDelay = 12000, ShowAlways = true };
    private readonly Icon brandIcon = TunnelBrand.CreateIcon();
    private readonly Bitmap brandImage;
    private readonly Label summary = MakeLabel(TrayPalette.Body, TrayPalette.Muted);
    private readonly DashboardButton checkAll = new("检测全部代理", primary: true);
    private readonly DashboardButton exit = new("退出 CATunnel")
        { Size = new Size(138, 38), Anchor = AnchorStyles.Right, Margin = Padding.Empty };
    private readonly CheckBox sshSync = new()
    {
        Text = "自动同步 SSH 配置", AutoCheck = false, AutoSize = true,
        Font = TrayPalette.Body, Cursor = Cursors.Hand, Margin = new Padding(6, 9, 0, 0)
    };
    private readonly CheckBox autoStart = new()
    {
        Text = "Windows 登录时启动", AutoCheck = false, Font = TrayPalette.Body,
        Cursor = Cursors.Hand, AccessibleName = "Windows 登录时启动"
    };

    public event EventHandler? ExitRequested;

    public TunnelDashboard(TunnelManager manager, DesktopContext actions)
    {
        SuspendLayout();
        this.manager = manager;
        this.actions = actions;
        brandImage = brandIcon.ToBitmap();
        Text = "CATunnel Windows";
        Icon = brandIcon;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        FormBorderStyle = FormBorderStyle.Sizable;
        Font = TrayPalette.Body;
        ClientSize = new Size(1000, 650);
        MinimumSize = new Size(760, 555);
        BackColor = TrayPalette.Chrome;
        ForeColor = TrayPalette.Ink;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = Padding.Empty };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 103));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        root.Controls.Add(BuildHeader(actions.ProbeAll), 0, 0);
        root.Controls.Add(BuildProfileToolbar(), 0, 1);
        root.Controls.Add(BuildConnections(), 0, 2);
        root.Controls.Add(BuildFooter(actions.SetAutoStart), 0, 3);
        Controls.Add(root);
        UpdateSnapshots(manager.GetSnapshots());
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(performLayout: true);
    }

    public void SetAutoStart(bool enabled) => autoStart.Checked = enabled;
    public void SetSshSync(bool enabled) => sshSync.Checked = enabled;
    public bool InstallInProgress => cards.Values.Any(card => card.InstallInProgress);
    public IEnumerable<string> EditingAliases => cards.Where(pair => pair.Value.Editing).Select(pair => pair.Key);

    public void UpdateSnapshots(IReadOnlyList<TunnelSnapshot> snapshots)
    {
        var aliases = snapshots.Select(snapshot => snapshot.Profile.Alias).ToArray();
        if (!orderedAliases.SequenceEqual(aliases, StringComparer.OrdinalIgnoreCase) || serverList.Controls.Count == 1)
            UpdateCards(aliases);
        foreach (var snapshot in snapshots)
        {
            if (cards.TryGetValue(snapshot.Profile.Alias, out var card))
                card.Render(snapshot);
        }

        var connected = snapshots.Count(snapshot => snapshot.CanProbe);
        summary.Text = $"{snapshots.Count} 台服务器  ·  {connected} 条隧道已连接";
        checkAll.Enabled = snapshots.Any(snapshot => snapshot.CanProbe && !snapshot.DiagnosticsRunning && snapshot.ProxyStatus != "检测中");
        UpdateExitButton();
    }

    private Control BuildHeader(Action onProbeAll)
    {
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = TrayPalette.Canvas, Margin = Padding.Empty,
            Padding = new Padding(28, 12, 28, 12), ColumnCount = 3, RowCount = 1
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 61));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 148));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var logo = new PictureBox
        {
            Image = brandImage, Size = new Size(43, 43), SizeMode = PictureBoxSizeMode.Zoom,
            Anchor = AnchorStyles.Left, TabStop = false, Margin = Padding.Empty
        };
        header.Controls.Add(logo);
        var brand = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Margin = Padding.Empty };
        brand.RowStyles.Add(new RowStyle(SizeType.Percent, 57));
        brand.RowStyles.Add(new RowStyle(SizeType.Percent, 43));
        var title = MakeLabel(TrayPalette.Title, alignment: ContentAlignment.BottomLeft);
        title.Text = "CATunnel";
        brand.Controls.Add(title, 0, 0);
        summary.TextAlign = ContentAlignment.MiddleLeft;
        brand.Controls.Add(summary, 0, 1);
        header.Controls.Add(brand, 1, 0);
        checkAll.Size = new Size(148, 42);
        checkAll.Anchor = AnchorStyles.Right;
        checkAll.Margin = Padding.Empty;
        checkAll.Click += (_, _) => onProbeAll();
        tips.SetToolTip(checkAll, "从每台已连接的服务器通过代理检测 ChatGPT、OpenAI、Claude 和 Google");
        header.Controls.Add(checkAll, 2, 0);
        return header;
    }

    private Control BuildProfileToolbar()
    {
        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = TrayPalette.Chrome, Margin = Padding.Empty,
            Padding = new Padding(28, 8, 28, 0), WrapContents = false
        };
        var add = new DashboardButton("添加服务器") { Size = new Size(126, 36), Margin = new Padding(0, 0, 9, 0) };
        var scan = new DashboardButton("扫描 SSH") { Size = new Size(112, 36), Margin = new Padding(0, 0, 9, 0) };
        add.Click += (_, _) => actions.AddProfile();
        scan.Click += async (_, _) => await actions.ScanSshAsync(manual: true);
        sshSync.Click += (_, _) => actions.SetSshSync(!sshSync.Checked);
        tips.SetToolTip(scan, "读取当前用户的 SSH 配置，并预览可以导入的配置");
        tips.SetToolTip(sshSync, "登录后及每分钟扫描 SSH 配置。导入的服务器默认保持断开");
        toolbar.Controls.AddRange([add, scan, sshSync]);
        return toolbar;
    }

    private Control BuildConnections()
    {
        serverList.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        serverList.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));

        var headings = ServerGrid(TrayPalette.Chrome);
        headings.Padding = new Padding(17, 0, 17, 0);
        string[] titles = ["服务器", "SSH 隧道", "代理检测", "操作"];
        for (var column = 0; column < titles.Length; column++)
        {
            var label = MakeLabel(TrayPalette.Strong, TrayPalette.Muted);
            label.BackColor = TrayPalette.Chrome;
            label.Text = titles[column];
            headings.Controls.Add(label, column, 0);
        }
        serverList.Controls.Add(headings, 0, 0);
        emptyList.Text = "暂无服务器。可以添加服务器，或扫描 Windows OpenSSH 配置。";
        emptyList.BackColor = TrayPalette.Chrome;
        viewport.Controls.Add(serverList);
        return viewport;
    }

    private void UpdateCards(string[] aliases)
    {
        serverList.SuspendLayout();
        try
        {
            foreach (var removed in orderedAliases.Except(aliases, StringComparer.OrdinalIgnoreCase))
            {
                cards[removed].Surface.Dispose();
                cards.Remove(removed);
            }
            serverList.Controls.Remove(emptyList);
            foreach (var card in cards.Values)
                serverList.Controls.Remove(card.Surface);
            while (serverList.RowStyles.Count > 1)
                serverList.RowStyles.RemoveAt(serverList.RowStyles.Count - 1);
            serverList.RowCount = 1 + Math.Max(1, aliases.Length);
            var scale = IsHandleCreated ? DeviceDpi / 96F : 1F;
            if (aliases.Length == 0)
            {
                serverList.RowStyles.Add(new RowStyle(SizeType.Absolute, 64 * scale));
                serverList.Controls.Add(emptyList, 0, 1);
            }
            for (var index = 0; index < aliases.Length; index++)
            {
                var alias = aliases[index];
                if (!cards.TryGetValue(alias, out var card))
                {
                    card = new ServerCard(alias, manager, actions, tips, PrepareExpansion, CardLayoutChanged, UpdateExitButton);
                    if (scale != 1F)
                        card.Surface.Scale(new SizeF(scale, scale));
                    cards.Add(alias, card);
                }
                serverList.RowStyles.Add(new RowStyle(SizeType.Absolute, card.LogicalHeight * scale));
                serverList.Controls.Add(card.Surface, 0, index + 1);
            }
            orderedAliases = aliases;
        }
        finally { serverList.ResumeLayout(performLayout: true); }
    }

    private bool PrepareExpansion(ServerCard next)
    {
        var previous = cards.Values.FirstOrDefault(card => card != next && card.IsExpanded);
        if (previous is null)
            return true;
        if (previous.InstallInProgress)
        {
            CardLayoutChanged(previous, true);
            return false;
        }
        previous.CollapseDetails();
        return true;
    }

    private void CardLayoutChanged(ServerCard card, bool reveal)
    {
        var row = serverList.GetRow(card.Surface);
        if (row < 1)
            return;
        serverList.RowStyles[row].Height = card.LogicalHeight * DeviceDpi / 96F;
        serverList.PerformLayout();
        viewport.PerformLayout();
        if (!reveal || !card.Surface.IsHandleCreated)
            return;

        var top = viewport.PointToClient(card.Surface.PointToScreen(Point.Empty)).Y;
        if (top < viewport.Padding.Top || top + card.Surface.Height > viewport.ClientSize.Height)
        {
            var previous = viewport.AutoScrollPosition;
            viewport.AutoScrollPosition = new Point(-previous.X, Math.Max(0, -previous.Y + top));
        }
    }

    private void UpdateExitButton()
    {
        exit.Enabled = !InstallInProgress;
        tips.SetToolTip(exit, exit.Enabled ? "退出应用并断开这台电脑维护的隧道" : "等待固定入口安装完成后即可退出");
    }

    private Control BuildFooter(Action<bool> setAutoStart)
    {
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = TrayPalette.Canvas, Margin = Padding.Empty,
            Padding = new Padding(28, 0, 28, 0), ColumnCount = 3, RowCount = 1
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 138));
        footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        autoStart.Dock = DockStyle.Fill;
        autoStart.Margin = Padding.Empty;
        autoStart.Click += (_, _) => setAutoStart(!autoStart.Checked);
        footer.Controls.Add(autoStart, 0, 0);

        var note = MakeLabel(TrayPalette.Small, TrayPalette.Muted, ContentAlignment.MiddleRight);
        note.Text = "窗口最小化后，隧道继续运行";
        note.Margin = new Padding(0, 0, 18, 0);
        footer.Controls.Add(note, 1, 0);

        exit.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
        footer.Controls.Add(exit, 2, 0);
        return footer;
    }

    private static TableLayoutPanel ServerGrid(Color surface)
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = surface, Margin = Padding.Empty,
            ColumnCount = 4, RowCount = 1, GrowStyle = TableLayoutPanelGrowStyle.FixedSize
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 41));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 31));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 270));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        return grid;
    }

    private static TableLayoutPanel Stack(int upperHeight, int lowerHeight)
    {
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = TrayPalette.Canvas, Margin = new Padding(0, 4, 6, 0),
            ColumnCount = 1, RowCount = 3
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        stack.RowStyles.Add(new RowStyle(SizeType.Absolute, upperHeight));
        stack.RowStyles.Add(new RowStyle(SizeType.Absolute, lowerHeight));
        stack.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        return stack;
    }

    private static Label MakeLabel(Font font, Color? color = null,
        ContentAlignment alignment = ContentAlignment.MiddleLeft) => new()
    {
        Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = TrayPalette.Canvas,
        Font = font, ForeColor = color ?? TrayPalette.Ink, TextAlign = alignment,
        AutoEllipsis = true, UseMnemonic = false
    };

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            WindowState = FormWindowState.Minimized;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            tips.Dispose();
            emptyList.Dispose();
            brandImage.Dispose();
            brandIcon.Dispose();
        }
    }

    private sealed class ServerCard
    {
        private const int SummaryHeight = 88;
        private const int DetailsPadding = 11;
        private static readonly Regex HttpCode = new(@"\bHTTP [1-5]\d\d\b");
        private readonly string alias;
        private readonly TunnelManager manager;
        private readonly DesktopContext commands;
        private readonly ToolTip tips;
        private readonly Func<ServerCard, bool> prepareExpansion;
        private readonly Action<ServerCard, bool> onLayoutChanged;
        private readonly Action onBusyChanged;
        private readonly Panel details = new()
        {
            Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(0, DetailsPadding, 0, 0), Visible = false
        };
        private readonly Button expand = new()
        {
            Text = "▸", Font = TrayPalette.Strong, Dock = DockStyle.Fill, Margin = new Padding(0, 3, 4, 3),
            FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false, BackColor = TrayPalette.Canvas,
            ForeColor = TrayPalette.Muted, Cursor = Cursors.Hand, UseMnemonic = false
        };
        private readonly Label name = MakeLabel(TrayPalette.Server);
        private readonly Label route = MakeLabel(TrayPalette.Small, TrayPalette.Muted);
        private readonly Label target = MakeLabel(TrayPalette.Small, TrayPalette.Muted);
        private readonly Label sshState = MakeLabel(TrayPalette.Strong);
        private readonly Label sshDetail = MakeLabel(TrayPalette.Small, TrayPalette.Muted);
        private readonly Label proxyState = MakeLabel(TrayPalette.Strong);
        private readonly Label proxyDetail = MakeLabel(TrayPalette.Small, TrayPalette.Muted);
        private readonly StatusDot sshDot = new();
        private readonly StatusDot proxyDot = new();
        private readonly DashboardButton toggle = new("连接", primary: true);
        private readonly DashboardButton detect = new("检测");
        private readonly Dictionary<ServerSection, DashboardButton> sectionButtons = [];
        private Control? detailPanel;
        private ServerSection? openSection;
        private ServerSection lastSection = ServerSection.Network;

        public DashboardCard Surface { get; } = new() { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10) };
        public bool IsExpanded => openSection is not null;
        public bool InstallInProgress => detailPanel is ServerSetupPanel { CanCollapse: false };
        public bool Editing => openSection is ServerSection.Settings or ServerSection.FixedEntry;
        public int LogicalHeight => SummaryHeight + 24 + (detailPanel switch
        {
            ProfileEditorPanel editor => editor.PreferredPanelHeight + DetailsPadding,
            ServerSetupPanel => 360 + DetailsPadding,
            NetworkResultsPanel => 296 + DetailsPadding,
            TunnelLogPanel => 260 + DetailsPadding,
            _ => 0
        });

        public ServerCard(string alias, TunnelManager manager, DesktopContext commands, ToolTip tips,
            Func<ServerCard, bool> prepareExpansion, Action<ServerCard, bool> onLayoutChanged, Action onBusyChanged)
        {
            this.alias = alias;
            this.manager = manager;
            this.commands = commands;
            this.tips = tips;
            this.prepareExpansion = prepareExpansion;
            this.onLayoutChanged = onLayoutChanged;
            this.onBusyChanged = onBusyChanged;
            Surface.AccessibleName = $"{alias} 服务器";
            var grid = ServerGrid(TrayPalette.Canvas);
            var server = Stack(35, 20);
            var title = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 2, RowCount = 1 };
            title.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 27));
            title.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            expand.FlatAppearance.BorderSize = 0;
            expand.FlatAppearance.MouseOverBackColor = TrayPalette.Chrome;
            expand.FlatAppearance.MouseDownBackColor = TrayPalette.Line;
            expand.Click += (_, _) => ToggleDetails();
            name.Cursor = Cursors.Hand;
            name.Click += (_, _) => { expand.Focus(); ToggleDetails(); };
            name.Text = alias;
            title.Controls.Add(expand, 0, 0);
            title.Controls.Add(name, 1, 0);
            server.Controls.Add(title, 0, 0);
            server.Controls.Add(route, 0, 1);
            server.Controls.Add(target, 0, 2);
            grid.Controls.Add(server, 0, 0);
            grid.Controls.Add(BuildStatus(sshState, sshDetail, sshDot), 1, 0);
            grid.Controls.Add(BuildStatus(proxyState, proxyDetail, proxyDot), 2, 0);

            toggle.AccessibleName = $"连接 {alias}";
            toggle.Click += (_, _) =>
            {
                if (InstallInProgress || Current() is not { } snapshot)
                    return;
                if (snapshot.Desired)
                    manager.Stop(alias);
                else
                    manager.Start(alias);
                Refresh();
            };
            detect.AccessibleName = $"检测 {alias} 的代理";
            detect.Click += (_, _) =>
            {
                if (!OpenDetails(ServerSection.Network))
                    return;
                manager.Probe(alias);
                if (detailPanel is NetworkResultsPanel reports)
                    reports.FollowLatest();
                Refresh();
            };
            tips.SetToolTip(detect, "开始检测并在卡片内查看连通性报告");

            var actions = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, Margin = Padding.Empty,
                Padding = new Padding(0, 5, 0, 0)
            };
            for (var column = 0; column < 3; column++)
                actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3));
            actions.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
            actions.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var edit = Button("设置", ServerSection.Settings);
            var setup = Button("固定入口", ServerSection.FixedEntry);
            var report = Button("诊断记录", ServerSection.Network);
            var log = Button("日志", ServerSection.Log);
            DashboardButton[] buttons = [toggle, detect, edit, setup, report, log];
            for (var index = 0; index < buttons.Length; index++)
            {
                var button = buttons[index];
                button.Dock = DockStyle.Fill;
                button.Margin = new Padding(0, 0, index % 3 == 2 ? 0 : 5, index < 3 ? 5 : 12);
                actions.Controls.Add(button, index % 3, index / 3);
            }
            tips.SetToolTip(setup, "检查连接准备情况、查找远端 Python、安装或检查固定入口");
            grid.Controls.Add(actions, 3, 0);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, SummaryHeight));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            details.Paint += (_, args) =>
            {
                using var pen = new Pen(TrayPalette.Line);
                args.Graphics.DrawLine(pen, 0, 0, details.Width, 0);
            };
            layout.Controls.Add(grid, 0, 0);
            layout.Controls.Add(details, 0, 1);
            Surface.Controls.Add(layout);
            UpdateSectionControls();

            DashboardButton Button(string text, ServerSection section)
            {
                var button = new DashboardButton(text) { AccessibleName = $"{alias} {text}" };
                button.Click += (_, _) => OpenDetails(section);
                sectionButtons.Add(section, button);
                return button;
            }
        }

        private void ToggleDetails()
        {
            if (openSection is null)
                OpenDetails(lastSection);
            else
                CollapseDetails();
        }

        private bool OpenDetails(ServerSection section)
        {
            if (InstallInProgress)
                return false;
            if (section == openSection)
                return true;
            if (!prepareExpansion(this) || commands.CreateServerSection(alias, section, CollapseDetails) is not { } next)
                return false;
            DisposeDetails();
            lastSection = section;
            openSection = section;
            detailPanel = next;
            next.Dock = DockStyle.Fill;
            next.Margin = Padding.Empty;
            var scale = Surface.DeviceDpi / 96F;
            if (scale != 1F)
                next.Scale(new SizeF(scale, scale));
            if (next is ServerSetupPanel setup)
                setup.BusyChanged += SetupBusyChanged;
            details.Controls.Add(next);
            details.Visible = true;
            UpdateSectionControls();
            onLayoutChanged(this, true);
            return true;
        }

        public void CollapseDetails()
        {
            if (InstallInProgress || openSection is null)
                return;
            if (details.ContainsFocus)
                expand.Focus();
            DisposeDetails();
            details.Visible = false;
            openSection = null;
            UpdateSectionControls();
            onLayoutChanged(this, false);
        }

        private void DisposeDetails()
        {
            if (detailPanel is null)
                return;
            if (detailPanel is ServerSetupPanel setup)
                setup.BusyChanged -= SetupBusyChanged;
            details.Controls.Remove(detailPanel);
            detailPanel.Dispose();
            detailPanel = null;
        }

        private void SetupBusyChanged(object? sender, EventArgs e)
        {
            UpdateSectionControls();
            Refresh();
            onBusyChanged();
        }

        private void UpdateSectionControls()
        {
            var expanded = openSection is not null;
            expand.Text = expanded ? "▾" : "▸";
            expand.AccessibleName = $"{(expanded ? "收起" : "展开")} {alias} 卡片";
            expand.Enabled = !InstallInProgress;
            tips.SetToolTip(expand, expand.AccessibleName);
            foreach (var (section, button) in sectionButtons)
            {
                button.SetSelected(openSection == section);
                button.Enabled = !InstallInProgress;
            }
        }

        private static Control BuildStatus(Label label, Label detail, StatusDot dot)
        {
            var stack = Stack(35, 23);
            var first = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            first.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 18));
            first.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            first.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            dot.Anchor = AnchorStyles.Left;
            dot.Margin = Padding.Empty;
            first.Controls.Add(dot, 0, 0);
            first.Controls.Add(label, 1, 0);
            stack.Controls.Add(first, 0, 0);
            stack.Controls.Add(detail, 0, 1);
            return stack;
        }

        private TunnelSnapshot? Current() => manager.GetSnapshots().FirstOrDefault(snapshot =>
            snapshot.Profile.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));

        private void Refresh()
        {
            if (Current() is { } snapshot)
                Render(snapshot);
        }

        public void Render(TunnelSnapshot snapshot)
        {
            var profile = snapshot.Profile;
            if (detailPanel is ProfileEditorPanel editor)
                editor.UpdateAvailability(snapshot.CanChangeMode);
            if (detailPanel is ServerSetupPanel setup)
                setup.UpdateSnapshot(snapshot);
            name.Text = profile.DisplayName ?? profile.Alias;
            route.Text = $"{(profile.UseFixedEntry ? "固定入口" : "服务器端口")}  127.0.0.1:{profile.RemotePort}";
            target.Text = $"Windows  127.0.0.1:{profile.LocalPort}";
            tips.SetToolTip(name, profile.HostName ?? profile.Alias);
            sshState.Text = snapshot.TunnelStatus;
            sshState.ForeColor = snapshot.CanProbe ? TrayPalette.Green : snapshot.TunnelStatus == "连接失败"
                ? TrayPalette.Red : snapshot.Desired ? TrayPalette.Amber : TrayPalette.Muted;
            sshDot.SetColor(sshState.ForeColor);
            sshDetail.Text = snapshot.CanProbe ? (profile.AutoReconnect ? "自动重连已开启" : "自动重连已关闭") : snapshot.Detail;

            proxyState.Text = snapshot.ProxyStatus;
            proxyState.ForeColor = snapshot.ProxyStatus switch
            {
                "可达" => TrayPalette.Green,
                "检测失败" or "本机端口不可达" => TrayPalette.Red,
                "检测中" => TrayPalette.Blue,
                _ => TrayPalette.Muted
            };
            proxyDot.SetColor(proxyState.ForeColor);
            var http = snapshot.ProxyStatus == "可达" ? HttpCode.Match(snapshot.Detail).Value : "";
            proxyDetail.Text = snapshot.CanProbe && snapshot.ProxyStatus == "检测失败" ? snapshot.Detail
                : http.Length == 0 ? "ChatGPT" : $"ChatGPT · {http}";
            tips.SetToolTip(sshState, snapshot.Detail);
            tips.SetToolTip(sshDetail, snapshot.Detail);
            tips.SetToolTip(proxyState, snapshot.Detail);
            tips.SetToolTip(proxyDetail, snapshot.Detail);

            var text = snapshot.Desired ? "断开" : "连接";
            if (toggle.Text != text)
            {
                toggle.Text = text;
                toggle.AccessibleName = $"{text} {alias}";
                toggle.SetPrimary(!snapshot.Desired);
            }
            toggle.Enabled = !InstallInProgress && snapshot.TunnelStatus is not ("正在断开" or "系统休眠");
            var checking = snapshot.DiagnosticsRunning || snapshot.ProxyStatus == "检测中";
            detect.Enabled = !InstallInProgress && snapshot.CanProbe && !checking;
            detect.Text = checking ? "检测中…" : "检测";
        }
    }
}
