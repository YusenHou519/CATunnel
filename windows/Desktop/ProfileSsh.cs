using System.Diagnostics;
using System.Globalization;

namespace CATunnel.Windows;

internal static class ProfileSsh
{
    public static string Executable { get; } = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");

    public static void AppendDestination(ProcessStartInfo start, ManagedProfile profile)
    {
        if (profile.HostName is { Length: > 0 } host)
        {
            AddOption("-F", "none");
            if (profile.SshPort is { } port)
                AddOption("-p", port.ToString(CultureInfo.InvariantCulture));
            if (profile.UserName is { Length: > 0 } user)
                AddOption("-l", user);
            if (profile.IdentityFile is { Length: > 0 } identity)
            {
                var path = identity.StartsWith("~/", StringComparison.Ordinal) || identity.StartsWith("~\\", StringComparison.Ordinal)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), identity[2..]) : identity;
                AddOption("-i", path);
                AddOption("-o", "IdentitiesOnly=yes");
            }
            AddOption("--", host);
            return;
        }
        AddOption("--", profile.Alias);

        void AddOption(string name, string value)
        {
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(value);
        }
    }
}
