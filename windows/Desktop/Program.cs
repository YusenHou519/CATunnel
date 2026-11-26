namespace CATunnel.Windows;

internal static class Program
{
    private const string InstanceName = @"Local\CATunnelWindowsTray-v1";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Contains("--manual"))
        {
            Application.Run(new MainWindow());
            return;
        }

        var startMinimized = args.Contains("--minimized") || args.Contains("--tray");
        using var instance = new Mutex(false, InstanceName);
        using var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + "-show");
        bool ownsInstance;
        try { ownsInstance = instance.WaitOne(0); }
        catch (AbandonedMutexException) { ownsInstance = true; }
        if (!ownsInstance)
        {
            if (!startMinimized)
                showRequest.Set();
            return;
        }

        try
        {
            var settings = TraySettings.Load();
            using var manager = new TunnelManager(settings.Profiles);
            using var desktop = new DesktopContext(settings, manager, startMinimized, showRequest);
            foreach (var profile in settings.Profiles.Where(profile => profile.AutoConnect))
                manager.Start(profile.Alias);
            Application.Run(desktop);
        }
        catch (Exception error)
        {
            MessageBox.Show($"CATunnel 启动失败。\n{error.Message}", "CATunnel", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }
}
