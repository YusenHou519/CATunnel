using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace CATunnel.Windows;

internal sealed record TunnelSettings(
    string Destination, int SshPort, int ProxyPort, int RemotePort, string IdentityFile);

internal static class OpenSsh
{
    private static readonly string SshPath = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
    private static readonly Regex DestinationPattern = new(
        @"\A[A-Za-z0-9_][A-Za-z0-9._-]*@[A-Za-z0-9][A-Za-z0-9.-]*\z");

    public static void Validate(TunnelSettings settings)
    {
        if (!DestinationPattern.IsMatch(settings.Destination))
            throw new ArgumentException("请填写用户名@实际主机名或 IPv4 地址，例如 dev@server.example。");
        if (settings.IdentityFile.Length > 0 &&
            (!Path.IsPathFullyQualified(settings.IdentityFile) || !File.Exists(settings.IdentityFile)))
            throw new ArgumentException("私钥路径必须是本机上存在的文件；也可以留空使用默认密钥。");
        if (!File.Exists(SshPath))
            throw new InvalidOperationException("找不到 Windows OpenSSH 客户端，请先安装系统的 OpenSSH Client 可选功能。");
    }

    public static async Task<bool> CanReachProxyAsync(int port, CancellationToken cancellation)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(1500));
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return false;
        }
    }

    public static ProcessStartInfo Forward(TunnelSettings settings) => Create(settings,
        ["-v", "-N", "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15",
         "-o", "ServerAliveCountMax=3", "-R", FormattableString.Invariant(
             $"127.0.0.1:{settings.RemotePort}:127.0.0.1:{settings.ProxyPort}")]);

    public static string ForwardAcknowledgment(TunnelSettings settings) => FormattableString.Invariant(
        $"debug1: remote forward success for: listen 127.0.0.1:{settings.RemotePort}, connect 127.0.0.1:{settings.ProxyPort}");

    public static async Task VerifyRemoteListenerAsync(
        TunnelSettings settings, Action<string> log, CancellationToken cancellation)
    {
        using var check = new Process
        {
            StartInfo = Create(settings, ["-o", "ClearAllForwardings=yes"],
                FormattableString.Invariant($"LC_ALL=C ss -H -ltn 'sport = :{settings.RemotePort}'"))
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        timeout.Token.ThrowIfCancellationRequested();
        check.Start();
        var output = check.StandardOutput.ReadToEndAsync();
        var errors = check.StandardError.ReadToEndAsync();
        try
        {
            await check.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Stop(check);
            await check.WaitForExitAsync();
            cancellation.ThrowIfCancellationRequested();
            throw new TimeoutException("远端端口检查超时，无法确认监听范围。");
        }
        var listeners = await output;
        var errorText = (await errors).Trim();
        cancellation.ThrowIfCancellationRequested();
        if (errorText.Length > 0)
            log(errorText);
        if (check.ExitCode != 0)
            throw new InvalidOperationException("远端端口检查失败：请确认服务器是 Linux，已安装 ss，且账号可运行此命令。");
        VerifyListenerOutput(listeners, settings.RemotePort, log);
    }

    internal static void VerifyListenerOutput(string output, int remotePort, Action<string> log)
    {
        var rows = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var port = remotePort.ToString(CultureInfo.InvariantCulture);
        var endpoints = rows.Select(row => Regex.Split(row, @"\s+").ElementAtOrDefault(3) ?? "").ToArray();
        if (endpoints.Length > 0)
            log($"远端监听：{string.Join("、", endpoints.Where(endpoint => endpoint.Length > 0))}");
        if (endpoints.Any(endpoint => endpoint != $"127.0.0.1:{port}" && endpoint != $"[::1]:{port}"))
            throw new InvalidOperationException("检测到非回环监听，或无法识别监听地址。请核对服务器的 GatewayPorts 和端口占用。");
        if (!endpoints.Contains($"127.0.0.1:{port}"))
            throw new InvalidOperationException($"没有找到远端 127.0.0.1:{port} 的监听。");
    }

    public static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception) when (process.HasExited)
        {
        }
    }

    private static ProcessStartInfo Create(TunnelSettings settings, string[] options, string? command = null)
    {
        var start = new ProcessStartInfo(SshPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = command is not null
        };
        string[] common = ["-F", "none", "-p", settings.SshPort.ToString(CultureInfo.InvariantCulture),
            "-n", "-T", "-a", "-x", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "ConnectTimeout=8"];
        foreach (var argument in common.Concat(options))
            start.ArgumentList.Add(argument);
        if (settings.IdentityFile.Length > 0)
        {
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add("IdentitiesOnly=yes");
            start.ArgumentList.Add("-i");
            start.ArgumentList.Add(settings.IdentityFile);
        }
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(settings.Destination);
        if (command is not null)
            start.ArgumentList.Add(command);
        return start;
    }
}
