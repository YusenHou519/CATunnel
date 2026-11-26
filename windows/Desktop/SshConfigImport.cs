using System.Globalization;
using System.Text;

namespace CATunnel.Windows;

internal sealed record SshConfigEntry(string Alias, string HostName, string UserName, int SshPort, string? IdentityFile);
internal sealed record SshScanResult(IReadOnlyList<SshConfigEntry> Entries, string? Warning);
internal sealed record SshMergeResult(IReadOnlyList<ManagedProfile> Profiles, string Summary);

internal static class SshConfigImport
{
    private const int MaximumBytes = 524_288;
    private const int MaximumLines = 10_000;
    private const int MaximumLineBytes = 8_192;
    private const int MaximumAliases = 512;
    private const int MaximumHostPatterns = 4_096;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static SshScanResult Scan()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(home)
            ? Unavailable("找不到当前 Windows 用户的主目录，保留现有服务器。")
            : Scan(Path.Combine(home, ".ssh", "config"), Environment.UserName);
    }

    internal static SshScanResult Scan(string path, string defaultUser)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                return Unavailable("SSH 配置须为普通文件，保留现有服务器。");

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaximumBytes)
                return Unavailable("SSH 配置超过读取上限，保留现有服务器。");

            var bytes = new byte[MaximumBytes + 1];
            var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return count > MaximumBytes
                ? Unavailable("SSH 配置超过读取上限，保留现有服务器。")
                : Parse(Utf8.GetString(bytes, 0, count), defaultUser);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return Unavailable("SSH 配置文件不存在，保留现有服务器。");
        }
        catch (DecoderFallbackException)
        {
            return Unavailable("SSH 配置须使用 UTF-8 编码，保留现有服务器。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Unavailable("无法读取 SSH 配置，保留现有服务器。");
        }
    }

    internal static SshScanResult Parse(string config, string defaultUser)
    {
        if (config.Length > MaximumBytes || Utf8.GetByteCount(config) > MaximumBytes)
            return Unavailable("SSH 配置超过读取上限，保留现有服务器。");
        if (config.StartsWith('\uFEFF'))
            config = config[1..];

        var directives = new List<Directive>();
        var aliases = new List<string>();
        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var patternCount = 0;
        var lineCount = 0;
        using var reader = new StringReader(config);
        while (reader.ReadLine() is { } line)
        {
            if (++lineCount > MaximumLines || Utf8.GetByteCount(line) > MaximumLineBytes ||
                line.Any(c => char.IsControl(c) && c != '\t') || !TryTokenize(line, out var directive))
                return Unavailable("SSH 配置语法不受支持或超过行数、行长度上限，保留现有服务器。");
            if (directive is null)
                continue;
            if (directive.Name is "include" or "match")
                return Unavailable("SSH 配置包含 Include 或 Match；当前支持直接定义的 Host 条目，保留现有服务器。");

            if (directive.Name == "host")
            {
                patternCount += directive.Values.Length;
                if (directive.Values.Length == 0 || patternCount > MaximumHostPatterns ||
                    directive.Values.Any(value => value.Length > 253 || value is "" or "!"))
                    return Unavailable("SSH 配置的 Host 条目不完整或超过数量、长度上限，保留现有服务器。");
                foreach (var alias in directive.Values)
                {
                    if (TraySettings.IsValidAlias(alias) && discovered.Add(alias))
                        aliases.Add(alias);
                }
                if (aliases.Count > MaximumAliases)
                    return Unavailable("SSH 配置别名数量超过上限，保留现有服务器。");
            }
            directives.Add(directive);
        }

        var entries = new List<SshConfigEntry>();
        foreach (var alias in aliases)
        {
            if (Resolve(alias, directives, defaultUser) is { } entry)
                entries.Add(entry);
        }
        var skipped = aliases.Count - entries.Count;
        return new(entries.AsReadOnly(), skipped == 0 ? null : $"已跳过 {skipped} 个含有不支持或无效连接设置的 SSH 别名。");
    }

    public static SshMergeResult Merge(IReadOnlyList<ManagedProfile> current, SshScanResult scan,
        IReadOnlyCollection<string> ignored, Func<string, bool> isActive)
    {
        var profiles = current.ToList();
        var stableKeys = new HashSet<string>(current.Select(profile => profile.Alias), StringComparer.OrdinalIgnoreCase);
        var ignoredKeys = new HashSet<string>(ignored, StringComparer.OrdinalIgnoreCase);
        var linkedProfiles = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < current.Count; index++)
        {
            if (current[index].ImportedAlias is { } linkedAlias)
                linkedProfiles.Add(linkedAlias, index);
        }

        var added = 0;
        var updated = 0;
        var deferred = 0;
        var skipped = 0;
        var switchedOff = 0;
        foreach (var entry in scan.Entries)
        {
            if (linkedProfiles.TryGetValue(entry.Alias, out var index))
            {
                var profile = profiles[index];
                var targetChanged = !string.Equals(profile.HostName, entry.HostName, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(profile.UserName, entry.UserName, StringComparison.Ordinal) ||
                    (profile.SshPort ?? 22) != entry.SshPort;
                var identityChanged = !string.Equals(profile.IdentityFile, entry.IdentityFile, StringComparison.Ordinal);
                if (!targetChanged && !identityChanged)
                    continue;
                if (isActive(profile.Alias))
                {
                    deferred++;
                    continue;
                }
                profiles[index] = profile with
                {
                    HostName = entry.HostName,
                    UserName = entry.UserName,
                    SshPort = entry.SshPort,
                    IdentityFile = entry.IdentityFile,
                    UseFixedEntry = !targetChanged && profile.UseFixedEntry,
                    FixedEntryPythonPath = targetChanged ? null : profile.FixedEntryPythonPath
                };
                if (targetChanged && profile.UseFixedEntry)
                    switchedOff++;
                updated++;
                continue;
            }

            if (ignoredKeys.Contains(entry.Alias) || stableKeys.Contains(entry.Alias))
            {
                skipped++;
                continue;
            }
            if (isActive(entry.Alias))
            {
                deferred++;
                continue;
            }
            profiles.Add(new ManagedProfile(entry.Alias, RemotePort: 17892, LocalPort: 7890, AutoConnect: false,
                HostName: entry.HostName, UserName: entry.UserName, SshPort: entry.SshPort,
                IdentityFile: entry.IdentityFile, ImportedAlias: entry.Alias));
            stableKeys.Add(entry.Alias);
            added++;
        }

        var summary = new List<string>();
        if (added > 0) summary.Add($"新增 {added} 台。");
        if (updated > 0) summary.Add($"更新 {updated} 台。");
        if (deferred > 0) summary.Add($"{deferred} 台正在运行，断开后可同步。");
        if (skipped > 0) summary.Add($"跳过 {skipped} 个已忽略或与现有服务器同名的别名。");
        if (switchedOff > 0) summary.Add($"{switchedOff} 台的 SSH 目标已变更，已关闭固定入口。");
        if (scan.Warning is not null) summary.Add(scan.Warning);
        if (summary.Count == 0) summary.Add("SSH 配置没有待同步的变更。");
        return new(profiles.AsReadOnly(), string.Join(" ", summary));
    }

    private sealed record Directive(string Name, string[] Values);

    private static bool TryTokenize(string line, out Directive? directive)
    {
        directive = null;
        var text = line.AsSpan().TrimStart();
        if (text.IsEmpty || text[0] == '#')
            return true;

        var separator = text.IndexOfAny(' ', '\t', '=');
        var key = separator < 0 ? text : text[..separator];
        if (key.IsEmpty || !IsDirectiveName(key))
            return false;
        text = separator < 0 ? [] : text[separator..].TrimStart();
        if (!text.IsEmpty && text[0] == '=')
            text = text[1..].TrimStart();

        var values = new List<string>();
        var value = new StringBuilder();
        char quote = '\0';
        var started = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\\' && index + 1 < text.Length &&
                (text[index + 1] is '\\' or '"' or '\'' || (quote == '\0' && text[index + 1] == ' ')))
            {
                value.Append(text[++index]);
                started = true;
            }
            else if (character == quote)
            {
                quote = '\0';
            }
            else if (quote == '\0' && character is '"' or '\'')
            {
                quote = character;
                started = true;
            }
            else if (quote == '\0' && character is ' ' or '\t')
            {
                if (started)
                {
                    values.Add(value.ToString());
                    value.Clear();
                    started = false;
                }
            }
            else if (quote == '\0' && character == '#' && !started)
            {
                break;
            }
            else
            {
                value.Append(character);
                started = true;
            }
        }
        if (quote != '\0')
            return false;
        if (started)
            values.Add(value.ToString());
        directive = new(key.ToString().ToLowerInvariant(), values.ToArray());
        return true;
    }

    private static bool IsDirectiveName(ReadOnlySpan<char> name)
    {
        foreach (var character in name)
        {
            if (!char.IsAsciiLetterOrDigit(character))
                return false;
        }
        return true;
    }

    private static SshConfigEntry? Resolve(string alias, IReadOnlyList<Directive> directives, string defaultUser)
    {
        var matching = true;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        string? identity = null;
        foreach (var directive in directives)
        {
            if (directive.Name == "host")
            {
                matching = Matches(alias, directive.Values);
                continue;
            }
            if (!matching)
                continue;

            switch (directive.Name)
            {
                case "hostname" or "user" or "port" or "canonicalizehostname":
                    if (!fields.ContainsKey(directive.Name))
                    {
                        if (directive.Values.Length != 1)
                            return null;
                        fields.Add(directive.Name, directive.Values[0]);
                    }
                    break;
                case "identityfile":
                    if (directive.Values.Length != 1 ||
                        (identity is not null && !identity.Equals(directive.Values[0], StringComparison.Ordinal)))
                        return null;
                    identity = directive.Values[0];
                    break;
                case "proxyjump" or "proxycommand":
                    if (!fields.ContainsKey(directive.Name))
                    {
                        if (directive.Values.Length != 1 || !directive.Values[0].Equals("none", StringComparison.OrdinalIgnoreCase))
                            return null;
                        fields.Add(directive.Name, directive.Values[0]);
                    }
                    break;
                case "hostkeyalias" or "identityagent" or "certificatefile" or "knownhostscommand" or
                    "userknownhostsfile" or "globalknownhostsfile":
                    return null;
            }
        }

        if (fields.TryGetValue("canonicalizehostname", out var canonicalize) &&
            !canonicalize.Equals("no", StringComparison.OrdinalIgnoreCase))
            return null;
        var host = fields.GetValueOrDefault("hostname", alias);
        var user = fields.GetValueOrDefault("user", defaultUser);
        if (!int.TryParse(fields.GetValueOrDefault("port", "22"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var port) || !TraySettings.IsValidSshDestination(host, user, port, identity))
            return null;
        return new(alias, host, user, port, identity);
    }

    private static bool Matches(string alias, string[] patterns)
    {
        var positive = false;
        foreach (var pattern in patterns)
        {
            var negated = pattern.StartsWith('!');
            if (!GlobMatches(alias, negated ? pattern.AsSpan(1) : pattern.AsSpan()))
                continue;
            if (negated)
                return false;
            positive = true;
        }
        return positive;
    }

    private static bool GlobMatches(ReadOnlySpan<char> alias, ReadOnlySpan<char> pattern)
    {
        if (pattern.IndexOfAny('*', '?') < 0)
            return alias.Equals(pattern, StringComparison.OrdinalIgnoreCase);

        var input = 0;
        var current = 0;
        var star = -1;
        var retry = 0;
        while (input < alias.Length)
        {
            if (current < pattern.Length && pattern[current] == '*')
            {
                star = current++;
                retry = input;
            }
            else if (current < pattern.Length && (pattern[current] == '?' ||
                char.ToLowerInvariant(pattern[current]) == char.ToLowerInvariant(alias[input])))
            {
                input++;
                current++;
            }
            else if (star >= 0)
            {
                input = ++retry;
                current = star + 1;
            }
            else
            {
                return false;
            }
        }
        while (current < pattern.Length && pattern[current] == '*')
            current++;
        return current == pattern.Length;
    }

    private static SshScanResult Unavailable(string warning) => new([], warning);
}
