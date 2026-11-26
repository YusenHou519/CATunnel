using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CATunnel.Windows;

internal sealed class FixedEntryProtocolException(string message, bool retryable = false, bool retryRenewal = false)
    : IOException(message)
{
    public bool Retryable { get; } = retryable;
    public bool RetryRenewal { get; } = retryRenewal;
}

// A confirmed generation fences recovery against another client claiming the same entry.
internal sealed class FixedEntryFence
{
    private string? epoch;
    private long generation;

    public async Task<FixedEntryLease> AcquireAsync(FixedEntrySession session, int entryPort,
        string healthKey, CancellationToken token)
    {
        var status = await FixedEntryLease.RequestAsync(session, new { op = "status" }, token).ConfigureAwait(false);
        var currentEpoch = FixedEntryLease.ReadEpoch(status);
        var currentGeneration = FixedEntryLease.ReadGeneration(status);
        if (FixedEntryLease.ReadNumber(status, "port") != entryPort)
            throw new FixedEntryProtocolException("远端转接程序的固定端口与配置不一致。");
        var active = FixedEntryLease.ReadActiveGeneration(status, currentGeneration);

        if (epoch == currentEpoch && generation != currentGeneration)
            throw new FixedEntryProtocolException("固定入口已被其他会话接管，或上次接管结果未知。请检查后手动重连。");
        if (epoch != currentEpoch && active.HasValue)
            throw new FixedEntryProtocolException("固定入口还有其他活动通道，等待其租约结束。", retryable: true);

        // Remember what we saw even if 'begin' takes effect but its response is lost.
        epoch = currentEpoch;
        generation = currentGeneration;
        var candidate = await FixedEntryLease.RequestAsync(session,
            new { op = "begin", epoch, expected_generation = generation }, token).ConfigureAwait(false);
        var next = FixedEntryLease.ReadGeneration(candidate);
        if (FixedEntryLease.ReadEpoch(candidate) != epoch || next != generation + 1)
            throw FixedEntryLease.InvalidResponse();
        var ticket = FixedEntryLease.ReadToken(candidate, "ticket");
        generation = next;

        var activationStarted = Stopwatch.GetTimestamp();
        var activated = await FixedEntryLease.RequestAsync(session, new
        {
            op = "activate", epoch, generation, ticket, backend_port = session.BackendPort, health_key = healthKey
        }, token).ConfigureAwait(false);
        if (FixedEntryLease.ReadEpoch(activated) != epoch || FixedEntryLease.ReadGeneration(activated) != generation ||
            FixedEntryLease.ReadNumber(activated, "backend_port") != session.BackendPort)
            throw FixedEntryLease.InvalidResponse();
        return new FixedEntryLease(session, epoch, generation, ticket, activationStarted, FixedEntryLease.ReadDuration(activated));
    }
}

