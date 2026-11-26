using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CATunnel.Windows;

internal sealed class FixedEntryTransportException(string message, bool retryable = true) : IOException(message)
{
    public bool Retryable { get; } = retryable;
}

// One SSH session carries both the dynamic reverse forward and relay control requests. This
// keeps the control socket and the allocated port on the same node for SSH cluster aliases.
internal sealed class FixedEntrySession : IAsyncDisposable
{
    private const string ControlMarker = "CATUNNEL_CONTROL_V1 ";
    private const int EnvelopeLimit = 8192;
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly Regex SafeAlias = new(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,126}\z");
    private static readonly Regex SafePythonPath = new(@"\A/(?:[A-Za-z0-9_. +@-]+/)*[A-Za-z0-9_. +@-]+\z");
    private static readonly Regex AllocatedPort = new(
        @"\A(?:debug1: )?Allocated port ([0-9]{1,5}) for remote forward to 127\.0\.0\.1:([0-9]{1,5})\z");

    private sealed record PendingRequest(long Id, TaskCompletionSource<JsonElement> Response);

    private readonly Process process;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim exchange = new(1, 1);
    private readonly object responseGate = new();
    private readonly TaskCompletionSource<int> allocated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task stdout;
    private readonly Task stderr;
    private readonly Task observer;
    private PendingRequest? pending;
    private FixedEntryTransportException? reportedFailure;
    private bool responseStreamClosed;
    private long nextId;
    private int disposed;

    public int BackendPort { get; private set; }
    public int Pid { get; }
    public Task Exited { get; }

    private FixedEntrySession(Process process, int gatewayPort)
    {
        this.process = process;
        Pid = process.Id;
        Exited = process.WaitForExitAsync();
        stdout = ReadResponsesAsync();
        stderr = ReadDiagnosticsAsync(gatewayPort);
        observer = ObserveExitAsync();
    }

    public static async Task<FixedEntrySession> StartAsync(ManagedProfile profile, int gatewayPort,
        ChildProcessGroup children, CancellationToken token)
    {
        if (!SafeAlias.IsMatch(profile.Alias) || profile.RemotePort is < 1 or > 65535 || gatewayPort is < 1 or > 65535)
            throw new FixedEntryTransportException("固定入口的 SSH 别名或端口无效。", retryable: false);
        if (!File.Exists(ProfileSsh.Executable))
            throw new FixedEntryTransportException("找不到 Windows OpenSSH 客户端。", retryable: false);

        token.ThrowIfCancellationRequested();
        await VerifySshConfigurationAsync(profile, gatewayPort, token).ConfigureAwait(false);
        var process = new Process { StartInfo = CreateStartInfo(profile, gatewayPort, configOnly: false) };
        FixedEntrySession? session = null;
        var handedOff = false;
        try
        {
            if (!process.Start())
                throw new FixedEntryTransportException("无法启动固定入口 SSH 会话。");
            children.Add(process);
            session = new FixedEntrySession(process, gatewayPort);
            try
            {
                session.BackendPort = await session.allocated.Task.WaitAsync(TimeSpan.FromSeconds(18), token)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw Volatile.Read(ref session.reportedFailure) ??
                    new FixedEntryTransportException("未收到服务器分配的临时反向端口。");
            }

            handedOff = true;
            return session;
        }
        finally
        {
            if (!handedOff)
            {
                if (session is not null)
                    await session.DisposeAsync().ConfigureAwait(false);
                else
                {
                    StopOwnedProcess(process);
                    process.Dispose();
                }
            }
        }
    }

    public Task<JsonElement> RequestAsync(object request, CancellationToken token, TimeSpan timeout) =>
        ExchangeAsync("relay", request, token, timeout);

