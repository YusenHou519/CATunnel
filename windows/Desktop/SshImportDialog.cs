namespace CATunnel.Windows;

internal sealed class SshImportDialog : Form
{
    private sealed record Candidate(ManagedProfile Profile, bool IsNew)
    {
        public override string ToString() => $"{(IsNew ? "新增" : "更新")}  {Profile.Alias}  →  " +
            $"{Profile.UserName}@{Profile.HostName}  ·  SSH {Profile.SshPort ?? 22}";
    }

    public IReadOnlyList<ManagedProfile>? SelectedProfiles { get; private set; }

    public SshImportDialog(IReadOnlyList<ManagedProfile> current, SshMergeResult merge)
    {
        Text = "扫描 SSH 配置";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = false;
        Font = TrayPalette.Body;
        ForeColor = TrayPalette.Ink;
        BackColor = TrayPalette.Canvas;
        ClientSize = new Size(635, 375);
        MinimumSize = new Size(460, 320);
        var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill, Padding = new Padding(18) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 65));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 47));
        var description = new Label { Text = merge.Summary, Dock = DockStyle.Fill, ForeColor = TrayPalette.Muted };
        var choices = new CheckedListBox
        {
            AccessibleName = "可应用的 SSH 配置更改", Dock = DockStyle.Fill, CheckOnClick = true,
            IntegralHeight = false, HorizontalScrollbar = true, BackColor = TrayPalette.Chrome
        };
        var original = current.ToDictionary(profile => profile.Alias, StringComparer.OrdinalIgnoreCase);
        foreach (var profile in merge.Profiles)
            if (!original.TryGetValue(profile.Alias, out var previous) || profile != previous)
                choices.Items.Add(new Candidate(profile, previous is null), true);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var apply = new DashboardButton("应用选中项", primary: true) { Size = new Size(126, 35) };
        var cancel = new DashboardButton("取消") { DialogResult = DialogResult.Cancel, Size = new Size(92, 35) };
        actions.Controls.AddRange([apply, cancel]);
        apply.Click += (_, _) =>
        {
            var selected = choices.CheckedItems.OfType<Candidate>().Select(item => item.Profile)
                .ToDictionary(profile => profile.Alias, StringComparer.OrdinalIgnoreCase);
            if (selected.Count == 0)
                return;
            var profiles = current.Select(profile => selected.GetValueOrDefault(profile.Alias, profile)).ToList();
            profiles.AddRange(merge.Profiles.Where(profile => !original.ContainsKey(profile.Alias) && selected.ContainsKey(profile.Alias)));
            SelectedProfiles = profiles;
            DialogResult = DialogResult.OK;
        };
        choices.ItemCheck += (_, args) => apply.Enabled = choices.CheckedItems.Count +
            (args.NewValue == CheckState.Checked ? 1 : -1) > 0;
        layout.Controls.Add(description, 0, 0);
        layout.Controls.Add(choices, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        Controls.Add(layout);
        AcceptButton = apply;
        CancelButton = cancel;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
    }
}
