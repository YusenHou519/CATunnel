using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;

namespace CATunnel.Windows;

internal sealed record TunnelSnapshot(ManagedProfile Profile, bool Desired, bool CanProbe, string TunnelStatus,
    string ProxyStatus, string Detail, bool CanChangeMode = false, int? SshPid = null, int? BackendPort = null,
    bool DiagnosticsRunning = false);

internal sealed record TunnelLogEntry(DateTimeOffset At, string Detail);

internal sealed class TunnelManager : IDisposable
{
    private sealed class Connection(ManagedProfile profile)
    {
        public ManagedProfile Profile { get; set; } = profile;
        public Run? Current { get; set; }
        public Task Worker { get; set; } = Task.CompletedTask;
        public bool Desired { get; set; }
        public bool Verified { get; set; }
        public int? SshPid { get; set; }
        public int? BackendPort { get; set; }
        public string TunnelStatus { get; set; } = "已断开";
        public string ProxyStatus { get; set; } = "未检测";
        public string Detail { get; set; } = "";
        public bool DiagnosticsRunning { get; set; }
        public List<NetworkReport> Reports { get; } = [];
        public List<TunnelLogEntry> Log { get; } = [];

        public TunnelSnapshot Snapshot() => new(Profile, Desired, Verified, TunnelStatus, ProxyStatus, Detail,
            Current is null, SshPid, BackendPort, DiagnosticsRunning);
    }

    private sealed class Run : IDisposable
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public SemaphoreSlim ProbeRequest { get; } = new(0, 1);
        public FixedEntryFence EntryFence { get; } = new();