    public async Task VerifyLoopbackAsync(int port, CancellationToken token)
    {
        if (port is < 1 or > 65535)
            throw new FixedEntryTransportException("固定入口监听检查端口无效。", retryable: false);

        var response = await ExchangeAsync("verify_listener", new { port }, token, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        var listener = response.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String
            ? state.GetString() : null;
        if (listener == "loopback")
            return;
        if (listener == "unsafe")
            throw new FixedEntryTransportException($"服务器端口 {port} 存在非回环监听，已停止固定入口会话。",
                retryable: false);
        throw new FixedEntryTransportException($"暂时无法确认服务器端口 {port} 仅在回环地址监听。");
    }

    private async Task<JsonElement> ExchangeAsync(string operation, object body, CancellationToken token,
        TimeSpan timeout)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        limit.CancelAfter(timeout);
        var entered = false;
        PendingRequest? request = null;
        try
        {
            await exchange.WaitAsync(limit.Token).ConfigureAwait(false);
            entered = true;
            request = new PendingRequest(++nextId,
                new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously));
            lock (responseGate)
            {
                if (responseStreamClosed || Exited.IsCompleted || Volatile.Read(ref disposed) != 0)
                    throw ConnectionFailure();
                pending = request;
            }

            var json = JsonSerializer.SerializeToUtf8Bytes(new { id = request.Id, operation, body });
            if (json.Length >= EnvelopeLimit)
                throw new FixedEntryTransportException("固定入口控制请求超出长度限制。", retryable: false);
            var line = new byte[json.Length + 1];
            json.CopyTo(line, 0);
            line[^1] = (byte)'\n';

            try
            {
                await process.StandardInput.BaseStream.WriteAsync(line, limit.Token).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            {
                throw ConnectionFailure();
            }
            finally
            {
                Array.Clear(json);
                Array.Clear(line);
            }

            return await request.Response.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (lifetime.IsCancellationRequested || Exited.IsCompleted)
                throw ConnectionFailure();
            throw new FixedEntryTransportException("固定入口控制请求超时。");
        }
        finally
        {
            if (request is not null)
            {
                lock (responseGate)
                {
                    if (ReferenceEquals(pending, request))
                        pending = null;
                }
            }
            if (entered)
                exchange.Release();
        }
    }

