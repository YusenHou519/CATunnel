using Microsoft.Win32;

namespace CATunnel.Windows;

internal sealed class DesktopContext : ApplicationContext
{
    private readonly TraySettings settings;
    private readonly TunnelManager manager;
    private readonly TunnelDashboard dashboard;
    private readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer syncTimer = new() { Interval = 60_000 };
    private int refreshRequested;
    private bool exiting;
    private bool scanInProgress;
    private bool profileDialogOpen;

    public DesktopContext(TraySettings settings, TunnelManager manager, bool minimized, EventWaitHandle showRequest)
    {
        this.settings = settings;
        this.manager = manager;
        dashboard = new TunnelDashboard(manager, this);
        MainForm = dashboard;
        dashboard.ExitRequested += ExitRequested;

        manager.Changed += RequestRefresh;
        SystemEvents.PowerModeChanged += PowerModeChanged;
        syncTimer.Tick += async (_, _) => await ScanSshAsync(manual: false);
        refreshTimer.Tick += (_, _) =>
        {
            if (showRequest.WaitOne(0) && !exiting)
            {
                if (dashboard.WindowState == FormWindowState.Minimized)
                    dashboard.WindowState = FormWindowState.Normal;
                dashboard.Activate();
            }
            if (Interlocked.Exchange(ref refreshRequested, 0) != 0)
                RefreshSnapshots();
        };
        RefreshSnapshots();
        dashboard.SetAutoStart(settings.AutoStartEnabled);
        dashboard.SetSshSync(settings.SshSyncEnabled);
        dashboard.Shown += async (_, _) => await ScanSshAsync(manual: false);
        if (minimized)
            dashboard.WindowState = FormWindowState.Minimized;
        dashboard.Show();
        refreshTimer.Start();
        syncTimer.Start();
    }

    private void RequestRefresh() => Interlocked.Exchange(ref refreshRequested, 1);

    private void RefreshSnapshots()
    {
        if (!dashboard.IsDisposed)
            dashboard.UpdateSnapshots(manager.GetSnapshots());
    }

    public void ProbeAll()
    {
        foreach (var snapshot in manager.GetSnapshots().Where(snapshot => snapshot.CanProbe))
            manager.Probe(snapshot.Profile.Alias);
        RefreshSnapshots();
    }

    public void SetAutoStart(bool enabled)
    {
        try { settings.SetAutoStart(enabled); }
        catch (Exception error) { ShowError($"无法更改登录启动设置。\n{error.Message}"); }
        dashboard.SetAutoStart(settings.AutoStartEnabled);
    }

    public async void SetSshSync(bool enabled)
    {
        try { settings.SetSshSyncEnabled(enabled); }
        catch (Exception error) { ShowError($"无法更改 SSH 同步设置。\n{error.Message}"); }
        dashboard.SetSshSync(settings.SshSyncEnabled);
        if (settings.SshSyncEnabled)
            await ScanSshAsync(manual: false);
    }

