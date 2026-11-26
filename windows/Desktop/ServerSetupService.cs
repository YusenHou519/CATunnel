using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CATunnel.Windows;

internal static class ServerSetupService
{
    private const string RelayDigest = "6cb946cd2a95446c9c7bcfbb437ea86503be2451d7689b991cd52507c546ee75";
    private const string InstallerDigest = "dc1046ddd5e80b152dbe421687999cd997dddf29c3d405409e1cafe97bb1a91e";
    private const string SetupMarker = "CATUNNEL_FIXED_SETUP_V1 ";
    private const string ReadyMarker = "CATUNNEL_READY_V1 ";
    private const string PythonMarker = "CATUNNEL_PYTHON_V1 ";
    private const int ResponseLimit = 8192;
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly Regex PythonPath = new(@"\A/(?:[A-Za-z0-9_. +@-]+/)*[A-Za-z0-9_. +@-]+\z");
    private static readonly Regex VersionPattern = new(@"\A[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\z");

    private const string ReadyCommand = "ss=no; curl=no; " +
        "if command -v ss >/dev/null 2>&1; then ss=yes; fi; " +
        "if command -v curl >/dev/null 2>&1; then curl=yes; fi; " +
        "printf '" + ReadyMarker + "%s %s\\n' \"$ss\" \"$curl\"";

    private const string PythonProbe = "import sys; " +
        "sys.exit(1) if sys.platform != 'linux' or sys.version_info < (3, 9) else None; " +
        "print('%d.%d.%d' % sys.version_info[:3])";

    private const string Bootstrap = "import sys; size=int(sys.stdin.buffer.readline(9)); " +
        "assert 0<size<=65536; source=sys.stdin.buffer.read(size); assert len(source)==size; " +
        "exec(compile(source,\"CATunnel setup\",\"exec\"))";

    internal sealed record PythonCandidate(string Path, string Version);
    internal sealed record Discovery(IReadOnlyList<PythonCandidate> Candidates, string? Error);
    internal sealed record Report(bool Success, string Detail);

    public static bool TryNormalizePython(string? value, out string? path)
    {
        path = value?.Trim();
        if (string.IsNullOrEmpty(path) || path == "python3")
        {
            path = null;
            return true;
        }
        return path.Length <= 1024 && PythonPath.IsMatch(path) &&
            !path.Split('/').Any(component => component is "." or "..");
    }

    public static async Task<Discovery> FindPythonAsync(ManagedProfile profile, string? selected, CancellationToken token)
    {
        // Look at PATH and common installation directories only. The counter bounds interpreter launches.
        var command = "current=" + Quote(selected ?? "") + "; probe=" + Quote(PythonProbe) + ";\n" +
            """
            count=0
            from_path=$(command -v python3 2>/dev/null)
            for python in "$current" "$from_path" /usr/bin/python3 /usr/local/bin/python3 /opt/conda/bin/python3 \
                "$HOME"/miniconda3/bin/python3 "$HOME"/anaconda3/bin/python3 \
                "$HOME"/.local/share/uv/python/*/bin/python3 "$HOME"/.pyenv/versions/*/bin/python3 \
                "$HOME"/.conda/envs/*/bin/python3; do
                case "$python" in /*) ;; *) continue ;; esac
                [ -f "$python" ] && [ -x "$python" ] || continue
                count=$((count + 1))
                if command -v timeout >/dev/null 2>&1; then
                    version=$(timeout -k 1 1 "$python" -I -c "$probe" 2>/dev/null)
                else
                    version=$("$python" -I -c "$probe" 2>/dev/null)
                fi
                if [ "$?" -eq 0 ]; then printf 'CATUNNEL_PYTHON_V1 %s\t%s\n' "$version" "$python"; fi
                [ "$count" -lt 12 ] || break
            done
            :
            """;
        var result = await ManagedSsh.RunReadOnlyAsync(profile, command, token).ConfigureAwait(false);
        if (result is not { ExitCode: 0 })
            return new([], SshFailure(result));

        var candidates = new List<PythonCandidate>();
        foreach (var line in Lines(result.Value.Output))
        {
            if (!line.StartsWith(PythonMarker, StringComparison.Ordinal))
                continue;
            var fields = line[PythonMarker.Length..].Split('\t');
            if (fields.Length == 2 && VersionPattern.IsMatch(fields[0]) &&
                TryNormalizePython(fields[1], out var path) && path == fields[1] &&
                !candidates.Any(candidate => candidate.Path == path))
                candidates.Add(new(fields[1], fields[0]));
        }
        return new(candidates, null);
    }

