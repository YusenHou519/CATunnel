using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CATunnel.Windows;

internal enum ListenerState { Loopback, ExternalBinding, Unverified }

internal sealed record ListenerCheck(ListenerState State, string Detail);
internal sealed record ProxyCheck(bool Healthy, string Detail);

internal static class ManagedSsh
{
    private const int CheckOutputLimit = 8192;
    private static readonly Regex AliasPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z");
    private static readonly Regex ProxyEvidence = new(@"(?m)^CATUNNEL_PROXY_V1 ([0-9]{3}) ([0-9]{3})\r?$");

    public static ProcessStartInfo Forward(ManagedProfile profile) => Create(profile,
        ["-v", "-N", "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15",
         "-o", "ServerAliveCountMax=3", "-R", FormattableString.Invariant(
             $"127.0.0.1:{profile.RemotePort}:127.0.0.1:{profile.LocalPort}")]);

    public static string ForwardAcknowledgment(ManagedProfile profile) => FormattableString.Invariant(
        $"debug1: remote forward success for: listen 127.0.0.1:{profile.RemotePort}, connect 127.0.0.1:{profile.LocalPort}");

    public static async Task<ListenerCheck> CheckListenerAsync(ManagedProfile profile, CancellationToken cancellation)
    {
        var command = FormattableString.Invariant($"LC_ALL=C ss -H -ltn 'sport = :{profile.RemotePort}'");
        var result = await RunCheckAsync(profile, command, cancellation).ConfigureAwait(false);
        if (result is null)
            return new(ListenerState.Unverified, "远端监听检查超时。");
        if (result.ExitCode != 0 || result.Output.Length >= CheckOutputLimit)
            return new(ListenerState.Unverified, "远端监听检查未完成，请确认 SSH 与 ss 命令可用。");

        var expectedPort = profile.RemotePort.ToString(CultureInfo.InvariantCulture);
        var hasIPv4Loopback = false;
        var hasUnknownListener = false;
        foreach (var row in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var columns = Regex.Split(row, @"\s+");
            var endpoint = columns.ElementAtOrDefault(3) ?? "";
            var separator = endpoint.LastIndexOf(':');
            if (columns[0] != "LISTEN" || separator < 1 || endpoint[(separator + 1)..] != expectedPort)
            {
                hasUnknownListener = true;
                continue;
            }

            var host = endpoint[..separator].Trim('[', ']');
            if (host == "*")
                return new(ListenerState.ExternalBinding, "检测到远端端口在通配地址监听。");
            if (!IPAddress.TryParse(host, out var address))
            {
                hasUnknownListener = true;
                continue;
            }
            if (!IPAddress.IsLoopback(address))
                return new(ListenerState.ExternalBinding, "检测到远端端口在非回环地址监听。");
            hasIPv4Loopback |= address.Equals(IPAddress.Loopback);
        }

        return hasIPv4Loopback && !hasUnknownListener
            ? new(ListenerState.Loopback, $"远端 127.0.0.1:{profile.RemotePort} 已监听。")
            : new(ListenerState.Unverified, $"无法确认远端仅在回环地址监听 127.0.0.1:{profile.RemotePort}。");
    }