internal sealed class FixedEntryLease
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);
    private readonly FixedEntrySession session;
    private readonly string epoch;
    private readonly long generation;
    private readonly string ticket;
    private long confirmedAt;
    private TimeSpan duration;

    public FixedEntryLease(FixedEntrySession session, string epoch, long generation, string ticket,
        long confirmedAt, TimeSpan duration)
    {
        this.session = session;
        this.epoch = epoch;
        this.generation = generation;
        this.ticket = ticket;
        Confirm(confirmedAt, duration);
    }

    public async Task MaintainAsync(CancellationToken token)
    {
        while (true)
        {
            var interval = TimeSpan.FromSeconds(Math.Min(5, duration.TotalSeconds / 3));
            await WaitForTransportAsync(interval, token).ConfigureAwait(false);
            while (true)
            {
                var remaining = Remaining;
                if (remaining < TimeSpan.FromMilliseconds(600))
                    throw new FixedEntryProtocolException("固定入口租约未能续期，正在恢复通道。", retryable: true);
                var started = Stopwatch.GetTimestamp();
                var timeout = remaining - TimeSpan.FromMilliseconds(250);
                try
                {
                    var response = await RequestAsync(session, new { op = "renew", epoch, generation, ticket }, token,
                        timeout < RequestTimeout ? timeout : RequestTimeout).ConfigureAwait(false);
                    if (Remaining <= TimeSpan.Zero)
                        throw new FixedEntryProtocolException("续期响应超过了上次确认的期限，正在恢复通道。", retryable: true);
                    Confirm(started, ReadDuration(response));
                    break;
                }
                catch (FixedEntryProtocolException error) when (error.RetryRenewal && !session.Exited.IsCompleted)
                {
                    await WaitForTransportAsync(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
                }
                catch (FixedEntryTransportException error) when (error.Retryable && !session.Exited.IsCompleted)
                {
                    await WaitForTransportAsync(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
                }
            }
        }
    }

    public async Task ReleaseAsync()
    {
        if (session.Exited.IsCompleted)
            return;
        try
        {
            await RequestAsync(session, new { op = "release", epoch, generation, ticket }, CancellationToken.None,
                TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (IOException) { /* The remote lease expires if the control channel was lost. */ }
    }

    private TimeSpan Remaining => duration - Stopwatch.GetElapsedTime(confirmedAt);

    private void Confirm(long requestStarted, TimeSpan leaseDuration)
    {
        confirmedAt = requestStarted;
        duration = leaseDuration - TimeSpan.FromSeconds(Math.Min(1, leaseDuration.TotalSeconds / 10));
        if (Remaining <= TimeSpan.Zero)
            throw new FixedEntryProtocolException("固定入口租约确认超时，正在恢复通道。", retryable: true);
    }

    private async Task WaitForTransportAsync(TimeSpan delay, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var time = Task.Delay(delay, token);
        var completed = await Task.WhenAny(time, session.Exited).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (completed == session.Exited)
            throw new FixedEntryProtocolException("固定入口仍在监听，SSH 后端已断开。", retryable: true);
    }

    internal static async Task<JsonElement> RequestAsync(FixedEntrySession session, object request,
        CancellationToken token, TimeSpan? timeout = null)
    {
        var response = await session.RequestAsync(request, token, timeout ?? RequestTimeout).ConfigureAwait(false);
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("ok", out var ok))
            throw InvalidResponse();
        if (ok.ValueKind == JsonValueKind.True)
            return response;
        if (ok.ValueKind != JsonValueKind.False)
            throw InvalidResponse();

        var code = response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
            ? error.GetString() : null;
        throw code switch
        {
            "superseded" or "stale_generation" => new FixedEntryProtocolException("固定入口已被其他会话接管。请检查后手动重连。"),
            "runtime_missing" or "helper_unavailable"
                => new FixedEntryProtocolException("正在等待服务器的固定入口启动。", retryable: true),
            "runtime_unsafe" or "runtime_busy" or "runtime_not_clean"
                => new FixedEntryProtocolException("远端固定入口程序的运行目录不符合要求。"),
            "health_unavailable" or "control_timeout" or "control_io_failed"
                => new FixedEntryProtocolException("固定入口暂时未收到健康验证响应。", retryable: true, retryRenewal: true),
            "epoch_mismatch" or "stale_candidate" or "stale_lease" or "health_failed"
                => new FixedEntryProtocolException("固定入口的租约或健康验证已失效。", retryable: true),
            _ => InvalidResponse()
        };
    }

    internal static long ReadNumber(JsonElement response, string property) =>
        response.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) ? number : throw InvalidResponse();

    internal static long ReadGeneration(JsonElement response)
    {
        var generation = ReadNumber(response, "generation");
        return generation is >= 0 and < long.MaxValue ? generation : throw InvalidResponse();
    }

    internal static long? ReadActiveGeneration(JsonElement response, long generation)
    {
        if (!response.TryGetProperty("active_generation", out var active) || !response.TryGetProperty("backend_port", out var port))
            throw InvalidResponse();
        if (active.ValueKind == JsonValueKind.Null && port.ValueKind == JsonValueKind.Null)
            return null;
        if (active.ValueKind == JsonValueKind.Number && active.TryGetInt64(out var value) && value > 0 && value <= generation &&
            port.ValueKind == JsonValueKind.Number && port.TryGetInt32(out var number) && number is >= 1 and <= 65535)
            return value;
        throw InvalidResponse();
    }

    internal static string ReadEpoch(JsonElement response)
    {
        var epoch = ReadString(response, "epoch");
        return Regex.IsMatch(epoch, @"\A[A-Za-z0-9_-]{1,128}\z") ? epoch : throw InvalidResponse();
    }

    internal static string ReadToken(JsonElement response, string property)
    {
        var token = ReadString(response, property);
        return Regex.IsMatch(token, @"\A[0-9a-f]{64}\z") ? token : throw InvalidResponse();
    }

    private static string ReadString(JsonElement response, string property) =>
        response.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw InvalidResponse();

    internal static TimeSpan ReadDuration(JsonElement response) =>
        response.TryGetProperty("lease_seconds", out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds is >= 2 and <= 3600
            ? TimeSpan.FromSeconds(seconds) : throw InvalidResponse();

    internal static FixedEntryProtocolException InvalidResponse() =>
        new("远端固定入口协议返回无效，请检查转接程序版本。");
}