    public static async Task<Report> CheckReadinessAsync(ManagedProfile profile, string? python, CancellationToken token)
    {
        var local = CheckLocalAsync(profile.LocalPort, token);
        var key = CheckKey(profile.IdentityFile);
        if (!File.Exists(ProfileSsh.Executable))
        {
            var localResult = await local.ConfigureAwait(false);
            return new(false, Join([localResult.Detail, key.Detail, "SSH · 找不到 Windows OpenSSH 客户端。"]));
        }
        var command = ReadyCommand;
        if (profile.UseFixedEntry)
        {
            command += "; version=$(" + Quote(python ?? "python3") + " -I -c " + Quote(PythonProbe) +
                " 2>/dev/null); if [ \"$?\" -eq 0 ]; then printf '" + PythonMarker + "%s\\n' \"$version\"; fi";
        }
        var result = await ManagedSsh.RunReadOnlyAsync(profile, command, token).ConfigureAwait(false);
        var proxy = await local.ConfigureAwait(false);
        var lines = new List<string> { proxy.Detail, key.Detail };
        if (result is not { ExitCode: 0 })
        {
            lines.Add(SshFailure(result));
            return new(false, Join(lines));
        }

        var readiness = Lines(result.Value.Output).Where(line => Regex.IsMatch(line,
            @"\ACATUNNEL_READY_V1 (yes|no) (yes|no)\z")).Take(2).ToArray();
        if (readiness.Length != 1)
        {
            lines.Add("SSH · 未收到完整的准备检查结果。");
            return new(false, Join(lines));
        }

        lines.Add("SSH · 已通过主机密钥校验并登录。");
        var commands = readiness[0][ReadyMarker.Length..].Split(' ');
        var ss = commands[0] == "yes";
        var curl = commands[1] == "yes";
        lines.Add(ss ? "ss · 可用" : "ss · 缺失，无法核实远端监听");
        lines.Add(curl ? "curl · 可用" : "curl · 缺失，无法检测远端代理");
        var pythonReady = true;
        if (profile.UseFixedEntry)
        {
            var version = Lines(result.Value.Output).Where(line => line.StartsWith(PythonMarker, StringComparison.Ordinal))
                .Select(line => line[PythonMarker.Length..]).FirstOrDefault(VersionPattern.IsMatch);
            pythonReady = version is not null;
            lines.Add(pythonReady ? $"Python · {version}" : "Python · 所选解释器无法运行，固定入口需要 Linux Python 3.9 或更高版本");
        }
        return new(proxy.Success && key.Success && ss && curl && pythonReady, Join(lines));
    }

    public static async Task<Report> InspectAsync(ManagedProfile profile, string? python, int? expectedBackendPort,
        CancellationToken token)
    {
        var local = CheckLocalAsync(profile.LocalPort, token);
        var result = await RunFixedRequestAsync(profile, python, install: false, token).ConfigureAwait(false);
        var proxy = await local.ConfigureAwait(false);
        var lines = new List<string> { proxy.Detail };
        if (result.Reply is not { } reply)
        {
            lines.Add(result.Error);
            return new(false, Join(lines));
        }

        lines.Add("SSH · 只读检查已登录。");
        var error = ReadString(reply, "error");
        if (error == "python_unsupported")
        {
            lines.Add("Python · 所选解释器需要 Linux Python 3.9 或更高版本。");
            return new(false, Join(lines));
        }
        lines.Add("Python · 所选解释器可运行。");
        var entry = ReadString(reply, "entry");
        lines.Add(ListenerDetail("固定入口", profile.RemotePort, entry));
        if (!ReadTrue(reply, "ok"))
        {
            lines.Add("转接程序 · " + DescribeError(error));
            return new(false, Join(lines));
        }

        var state = ReadString(reply, "state");
        lines.Add(state switch
        {
            "running" => "转接程序 · 已核实安装文件及运行进程。",
            "stopped" => "转接程序 · 已安装，当前未运行。",
            "missing" => "转接程序 · 未安装。",
            _ => "转接程序 · 无法核实运行状态。"
        });

        var backendPort = ReadPort(reply, "backend_port");
        var backend = ReadString(reply, "backend");
        if (backendPort is { } port)
            lines.Add(ListenerDetail("临时后端", port, backend));
        else
            lines.Add("临时后端 · 此次检查的服务器上没有活动后端。");
        var backendMatches = expectedBackendPort is null || backendPort == expectedBackendPort;
        if (!backendMatches)
            lines.Add($"活动连接 · 本机记录的后端为 {expectedBackendPort}，与此次 SSH 会话检查的后端不同。");
        return new(proxy.Success && state == "running" && entry == "loopback" &&
            backendMatches && (backendPort is null || backend == "loopback"), Join(lines));
    }