    public async Task ScanSshAsync(bool manual)
    {
        if (exiting || profileDialogOpen || scanInProgress || (!manual && !settings.SshSyncEnabled))
            return;
        scanInProgress = true;
        try
        {
            var scan = await Task.Run(SshConfigImport.Scan);
            if (exiting || profileDialogOpen || (!manual && !settings.SshSyncEnabled))
                return;
            var active = manager.GetSnapshots().Where(snapshot => !snapshot.CanChangeMode)
                .Select(snapshot => snapshot.Profile.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);
            active.UnionWith(dashboard.EditingAliases);
            var baseline = settings.Profiles;
            var merge = SshConfigImport.Merge(baseline, scan, settings.IgnoredSshAliases, active.Contains);
            var changed = !baseline.SequenceEqual(merge.Profiles);
            if (manual && !changed)
            {
                MessageBox.Show(dashboard, merge.Summary, "扫描 SSH 配置", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!changed)
                return;
            if (!manual)
            {
                manager.ApplyProfiles(merge.Profiles, settings.SaveProfiles);
                return;
            }
            using var preview = new SshImportDialog(baseline, merge);
            if (preview.ShowDialog(dashboard) == DialogResult.OK && preview.SelectedProfiles is { } selected)
                ApplySelectedImports(baseline, selected);
        }
        catch (Exception error)
        {
            if (manual && !exiting)
                ShowError($"无法扫描或同步 SSH 配置。\n{error.Message}");
        }
        finally { scanInProgress = false; }
    }

    private void ApplySelectedImports(IReadOnlyList<ManagedProfile> baseline, IReadOnlyList<ManagedProfile> selected)
    {
        // The import preview can stay open while another card finishes installing a fixed entry.
        var original = baseline.ToDictionary(profile => profile.Alias, StringComparer.OrdinalIgnoreCase);
        var profiles = settings.Profiles.ToList();
        foreach (var profile in selected)
        {
            original.TryGetValue(profile.Alias, out var before);
            if (before == profile)
                continue;
            var index = profiles.FindIndex(current => current.Alias.Equals(profile.Alias, StringComparison.OrdinalIgnoreCase));
            if ((index < 0 ? null : profiles[index]) != before)
                throw new InvalidOperationException($"{profile.Alias} 的配置已变化，请重新扫描 SSH 配置。");
            if (index < 0)
                profiles.Add(profile);
            else
                profiles[index] = profile;
        }
        manager.ApplyProfiles(profiles, settings.SaveProfiles);
    }

    public void AddProfile()
    {
        using var editor = new ProfileEditorDialog(null, true, settings.Profiles);
        profileDialogOpen = true;
        try
        {
            if (editor.ShowDialog(dashboard) == DialogResult.OK && editor.UpdatedProfile is { } profile)
                SaveProfile(profile);
        }
        catch (Exception error) { ShowError($"无法保存服务器配置。\n{error.Message}"); }
        finally
        {
            profileDialogOpen = false;
            RefreshSnapshots();
        }
    }

    public Control? CreateServerSection(string alias, ServerSection section, Action collapse)
    {
        if (exiting || Find(alias) is not { } snapshot)
            return null;
        var name = snapshot.Profile.DisplayName ?? alias;
        return section switch
        {
            ServerSection.Settings => new ProfileEditorPanel(snapshot.Profile, snapshot.CanChangeMode, () => settings.Profiles,
                updated => SaveExistingProfile(alias, updated), () => RemoveProfile(alias), collapse),
            ServerSection.FixedEntry => new ServerSetupPanel(snapshot, () => Find(alias), updated => SaveExistingProfile(alias, updated)),
            ServerSection.Network => new NetworkResultsPanel(name, () => manager.GetReports(alias),
                () => Find(alias) is { } state && (state.DiagnosticsRunning || state.ProxyStatus == "检测中")),
            ServerSection.Log => new TunnelLogPanel(name, () => manager.GetLog(alias)),
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };
    }

    private void SaveExistingProfile(string alias, ManagedProfile updated)
    {
        var current = Find(alias) ?? throw new InvalidOperationException("此服务器已从 CATunnel 移除。");
        if (current.Profile.ImportedAlias is { } imported && updated.ImportedAlias is null)
            settings.ForgetImportedAlias(imported);
        SaveProfile(updated);
    }

    private void RemoveProfile(string alias)
    {
        if (Find(alias) is not { CanChangeMode: true } snapshot)
            throw new InvalidOperationException("请先断开当前隧道，再删除服务器。");
        settings.ForgetImportedAlias(snapshot.Profile.ImportedAlias ?? alias);
        manager.ApplyProfiles(settings.Profiles.Where(profile => !profile.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase))
            .ToArray(), settings.SaveProfiles);
    }

    private TunnelSnapshot? Find(string alias) => manager.GetSnapshots().FirstOrDefault(snapshot =>
        snapshot.Profile.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));

    private void SaveProfile(ManagedProfile updated)
    {
        var profiles = settings.Profiles.ToList();
        var index = profiles.FindIndex(profile => profile.Alias.Equals(updated.Alias, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            profiles.Add(updated);
        else
            profiles[index] = updated;
        if (!settings.Profiles.SequenceEqual(profiles))
            manager.ApplyProfiles(profiles, settings.SaveProfiles);
    }

    private void PowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Suspend)
            manager.Suspend();
        else if (args.Mode == PowerModes.Resume)
            manager.Resume();
    }

    private async void ExitRequested(object? sender, EventArgs args)
    {
        if (exiting || dashboard.InstallInProgress)
            return;
        exiting = true;
        syncTimer.Stop();
        dashboard.Enabled = false;

        try { await manager.ShutdownAsync(); }
        catch (Exception error) { ShowError($"退出时未能完成隧道清理。\n{error.Message}"); }
        finally { ExitThread(); }
    }

    private void ShowError(string message) =>
        MessageBox.Show(dashboard, message, "CATunnel", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            manager.Changed -= RequestRefresh;
            SystemEvents.PowerModeChanged -= PowerModeChanged;
            dashboard.ExitRequested -= ExitRequested;
            refreshTimer.Dispose();
            syncTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