        public void Dispose()
        {
            Cancellation.Dispose();
            ProbeRequest.Dispose();
        }
    }

    private sealed class TunnelFailure(string message, bool retry = true, bool forwardingConflict = false) : Exception(message)
    {
        public bool Retry { get; } = retry;
        public bool ForwardingConflict { get; } = forwardingConflict;
    }

    private readonly object gate = new();
    private readonly ChildProcessGroup children = new();
    private readonly Dictionary<string, Connection> connections;
    private readonly string statusPath;
    private readonly string reportsPath;
    private readonly HashSet<string> resumeAliases = new(StringComparer.OrdinalIgnoreCase);
    private bool suspended;
    private bool shuttingDown;
    public event Action? Changed;

    public TunnelManager(IReadOnlyList<ManagedProfile> profiles, string? statusFile = null)
    {
        statusPath = statusFile ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CATunnel-Windows", "Tray", "status.json");
        reportsPath = Path.ChangeExtension(statusPath, ".diagnostics.json");
        connections = profiles.ToDictionary(profile => profile.Alias, profile => new Connection(profile),
            StringComparer.OrdinalIgnoreCase);
        LoadReports();
        Publish();
    }

    public IReadOnlyList<TunnelSnapshot> GetSnapshots()
    {
        lock (gate)
            return connections.Values.Select(connection => connection.Snapshot()).ToArray();
    }

    public void Start(string alias)
    {
        bool changed;
        lock (gate)
            changed = StartLocked(alias);
        if (changed)
            Publish();
    }

    private bool StartLocked(string alias)
    {
        if (shuttingDown || !connections.TryGetValue(alias, out var connection) || connection.Desired)
            return false;
        if (suspended)
            return resumeAliases.Add(alias);

        var run = new Run();
        var previous = connection.Worker;
        connection.Current = run;
        connection.Desired = true;
        connection.Verified = false;
        connection.TunnelStatus = "连接中";
        connection.ProxyStatus = "等待隧道";
        connection.Detail = "";
        connection.DiagnosticsRunning = false;
        AddLog(connection, "开始连接 SSH 隧道。");
        connection.Worker = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            await MaintainAsync(connection, run).ConfigureAwait(false);
        });
        return true;
    }

    public void Stop(string alias)
    {
        lock (gate)
        {
            resumeAliases.Remove(alias);
            if (!connections.TryGetValue(alias, out var connection) || !connection.Desired)
                return;
            connection.Desired = false;
            connection.Verified = false;
            connection.TunnelStatus = "正在断开";
            connection.ProxyStatus = "未检测";
            connection.Detail = "";
            connection.DiagnosticsRunning = false;
            AddLog(connection, "已请求断开隧道。");
            connection.Current?.Cancellation.Cancel();
        }
        Publish();
    }

    public void Probe(string alias)
    {
        lock (gate)
        {
            if (connections.TryGetValue(alias, out var connection) &&
                connection is { Verified: true, DiagnosticsRunning: false, Current: { } run } &&
                connection.ProxyStatus != "检测中" && run.ProbeRequest.CurrentCount == 0)
            {
                connection.DiagnosticsRunning = true;
                run.ProbeRequest.Release();
            }
        }
    }

    public NetworkReport[] GetReports(string alias)
    {
        lock (gate)
            return connections.TryGetValue(alias, out var connection) ? connection.Reports.ToArray() : [];
    }

    public TunnelLogEntry[] GetLog(string alias)
    {
        lock (gate)
            return connections.TryGetValue(alias, out var connection) ? connection.Log.ToArray() : [];
    }

    public void ApplyProfiles(IReadOnlyList<ManagedProfile> profiles, Action<IReadOnlyList<ManagedProfile>> save)
    {
        lock (gate)
        {
            if (shuttingDown)
                throw new InvalidOperationException("应用正在退出。");
            var updates = profiles.ToDictionary(profile => profile.Alias, StringComparer.OrdinalIgnoreCase);
            foreach (var connection in connections.Values.Where(state => state.Current is not null))
                if (!updates.TryGetValue(connection.Profile.Alias, out var profile) || !SameEndpoint(profile, connection.Profile))
                    throw new InvalidOperationException("请先断开当前隧道，再修改连接参数或删除服务器。");

            save(profiles);
            var ordered = profiles.Select(profile => connections.TryGetValue(profile.Alias, out var connection)
                ? connection : new Connection(profile)).ToArray();
            connections.Clear();
            for (var i = 0; i < profiles.Count; i++)
            {
                var connection = ordered[i];
                var profile = profiles[i];
                if (connection.Profile != profile)
                {
                    if (connection.Profile.AutoReconnect && !profile.AutoReconnect)
                        resumeAliases.Remove(profile.Alias);
                    if (!SameEndpoint(connection.Profile, profile))
                    {
                        connection.Reports.Clear();
                        connection.TunnelStatus = "已断开";
                        connection.ProxyStatus = "未检测";
                        connection.Detail = "";
                    }
                    connection.Profile = profile;
                    AddLog(connection, "已更新服务器配置。");
                }
                connections.Add(profile.Alias, connection);
            }
            resumeAliases.IntersectWith(connections.Keys);
            SaveReports();
        }
        Publish();
    }

    public void Suspend()
    {
        lock (gate)
        {
            if (shuttingDown || suspended)
                return;
            suspended = true;
            foreach (var connection in connections.Values.Where(state => state.Desired))
            {
                if (connection.Profile.AutoReconnect)
                    resumeAliases.Add(connection.Profile.Alias);
                connection.Desired = false;
                connection.Verified = false;
                connection.DiagnosticsRunning = false;
                connection.TunnelStatus = "系统休眠";
                connection.ProxyStatus = "未检测";
                connection.Detail = "Windows 正在休眠。";
                AddLog(connection, connection.Detail);
                connection.Current?.Cancellation.Cancel();
            }
        }
        Publish();
    }

    public void Resume()
    {
        lock (gate)
        {
            if (shuttingDown || !suspended)
                return;
            suspended = false;
            foreach (var connection in connections.Values.Where(state => state.TunnelStatus == "系统休眠"))
            {
                connection.TunnelStatus = "已断开";
                connection.Detail = "";
                AddLog(connection, "Windows 已从休眠恢复。");
            }
            foreach (var alias in resumeAliases)
                StartLocked(alias);
            resumeAliases.Clear();
        }
        Publish();
    }

    public async Task ShutdownAsync()
    {
        string[] aliases;
        Task[] workers;
        lock (gate)
        {
            shuttingDown = true;
            aliases = connections.Keys.ToArray();
            workers = connections.Values.Select(connection => connection.Worker).ToArray();
        }
        foreach (var alias in aliases)
            Stop(alias);
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    public void Dispose() => children.Dispose();

    private async Task MaintainAsync(Connection connection, Run run)
    {
        var token = run.Cancellation.Token;
        var retrySeconds = 5;
        var hadConnection = false;
        var forwardingFailures = 0;
        string? terminalError = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!await LocalProxyReadyAsync(connection.Profile.LocalPort, token).ConfigureAwait(false))
                    {
                        var detail = $"本机代理 127.0.0.1:{connection.Profile.LocalPort} 不可达。";
                        if (!connection.Profile.AutoReconnect)
                            throw new TunnelFailure(detail, retry: false);
                        Update(connection, run, state =>
                        {
                            state.TunnelStatus = "等待本机代理";
                            state.ProxyStatus = "本机端口不可达";
                            state.Detail = detail;
                        });
                        await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                        continue;
                    }

                    void Connected()
                    {
                        retrySeconds = 5;
                        forwardingFailures = 0;
                        hadConnection = true;
                    }

                    if (connection.Profile.UseFixedEntry)
                        await ConnectFixedEntryAsync(connection, run, Connected).ConfigureAwait(false);
                    else
                        await ConnectAsync(connection, run, Connected).ConfigureAwait(false);
                    throw new TunnelFailure("SSH 连接已断开。");
                }
                catch (TunnelFailure error) when (!error.Retry)
                {
                    terminalError = error.Message;
                    break;
                }
                catch (FixedEntryProtocolException error) when (!error.Retryable)
                {
                    terminalError = error.Message;
                    break;
                }
                catch (FixedEntryTransportException error) when (!error.Retryable)
                {
                    terminalError = error.Message;
                    break;
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    var detail = error is TunnelFailure or FixedEntryProtocolException or FixedEntryTransportException
                        ? error.Message : "无法启动或检查 SSH 隧道。";
                    if (error is TunnelFailure { ForwardingConflict: true })
                        forwardingFailures++;
                    else
                        forwardingFailures = 0;

                    var forwardingRetriesExhausted = forwardingFailures > 0 && (!hadConnection || forwardingFailures > 5);
                    if (!connection.Profile.AutoReconnect ||
                        (forwardingRetriesExhausted && !connection.Profile.KeepRetryingForwardingFailure))
                    {
                        terminalError = detail;
                        break;
                    }
                    var delay = forwardingRetriesExhausted ? 60 : retrySeconds;
                    Update(connection, run, state =>
                    {
                        state.TunnelStatus = "等待重连";
                        state.ProxyStatus = "未检测";
                        state.DiagnosticsRunning = false;
                        state.Detail = $"{detail} {delay} 秒后重试。";
                    });
                    await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
                    retrySeconds = Math.Min(retrySeconds * 2, 30);
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(connection.Current, run))
                {
                    connection.Current = null;
                    connection.Desired = false;
                    connection.Verified = false;
                    connection.DiagnosticsRunning = false;
                    connection.SshPid = null;
                    connection.BackendPort = null;
                    if (connection.TunnelStatus != "系统休眠")
                    {
                        connection.TunnelStatus = terminalError is null ? "已断开" : "连接失败";
                        connection.ProxyStatus = "未检测";
                        connection.Detail = terminalError ?? "";
                        AddLog(connection, terminalError ?? "SSH 隧道已断开。");
                    }
                }
            }
            run.Dispose();
            Publish();
        }
    }

    private async Task ConnectFixedEntryAsync(Connection connection, Run run, Action connected)
    {
        var profile = connection.Profile;
        var token = run.Cancellation.Token;
        Update(connection, run, state =>
        {
            state.TunnelStatus = "连接中";
            state.ProxyStatus = "等待隧道";
            state.Detail = "正在为固定入口申请临时 SSH 后端。";
        });

        await using var gateway = new FixedEntryGateway(profile.LocalPort);
        await using var session = await FixedEntrySession.StartAsync(profile, gateway.Port, children, token).ConfigureAwait(false);
        FixedEntryLease? lease = null;
        try
        {
            Update(connection, run, state =>
            {
                state.SshPid = session.Pid;
                state.BackendPort = session.BackendPort;
                state.TunnelStatus = "验证远端监听";
                state.Detail = "正在验证固定入口与临时后端的回环监听。";
            });
            await session.VerifyLoopbackAsync(session.BackendPort, token).ConfigureAwait(false);
            await session.VerifyLoopbackAsync(profile.RemotePort, token).ConfigureAwait(false);
            lease = await run.EntryFence.AcquireAsync(session, profile.RemotePort, gateway.HealthKey, token).ConfigureAwait(false);
            gateway.EnableData();

            connected();
            await RunConnectedAsync(connection, run, () => lease.MaintainAsync(token),
                $"固定入口 127.0.0.1:{profile.RemotePort} 已接入临时后端。").ConfigureAwait(false);
        }
        finally
        {
            Update(connection, run, state =>
            {
                state.Verified = false;
                state.SshPid = null;
                state.BackendPort = null;
            });
            if (lease is not null)
                await lease.ReleaseAsync().ConfigureAwait(false);
        }
    }

    private async Task ConnectAsync(Connection connection, Run run, Action connected)
    {
        var profile = connection.Profile;
        var token = run.Cancellation.Token;
        token.ThrowIfCancellationRequested();
        Update(connection, run, state =>
        {
            state.TunnelStatus = "连接中";
            state.ProxyStatus = "等待隧道";
            state.Detail = "";
        });

        using var ssh = new Process { StartInfo = ManagedSsh.Forward(profile) };
        var acknowledgment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedAck = ManagedSsh.ForwardAcknowledgment(profile);
        TunnelFailure? sshFailure = null;
        ssh.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not { } line)
                return;
            if (line.Contains(expectedAck, StringComparison.Ordinal))
                acknowledgment.TrySetResult();
            else if (ClassifySshFailure(line) is { } error)
                Interlocked.Exchange(ref sshFailure, error);
        };
        if (!ssh.Start())
            throw new TunnelFailure("无法启动 Windows OpenSSH。");
        try
        {
            children.Add(ssh);
            ssh.BeginErrorReadLine();
            Update(connection, run, state => state.SshPid = ssh.Id);
            var exit = ssh.WaitForExitAsync();
            Task first;
            try
            {
                first = await Task.WhenAny(acknowledgment.Task, exit)
                    .WaitAsync(TimeSpan.FromSeconds(18), token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw Volatile.Read(ref sshFailure) ?? new TunnelFailure("未收到服务器的转发确认。");
            }
            if (first == exit || ssh.HasExited)
                throw Volatile.Read(ref sshFailure) ?? new TunnelFailure("SSH 在建立转发前退出。");

            Update(connection, run, state => state.TunnelStatus = "验证远端监听");
            ListenerCheck listener = await ManagedSsh.CheckListenerAsync(profile, token).ConfigureAwait(false);
            if (listener.State == ListenerState.Unverified && !ssh.HasExited)
            {
                await Task.Delay(1500, token).ConfigureAwait(false);
                listener = await ManagedSsh.CheckListenerAsync(profile, token).ConfigureAwait(false);
            }
            if (listener.State == ListenerState.ExternalBinding)
                throw new TunnelFailure(listener.Detail, retry: false);
            if (listener.State != ListenerState.Loopback)
                throw new TunnelFailure(listener.Detail);
            if (ssh.HasExited)
                throw Volatile.Read(ref sshFailure) ?? new TunnelFailure("SSH 在检查监听时断开。");

            connected();
            await RunConnectedAsync(connection, run, () => exit.WaitAsync(token), listener.Detail).ConfigureAwait(false);
        }
        finally
        {
            Update(connection, run, state =>
            {
                state.Verified = false;
                state.SshPid = null;
            });
            try
            {
                if (!ssh.HasExited)
                    ssh.Kill(entireProcessTree: true);
                await ssh.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or TimeoutException) { }
        }
    }

    private async Task RunConnectedAsync(Connection connection, Run run, Func<Task> untilDisconnect, string detail)
    {
        Update(connection, run, state =>
        {
            state.Verified = true;
            state.TunnelStatus = "已连接";
            state.ProxyStatus = "检测中";
            state.Detail = detail;
        });
        using var probeLifetime = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation.Token);
        var probes = ProbeLoopAsync(connection, run, probeLifetime.Token);
        try { await untilDisconnect().ConfigureAwait(false); }
        finally
        {
            probeLifetime.Cancel();
            await probes.ConfigureAwait(false);
        }
    }

    private async Task ProbeLoopAsync(Connection connection, Run run, CancellationToken token)
    {
        try
        {
            var manual = false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Update(connection, run, state =>
                {
                    state.ProxyStatus = "检测中";
                    state.DiagnosticsRunning = true;
                });
                try
                {
                    ProxyCheck result;
                    try { result = await ManagedSsh.CheckProxyAsync(connection.Profile, token).ConfigureAwait(false); }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        result = new ProxyCheck(false, "代理检测未能完成，可以手动重试。");
                    }
                    token.ThrowIfCancellationRequested();
                    Update(connection, run, state =>
                    {
                        state.ProxyStatus = result.Healthy ? "可达" : "检测失败";
                        state.Detail = result.Detail;
                    });
                    await CheckNetworkAsync(connection, run, manual, token).ConfigureAwait(false);
                }
                finally
                {
                    Update(connection, run, state => state.DiagnosticsRunning = false);
                }
                await run.ProbeRequest.WaitAsync(token).ConfigureAwait(false);
                manual = true;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task CheckNetworkAsync(Connection connection, Run run, bool manual, CancellationToken token)
    {
        try
        {
            var profile = connection.Profile;
            var report = await NetworkDiagnostics.CheckAsync(profile, manual && profile.AssessIpRisk, token).ConfigureAwait(false);
            Update(connection, run, state =>
            {
                state.Reports.Insert(0, report);
                if (state.Reports.Count > 20)
                    state.Reports.RemoveAt(20);
                SaveReports();
                AddLog(state, $"网络诊断完成，{report.Results.Count(result => result.Available)}/{report.Results.Count} 项可达。");
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            Update(connection, run, state => AddLog(state, "网络诊断未能完成。"));
        }
    }

    private static async Task<bool> LocalProxyReadyAsync(int port, CancellationToken token)
    {
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync("127.0.0.1", port, token).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is SocketException or TimeoutException) { return false; }
    }

    private static TunnelFailure? ClassifySshFailure(string line)
    {
        if (line.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase))
            return new TunnelFailure("SSH 主机指纹校验失败。请核实服务器指纹后手动连接。", retry: false);
        if (line.Contains("Permission denied (", StringComparison.OrdinalIgnoreCase))
            return new TunnelFailure("SSH 密钥认证失败。请检查密钥或 SSH agent 后手动连接。", retry: false);
        if (line.Contains("remote port forwarding failed", StringComparison.OrdinalIgnoreCase))
            return new TunnelFailure("远端端口被占用，或服务器拒绝转发。", forwardingConflict: true);
        return null;
    }

    private void Update(Connection connection, Run run, Action<Connection> update)
    {
        lock (gate)
        {
            if (!ReferenceEquals(connection.Current, run) || run.Cancellation.IsCancellationRequested)
                return;
            var previous = (connection.TunnelStatus, connection.ProxyStatus, connection.Detail);
            update(connection);
            if (previous != (connection.TunnelStatus, connection.ProxyStatus, connection.Detail))
                AddLog(connection, string.IsNullOrEmpty(connection.Detail) ? connection.TunnelStatus
                    : $"{connection.TunnelStatus} / {connection.ProxyStatus} — {connection.Detail}");
        }
        Publish();
    }

    private static void AddLog(Connection connection, string detail)
    {
        connection.Log.Add(new(DateTimeOffset.Now, detail));
        if (connection.Log.Count > 150)
            connection.Log.RemoveAt(0);
    }

    private static bool SameEndpoint(ManagedProfile left, ManagedProfile right) =>
        (left.HostName, left.UserName, left.SshPort, left.IdentityFile, left.RemotePort, left.LocalPort,
            left.UseFixedEntry, left.FixedEntryPythonPath) ==
        (right.HostName, right.UserName, right.SshPort, right.IdentityFile, right.RemotePort, right.LocalPort,
            right.UseFixedEntry, right.FixedEntryPythonPath);

    private sealed record DiagnosticHistory(ManagedProfile Profile, NetworkReport[] Reports);

    private void LoadReports()
    {
        try
        {
            if (!File.Exists(reportsPath) || new FileInfo(reportsPath).Length > 8_388_608)
                return;
            foreach (var item in JsonSerializer.Deserialize<DiagnosticHistory[]>(File.ReadAllText(reportsPath)) ?? [])
                if (item?.Profile is { Alias.Length: > 0 } profile && connections.TryGetValue(profile.Alias, out var connection) &&
                    SameEndpoint(profile, connection.Profile) && item.Reports is { } reports)
                    connection.Reports.AddRange(reports.Where(report => report?.Results is not null).Take(20));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void SaveReports()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(reportsPath)!);
            var temporary = reportsPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(connections.Values.Where(connection => connection.Reports.Count > 0)
                .Select(connection => new DiagnosticHistory(connection.Profile, connection.Reports.ToArray()))));
            File.Move(temporary, reportsPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void Publish()
    {
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(statusPath)!);
                var temporary = statusPath + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(new
                {
                    updatedAt = DateTimeOffset.Now,
                    appPid = Environment.ProcessId,
                    tunnels = connections.Values.Select(connection => new
                    {
                        alias = connection.Profile.Alias,
                        remotePort = connection.Profile.RemotePort,
                        fixedEntry = connection.Profile.UseFixedEntry,
                        backendPort = connection.BackendPort,
                        desired = connection.Desired,
                        sshPid = connection.SshPid,
                        tunnelStatus = connection.TunnelStatus,
                        proxyStatus = connection.ProxyStatus,
                        detail = connection.Detail
                    })
                }, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, statusPath, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Changed?.Invoke();
    }
}
