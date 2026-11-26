namespace CATunnel.Windows;

internal sealed class ProfileEditorDialog : Form
{
    public ManagedProfile? UpdatedProfile { get; private set; }
    public bool RemoveRequested { get; private set; }

    public ProfileEditorDialog(ManagedProfile? original, bool canChangeEndpoint,
        IReadOnlyList<ManagedProfile> currentProfiles)
    {
        Text = original is null ? "添加服务器" : $"服务器设置 · {original.DisplayName ?? original.Alias}";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        Font = TrayPalette.Body;
        BackColor = TrayPalette.Canvas;
        ForeColor = TrayPalette.Ink;
        Padding = new Padding(22, 13, 22, 8);
        var editor = new ProfileEditorPanel(original, canChangeEndpoint, () => currentProfiles,
            profile => { UpdatedProfile = profile; DialogResult = DialogResult.OK; },
            original is null ? null : () => { RemoveRequested = true; DialogResult = DialogResult.OK; },
            () => DialogResult = DialogResult.Cancel)
        {
            Dock = DockStyle.Fill
        };
        ClientSize = new Size(711, editor.PreferredPanelHeight + Padding.Vertical);
        Controls.Add(editor);
        AcceptButton = editor.SaveButton;
        CancelButton = editor.CancelButton;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
    }
}