    public static async Task<Report> InstallAsync(ManagedProfile profile, string? python, CancellationToken token)
    {
        var result = await RunFixedRequestAsync(profile, python, install: true, token).ConfigureAwait(false);
        if (result.Reply is not { } reply)
            return new(false, result.Error);
        if (!ReadTrue(reply, "ok"))
            return new(false, DescribeError(ReadString(reply, "error")));
        if (ReadString(reply, "state") != "running" || ReadString(reply, "entry") != "loopback" ||
            ReadPort(reply, "backend_port") is not null)
            return new(false, "转接程序已响应，但未核实固定端口只在 127.0.0.1 监听且没有活动后端。请运行只读检查。");
        return new(true, ReadTrue(reply, "reused") ? "已核实现有转接程序。" : "已安装并核实转接程序。");
    }

    private static async Task<(JsonElement? Reply, string Error)> RunFixedRequestAsync(ManagedProfile profile,
        string? python, bool install, CancellationToken cancellation)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(profile.RemotePort, 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(profile.RemotePort, 65535);
        if (!TryNormalizePython(python, out var normalized))
            throw new ArgumentException("请填写服务器上 Python 的绝对路径。", nameof(python));
        if (!File.Exists(ProfileSsh.Executable))
            throw new InvalidOperationException("找不到 Windows OpenSSH 客户端。");

        var installer = LoadAsset("install.py", 65536, InstallerDigest);
        var manager = LoadAsset("manage.py", 65536);
        var setup = LoadAsset("setup.py", 65536);
        var relay = install ? LoadAsset("relay.py", 262144, RelayDigest) : null;
        var start = new ProcessStartInfo(ProfileSsh.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
        };
        string[] options = ["-T", "-a", "-x", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "UpdateHostKeys=no", "-o", "ConnectTimeout=8", "-o", "ConnectionAttempts=1",
            "-o", "ClearAllForwardings=yes", "-o", "PermitLocalCommand=no", "-o", "RemoteCommand=none",
            "-o", "ControlMaster=no", "-o", "ControlPath=none", "-o", "SessionType=default",
            "-o", "StdinNull=no", "-o", "ForkAfterAuthentication=no", "-o", "Tunnel=no"];
        foreach (var option in options)
            start.ArgumentList.Add(option);
        ProfileSsh.AppendDestination(start, profile);
        var action = install ? "install" : "inspect";
        var port = profile.RemotePort.ToString(CultureInfo.InvariantCulture);
        start.ArgumentList.Add($"exec {Quote(normalized ?? "python3")} -I -c {Quote(Bootstrap)} {action} {port} {RelayDigest}");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(install ? 45 : 20));
        timeout.Token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start };
        if (!process.Start())
            return (null, "SSH · 无法启动 Windows OpenSSH。");
        try
        {
            var stdout = DrainAsync(process.StandardOutput, ResponseLimit, timeout.Token);
            var stderr = DrainAsync(process.StandardError, 0, timeout.Token);
            byte[][] assets = relay is null ? [setup, manager, installer] : [setup, manager, installer, relay];
            var input = SendAssetsAsync(process.StandardInput, assets, timeout.Token);
            await Task.WhenAll(process.WaitForExitAsync(), input, stdout, stderr).WaitAsync(timeout.Token).ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            if (output.Length < ResponseLimit && ParseReply(output, process.ExitCode, profile.RemotePort) is { } reply)
                return (reply, "");
            return (null, process.ExitCode switch
            {
                126 or 127 => "Python · 无法运行所选解释器。请查找并选择服务器上的 Python。",
                255 => SshFailure((255, "")),
                _ => "SSH · 未收到转接程序的有效响应，请运行只读检查确认远端状态。"
            });
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return (null, "SSH · 固定入口请求超时，远端状态待确认。");
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        }
    }

    private static async Task SendAssetsAsync(StreamWriter writer, IReadOnlyList<byte[]> assets, CancellationToken token)
    {
        try
        {
            foreach (var asset in assets)
            {
                var header = Encoding.ASCII.GetBytes(asset.Length.ToString(CultureInfo.InvariantCulture) + "\n");
                await writer.BaseStream.WriteAsync(header, token).ConfigureAwait(false);
                await writer.BaseStream.WriteAsync(asset, token).ConfigureAwait(false);
            }
            await writer.BaseStream.FlushAsync(token).ConfigureAwait(false);
        }
        catch (IOException) { /* SSH may reject the connection before reading the payload. */ }
        finally
        {
            try { writer.Close(); }
            catch (IOException) { }
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            var capture = Math.Min(limit - output.Length, count);
            if (capture > 0)
                output.Append(buffer, 0, capture);
        }
        return output.ToString();
    }

    private static byte[] LoadAsset(string name, int limit, string? digest = null)
    {
        using var stream = typeof(ServerSetupService).Assembly.GetManifestResourceStream("CATunnel.Windows.FixedEntry." + name);
        if (stream is null || stream.Length < 1 || stream.Length > limit)
            throw new InvalidDataException("CATunnel 的固定入口安装包不完整。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (digest is not null && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CATunnel 的固定入口安装包校验失败。");
        return bytes;
    }

    private static JsonElement? ParseReply(string output, int exitCode, int port)
    {
        var replies = Lines(output).Where(line => line.StartsWith(SetupMarker, StringComparison.Ordinal)).Take(2).ToArray();
        if (replies.Length != 1 || exitCode is not (0 or 1))
            return null;
        try
        {
            using var document = JsonDocument.Parse(replies[0][SetupMarker.Length..]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok))
                return null;
            if (exitCode == 0 ? ok.ValueKind == JsonValueKind.True && ReadPort(root, "port") == port :
                ok.ValueKind == JsonValueKind.False && ReadString(root, "error") is not null)
                return root.Clone();
        }
        catch (JsonException) { }
        return null;
    }

    private static async Task<Report> CheckLocalAsync(int port, CancellationToken token)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
            return new(true, $"本机代理 · 127.0.0.1:{port} 的 TCP 端口可达。");
        }
        catch (SocketException) { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return new(false, $"本机代理 · 无法连接 127.0.0.1:{port}。");
    }

    private static Report CheckKey(string? identity)
    {
        if (string.IsNullOrWhiteSpace(identity))
            return new(true, "SSH 密钥 · 由 OpenSSH 选择默认密钥、agent 或 SSH 配置中的密钥。");
        try
        {
            if (identity.StartsWith("~/", StringComparison.Ordinal) || identity.StartsWith("~\\", StringComparison.Ordinal))
                identity = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), identity[2..]);
            if ((File.GetAttributes(identity) & FileAttributes.Directory) == 0)
                return new(true, "SSH 密钥 · 已找到所选文件。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new(false, "SSH 密钥 · 无法访问所选文件，请检查配置中的密钥路径。");
    }

    private static string ListenerDetail(string label, int port, string? state) => state switch
    {
        "loopback" => $"{label} · 127.0.0.1:{port} 已监听，仅接受回环访问。",
        "external" => $"{label} · {port} 存在非回环监听。",
        "missing" => $"{label} · {port} 当前无监听。",
        _ => $"{label} · 无法核实 {port} 的监听范围。"
    };

    private static string DescribeError(string? error) => error switch
    {
        "active_entry" => "已有活动后端占用固定入口。请在该连接断开后再安装。",
        "python_unsupported" => "所选解释器需要 Linux Python 3.9 或更高版本。",
        "home_unsafe" or "file_unsafe" or "directory_unsafe" => "服务器上的目录或文件权限未通过校验。",
        "path_too_long" => "服务器家目录的路径超过 Unix 控制套接字支持的长度。",
        "port_in_use" => "固定端口已被占用。",
        "entry_external" => "固定端口存在非回环监听，请确认服务器的监听配置。",
        "listener_unverified" => "无法核实固定端口的监听范围，请确认服务器有可用的 ss 命令。",
        "install_busy" => "另一项安装正在进行，请稍后再检查。",
        "installation_unknown" or "installation_mismatch" or "installer_mismatch" => "已有安装文件未通过完整性校验。",
        "runtime_not_clean" or "helper_identity_mismatch" or "installation_unverified" => "转接程序的运行状态未通过校验。",
        _ => "远端操作结果待确认。请运行只读检查确认状态。"
    };

    private static string SshFailure((int ExitCode, string Output)? result) => result?.ExitCode switch
    {
        null => "SSH · 本次检查超时或未收到完整结果。",
        255 => "SSH · 无法通过严格校验并登录。请确认网络、主机指纹和密钥认证。",
        _ => $"SSH · 远端检查未完成（退出码 {result.Value.ExitCode}）。"
    };

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? ReadPort(JsonElement root, string name) => root.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var port) && port is > 0 and <= 65535 ? port : null;

    private static bool ReadTrue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static IEnumerable<string> Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r'));

    private static string Join(IEnumerable<string> lines) => string.Join(Environment.NewLine, lines);

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
}