    private async Task ReadResponsesAsync()
    {
        try
        {
            await ReadLinesAsync(process.StandardOutput, EnvelopeLimit + ControlMarker.Length, HandleResponse,
                lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            lock (responseGate)
            {
                responseStreamClosed = true;
                pending?.Response.TrySetException(ConnectionFailure());
            }
        }
    }

    private void HandleResponse(string line)
    {
        if (!line.StartsWith(ControlMarker, StringComparison.Ordinal))
            return;
        try
        {
            using var document = JsonDocument.Parse(line[ControlMarker.Length..]);
            var envelope = document.RootElement;
            if (envelope.ValueKind != JsonValueKind.Object ||
                !envelope.TryGetProperty("id", out var requestId) ||
                requestId.ValueKind != JsonValueKind.Number || !requestId.TryGetInt64(out var id))
                return;

            lock (responseGate)
            {
                if (pending is not { } request || request.Id != id)
                    return; // An expired request can reply after its replacement has been sent.
                if (envelope.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object)
                    request.Response.TrySetResult(response.Clone());
                else
                    request.Response.TrySetException(new FixedEntryTransportException("固定入口返回无效响应。"));
            }
        }
        catch (JsonException) { /* Ignore protocol markers that do not contain a valid response envelope. */ }
    }

    private async Task ReadDiagnosticsAsync(int gatewayPort)
    {
        try
        {
            await ReadLinesAsync(process.StandardError, 2048, line =>
            {
                var match = AllocatedPort.Match(line.Trim());
                if (match.Success && int.TryParse(match.Groups[1].Value, out var port) &&
                    int.TryParse(match.Groups[2].Value, out var target) && target == gatewayPort && port is >= 1 and <= 65535)
                    allocated.TrySetResult(port);

                FixedEntryTransportException? failure = null;
                if (line.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase))
                    failure = new("SSH 主机指纹校验失败，请核实后手动连接。", retryable: false);
                else if (line.Contains("Permission denied (", StringComparison.OrdinalIgnoreCase))
                    failure = new("SSH 密钥认证失败，请检查密钥或 SSH agent。", retryable: false);
                else if (line.Contains("CATUNNEL_CONTROL_UNSUPPORTED_PYTHON", StringComparison.Ordinal) ||
                         (line.Contains("python3", StringComparison.OrdinalIgnoreCase) &&
                          (line.Contains("command not found", StringComparison.OrdinalIgnoreCase) ||
                           line.Contains("python3: not found", StringComparison.OrdinalIgnoreCase))))
                    failure = new("服务器需要 Python 3.9 或更新版本运行固定入口。", retryable: false);
                else if (line.Contains("remote port forwarding failed", StringComparison.OrdinalIgnoreCase))
                    failure = new("服务器拒绝动态反向转发。");

                if (failure is not null)
                    Interlocked.Exchange(ref reportedFailure, failure);
            }, lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task ObserveExitAsync()
    {
        await Exited.ConfigureAwait(false);
        try { await stderr.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
        catch (TimeoutException) { }
        allocated.TrySetException(ConnectionFailure());
        lock (responseGate)
            pending?.Response.TrySetException(ConnectionFailure());
    }

    private FixedEntryTransportException ConnectionFailure() => Volatile.Read(ref reportedFailure) ??
        new FixedEntryTransportException("固定入口 SSH 会话已断开。");

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        lifetime.Cancel();
        StopOwnedProcess(process);
        try { await Task.WhenAll(stdout, stderr, observer).WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); }
        catch (Exception error) when (error is TimeoutException or InvalidOperationException or IOException) { }
        process.Dispose();
        lifetime.Dispose();
    }

    private static async Task VerifySshConfigurationAsync(ManagedProfile profile, int gatewayPort,
        CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        using var config = new Process { StartInfo = CreateStartInfo(profile, gatewayPort, configOnly: true) };
        if (!config.Start())
            throw new FixedEntryTransportException("无法读取 SSH 转发配置。");

        var expected = FormattableString.Invariant($"remoteforward [127.0.0.1]:0 [127.0.0.1]:{gatewayPort}");
        var matched = 0;
        var unexpected = false;
        try
        {
            var output = ReadLinesAsync(config.StandardOutput, 4096, line =>
            {
                if (line == expected)
                    matched++;
                else if (line.StartsWith("remoteforward ", StringComparison.Ordinal) ||
                         line.StartsWith("localforward ", StringComparison.Ordinal) ||
                         line.StartsWith("dynamicforward ", StringComparison.Ordinal))
                    unexpected = true;
            }, limit.Token);
            await Task.WhenAll(config.WaitForExitAsync(limit.Token), output,
                ReadLinesAsync(config.StandardError, 1024, _ => { }, limit.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FixedEntryTransportException("读取 SSH 有效配置超时。");
        }
        finally { StopOwnedProcess(config); }

        if (config.ExitCode != 0 || matched != 1 || unexpected)
            throw new FixedEntryTransportException("SSH 配置未解析为唯一的回环反向转发，请检查别名的转发设置。",
                retryable: false);
    }

    private static ProcessStartInfo CreateStartInfo(ManagedProfile profile, int gatewayPort, bool configOnly)
    {
        var info = new ProcessStartInfo(ProfileSsh.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = !configOnly,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        string[] options = ["-T", "-a", "-x", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "UpdateHostKeys=no", "-o", "PermitLocalCommand=no", "-o", "RemoteCommand=none",
            "-o", "ControlMaster=no", "-o", "ControlPath=none", "-o", "SessionType=default",
            "-o", "StdinNull=no", "-o", "ForkAfterAuthentication=no", "-o", "ClearAllForwardings=no",
            "-o", "Tunnel=no", "-o", "ConnectTimeout=8", "-o", "ConnectionAttempts=1",
            "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3"];
        foreach (var option in options)
            info.ArgumentList.Add(option);
        info.ArgumentList.Add(configOnly ? "-G" : "-v");
        info.ArgumentList.Add("-R");
        info.ArgumentList.Add(FormattableString.Invariant($"127.0.0.1:0:127.0.0.1:{gatewayPort}"));
        ProfileSsh.AppendDestination(info, profile);
        if (!configOnly)
            info.ArgumentList.Add("exec " + ShellLiteral(PythonExecutable(profile.FixedEntryPythonPath)) +
                " -I -u -c " + ShellLiteral(ControlStream) + " " +
                profile.RemotePort.ToString(CultureInfo.InvariantCulture));
        return info;
    }

    private static string PythonExecutable(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return "python3";
        if (path.Length > 1024 || !SafePythonPath.IsMatch(path) ||
            path.Split('/').Any(component => component is "." or ".."))
            throw new FixedEntryTransportException("固定入口 Python 必须是服务器上的绝对路径。", retryable: false);
        return path;
    }

    private static string ShellLiteral(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static void StopOwnedProcess(Process child)
    {
        try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
    }

    // Read and discard oversized lines without retaining process banners, credentials or stderr logs.
    private static async Task ReadLinesAsync(StreamReader reader, int maximum, Action<string> consume,
        CancellationToken token)
    {
        var input = new char[1024];
        var line = new StringBuilder();
        var discard = false;
        while (true)
        {
            var count = await reader.ReadAsync(input.AsMemory(), token).ConfigureAwait(false);
            if (count == 0)
                return;

            for (var i = 0; i < count; i++)
            {
                if (input[i] == '\n')
                {
                    if (!discard)
                        consume(line.ToString().TrimEnd('\r'));
                    line.Clear();
                    discard = false;
                }
                else if (!discard)
                {
                    if (line.Length == maximum)
                    {
                        line.Clear();
                        discard = true;
                    }
                    else line.Append(input[i]);
                }
            }
        }
    }

    // The control socket speaks the unchanged upstream relay protocol. This wrapper only frames
    // independent control exchanges and runs a read-only listener check on the same SSH host.
    private const string ControlStream = """
        import json
        import os
        from pathlib import Path
        import socket
        import stat
        import subprocess
        import sys

        if sys.version_info < (3, 9):
            print("CATUNNEL_CONTROL_UNSUPPORTED_PYTHON", file=sys.stderr)
            sys.exit(1)

        entry = int(sys.argv[1])
        if not 1 <= entry <= 65535:
            sys.exit(1)
        runtime = Path.home() / ".catunnel" / "fixed-entry" / str(entry) / "r"

        def relay(body):
            request = json.dumps(body, separators=(",", ":")).encode("utf-8") + b"\n"
            if len(request) > 4096:
                return {"ok": False, "error": "line_too_long"}
            try:
                directory = runtime.lstat()
                if not stat.S_ISDIR(directory.st_mode) or stat.S_IMODE(directory.st_mode) != 0o700 or directory.st_uid != os.getuid():
                    return {"ok": False, "error": "runtime_unsafe"}
                path = runtime / "control.sock"
                identity = path.lstat()
                if not stat.S_ISSOCK(identity.st_mode) or identity.st_uid != os.getuid():
                    return {"ok": False, "error": "runtime_unsafe"}
                with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as channel:
                    channel.settimeout(5)
                    channel.connect(str(path))
                    channel.sendall(request)
                    with channel.makefile("rb") as reader:
                        answer = reader.readline(4097)
                if len(answer) > 4096 or not answer.endswith(b"\n"):
                    return {"ok": False, "error": "response_invalid"}
                result = json.loads(answer)
                if not isinstance(result, dict) or type(result.get("ok")) is not bool:
                    return {"ok": False, "error": "response_invalid"}
                return result
            except TimeoutError:
                return {"ok": False, "error": "control_timeout"}
            except (FileNotFoundError, ConnectionRefusedError):
                return {"ok": False, "error": "helper_unavailable"}
            except (OSError, ValueError):
                return {"ok": False, "error": "control_io_failed"}

        def verify_listener(body):
            port = body.get("port")
            if type(port) is not int or not 1 <= port <= 65535:
                return {"state": "unknown"}
            found_v4 = False
            unknown = False
            try:
                env = dict(os.environ, LC_ALL="C")
                check = subprocess.run(["ss", "-H", "-ltn", "sport = :" + str(port)],
                                       stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                       stderr=subprocess.DEVNULL, text=True, timeout=2.5, env=env)
                if check.returncode or len(check.stdout) > 16384:
                    return {"state": "unknown"}
                for line in check.stdout.splitlines():
                    columns = line.split()
                    if len(columns) < 5 or columns[0] != "LISTEN":
                        unknown = True
                        continue
                    host, separator, selected = columns[3].rpartition(":")
                    if not separator or selected != str(port):
                        unknown = True
                        continue
                    host = host.strip("[]")
                    if host not in ("127.0.0.1", "::1"):
                        return {"state": "unsafe"}
                    found_v4 |= host == "127.0.0.1"
            except (OSError, ValueError, subprocess.TimeoutExpired):
                return {"state": "unknown"}
            return {"state": "loopback" if found_v4 and not unknown else "unknown"}

        while True:
            line = sys.stdin.buffer.readline(8193)
            if not line:
                break
            if len(line) > 8192 or not line.endswith(b"\n"):
                break
            try:
                message = json.loads(line)
                if not isinstance(message, dict):
                    continue
                request_id, operation, body = (message.get(key) for key in ("id", "operation", "body"))
                if type(request_id) is not int or request_id < 1 or not isinstance(body, dict):
                    continue
            except ValueError:
                continue
            if operation == "relay":
                response = relay(body)
            elif operation == "verify_listener":
                response = verify_listener(body)
            else:
                response = {"ok": False, "error": "request_invalid"}
            print("CATUNNEL_CONTROL_V1 " + json.dumps({"id": request_id, "response": response}, separators=(",", ":")))
        """;
}