    public static async Task<ProxyCheck> CheckProxyAsync(ManagedProfile profile, CancellationToken cancellation)
    {
        // Test an HTTPS request from the remote server without sending any account credentials.
        var port = profile.RemotePort.ToString(CultureInfo.InvariantCulture);
        var command = "LC_ALL=C curl -q --silent --head --output /dev/null --connect-timeout 6 --max-time 10 " +
            "--proto '=https' --noproxy '' --proxy http://127.0.0.1:" + port + " " +
            "--write-out 'CATUNNEL_PROXY_V1 %{http_connect} %{http_code}\\n' " +
            "'https://chatgpt.com/backend-api/wham/remote/control/server/refresh'";
        var result = await RunCheckAsync(profile, command, cancellation).ConfigureAwait(false);
        if (result is null)
            return new(false, "代理 HTTPS 检测超时。");

        if (result.Output.Length >= CheckOutputLimit)
            return new(false, "代理检测输出超出预期范围。");

        var evidence = ProxyEvidence.Match(result.Output);
        if (evidence.Success)
        {
            var connect = evidence.Groups[1].Value;
            var http = evidence.Groups[2].Value;
            if (result.ExitCode == 0 && connect == "200" && http[0] is >= '1' and <= '5')
                return new(true, $"已通过远端代理收到 ChatGPT HTTPS 响应（HTTP {http}）。此检测只验证网络通路。");
            if (connect == "407")
                return new(false, "远端代理拒绝建立连接（CONNECT 407，需要代理认证）。");
            if (connect != "200" && connect != "000")
                return new(false, $"代理拒绝建立 HTTPS 通道（CONNECT {connect}）。");
        }

        return new(false, result.ExitCode switch
        {
            7 => "无法连接服务器上的回环代理端口。",
            28 => "通过代理访问 ChatGPT 超时。",
            35 or 60 => "通过代理建立 TLS 连接失败，请检查代理和服务器证书设置。",
            56 => "代理连接建立或读取过程中被中断。",
            127 => "服务器没有可用的 curl 命令。",
            255 => "检测用的 SSH 会话未完成，请检查服务器连通性和认证。",
            _ => $"未获得可信的代理 HTTPS 响应（退出码 {result.ExitCode}）。"
        });
    }

    private static ProcessStartInfo Create(ManagedProfile profile, string[] options, string? command = null)
    {
        if (!AliasPattern.IsMatch(profile.Alias) || profile.LocalPort is < 1 or > 65535 || profile.RemotePort is < 1 or > 65535)
            throw new ArgumentException("SSH 别名或代理端口无效。");
        if (!File.Exists(ProfileSsh.Executable))
            throw new InvalidOperationException("找不到 Windows OpenSSH 客户端。");

        var start = new ProcessStartInfo(ProfileSsh.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = command is not null
        };
        string[] common = ["-n", "-T", "-a", "-x", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "ConnectTimeout=8", "-o", "PermitLocalCommand=no", "-o", "RemoteCommand=none",
            "-o", "ControlMaster=no", "-o", "ControlPath=none", "-o", "UpdateHostKeys=no"];
        foreach (var argument in common.Concat(options))
            start.ArgumentList.Add(argument);
        ProfileSsh.AppendDestination(start, profile);
        if (command is not null)
            start.ArgumentList.Add(command);
        return start;
    }

    private sealed record CommandResult(int ExitCode, string Output);

    public static async Task<(int ExitCode, string Output)?> RunReadOnlyAsync(
        ManagedProfile profile, string command, CancellationToken cancellation)
    {
        var result = await RunCheckAsync(profile, command, cancellation).ConfigureAwait(false);
        return result is null || result.Output.Length >= CheckOutputLimit ? null : (result.ExitCode, result.Output);
    }

    private static async Task<CommandResult?> RunCheckAsync(
        ManagedProfile profile, string command, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        timeout.Token.ThrowIfCancellationRequested();
        using var check = new Process
        {
            StartInfo = Create(profile, ["-o", "ClearAllForwardings=yes", "-o", "SessionType=default"], command)
        };
        check.Start();
        var stdout = DrainAsync(check.StandardOutput, CheckOutputLimit, timeout.Token);
        var stderr = DrainAsync(check.StandardError, 0, timeout.Token);
        try
        {
            var completed = Task.WhenAll(check.WaitForExitAsync(), stdout, stderr);
            await completed.WaitAsync(timeout.Token).ConfigureAwait(false);
            return new(check.ExitCode, await stdout.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            OpenSsh.Stop(check);
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader, int limit, CancellationToken cancellation)
    {
        var output = new StringBuilder();
        var buffer = new char[1024];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false);
            if (count == 0)
                break;
            var remaining = limit - output.Length;
            if (remaining > 0)
                output.Append(buffer, 0, Math.Min(count, remaining));
        }
        return output.ToString();
    }
}
