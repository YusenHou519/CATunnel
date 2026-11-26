using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CATunnel.Windows;

internal sealed record ManagedProfile(string Alias, int RemotePort, int LocalPort, bool AutoConnect,
    bool UseFixedEntry = false, string? FixedEntryPythonPath = null, string? DisplayName = null,
    string? HostName = null, string? UserName = null, int? SshPort = null, string? IdentityFile = null,
    string? ImportedAlias = null, bool AutoReconnect = true, bool KeepRetryingForwardingFailure = false,
    bool AssessIpRisk = false);

internal sealed class TraySettings
{
    private readonly string startupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Startup), "CATunnel Windows.lnk");

    private readonly string profilesPath;
    private readonly string preferencesPath;
    private TrayPreferences preferences;

    private static readonly Regex AliasPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,126}\z");
    private static readonly Regex HostPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,252}\z");
    private static readonly Regex UserPattern = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.@-]{0,126}\z");
    private static readonly JsonSerializerOptions ProfileJson = new()
    {
        PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public IReadOnlyList<ManagedProfile> Profiles { get; private set; }
    public bool AutoStartEnabled => File.Exists(startupPath);
    public bool SshSyncEnabled => preferences.SshSyncEnabled;
    public IReadOnlyCollection<string> IgnoredSshAliases => Array.AsReadOnly(preferences.IgnoredSshAliases);

    private sealed record TrayPreferences(bool SshSyncEnabled = false, string[]? IgnoredAliases = null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string[] IgnoredSshAliases => IgnoredAliases ?? [];
    }

    private TraySettings(string directory)
    {
        profilesPath = Path.Combine(directory, "tray-profiles.json");
        preferencesPath = Path.Combine(directory, "tray-preferences.json");
        var profiles = ReadJson<ManagedProfile[]>(profilesPath) ?? [];
        ValidateProfiles(profiles);
        Profiles = Array.AsReadOnly(profiles);

        preferences = ReadJson<TrayPreferences>(preferencesPath) ?? new();
        if (preferences.IgnoredSshAliases.Any(alias => !IsValidAlias(alias)))
            throw new InvalidDataException("tray-preferences.json 中包含无效的 SSH 别名。");
    }

    public static TraySettings Load(string? directory = null) => new(directory ?? AppContext.BaseDirectory);

    public void SaveProfile(ManagedProfile updated)
    {
        var profiles = Profiles.ToArray();
        var index = Array.FindIndex(profiles, profile =>
            profile.Alias.Equals(updated.Alias, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            throw new InvalidOperationException("找不到要更新的服务器。");
        profiles[index] = updated;
        SaveProfiles(profiles);
    }

    public void SaveProfiles(IReadOnlyList<ManagedProfile> profiles)
    {
        var snapshot = profiles.ToArray();
        ValidateProfiles(snapshot);
        WriteJson(profilesPath, snapshot);
        Profiles = Array.AsReadOnly(snapshot);
    }

    public void SetSshSyncEnabled(bool enabled) => SavePreferences(preferences with { SshSyncEnabled = enabled });

    public void ForgetImportedAlias(string alias)
    {
        if (!IsValidAlias(alias))
            throw new InvalidOperationException("SSH 配置别名无效。");
        if (!preferences.IgnoredSshAliases.Contains(alias, StringComparer.OrdinalIgnoreCase))
            SavePreferences(preferences with { IgnoredAliases = [.. preferences.IgnoredSshAliases, alias] });
    }

    public void RestoreIgnoredSshAliases() => SavePreferences(preferences with { IgnoredAliases = [] });

    public static void ValidateProfiles(IReadOnlyList<ManagedProfile> profiles)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var importedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles)
        {
            if (profile is null || !IsValidAlias(profile.Alias))
                throw new InvalidOperationException("服务器别名须以字母或数字开头，且只能包含字母、数字、点、下划线或连字符。");
            if (!keys.Add(profile.Alias))
                throw new InvalidOperationException($"服务器别名重复（{profile.Alias}）。");
            if (profile.DisplayName is { } displayName &&
                (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 127 || displayName.Any(char.IsControl)))
                throw new InvalidOperationException($"服务器显示名称无效（{profile.Alias}）。");
            if (profile.RemotePort is < 1024 or > 65535 || profile.LocalPort is < 1 or > 65535)
                throw new InvalidOperationException($"远端代理端口须在 1024–65535 之间，本地端口须在 1–65535 之间（{profile.Alias}）。");
            if (!IsValidSshDestination(profile.HostName, profile.UserName, profile.SshPort, profile.IdentityFile))
                throw new InvalidOperationException($"SSH 主机、用户名、端口或密钥路径无效（{profile.Alias}）。");
            if (profile.FixedEntryPythonPath is { } python &&
                (!python.StartsWith('/') || python.Length > 1024 || python.Any(char.IsControl)))
                throw new InvalidOperationException($"固定入口的 Python 路径须为 Linux 绝对路径（{profile.Alias}）。");
            if (profile.ImportedAlias is { } importedAlias &&
                (!IsValidAlias(importedAlias) || profile.HostName is null || !importedKeys.Add(importedAlias)))
                throw new InvalidOperationException($"关联的 SSH 配置别名无效或重复（{profile.Alias}）。");
        }
    }

    internal static bool IsValidAlias(string? alias) => alias is not null && AliasPattern.IsMatch(alias);

    internal static bool IsValidSshDestination(string? host, string? user, int? port, string? identity)
    {
        if (host is null)
            return user is null && port is null && identity is null;
        return (HostPattern.IsMatch(host) || IsIpv6Address(host)) &&
            (user is null || UserPattern.IsMatch(user)) && port is null or (>= 1 and <= 65535) &&
            (identity is null || IsValidIdentityFile(identity));
    }

    private static bool IsIpv6Address(string host) =>
        host.Length <= 45 && host.All(c => char.IsAsciiHexDigit(c) || c is ':' or '.') &&
        IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6;

    private static bool IsValidIdentityFile(string path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length <= 1024 && path == path.Trim() &&
        !path.StartsWith('-') && !path.StartsWith('\\') && !path.StartsWith("//") &&
        !path.Any(c => c is '%' or '$' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c)) &&
        !path.Equals("none", StringComparison.OrdinalIgnoreCase);

    private void SavePreferences(TrayPreferences updated)
    {
        WriteJson(preferencesPath, updated);
        preferences = updated;
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), ProfileJson) ??
                throw new InvalidDataException($"{Path.GetFileName(path)} 内容为空。");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static void WriteJson<T>(string path, T value)
    {
        var stagingPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, value, ProfileJson);
                stream.Flush(flushToDisk: true);
            }
            File.Move(stagingPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(stagingPath);
        }
    }

    public void SetAutoStart(bool enabled)
    {
        if (!enabled)
        {
            File.Delete(startupPath);
            return;
        }

        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法获取 CATunnel 路径。");
        var shellType = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(startupPath);
        try
        {
            shortcut.TargetPath = executable;
            shortcut.Arguments = "--minimized";
            shortcut.WorkingDirectory = AppContext.BaseDirectory;
            shortcut.WindowStyle = 1;
            shortcut.Description = "Start CATunnel minimized to the Windows taskbar.";
            shortcut.Save();
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }
}
