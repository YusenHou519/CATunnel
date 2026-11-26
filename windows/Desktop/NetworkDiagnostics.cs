using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CATunnel.Windows;

internal sealed record NetworkResult(
    string Service, bool Available, int? HttpStatus, TimeSpan? Latency, string Detail, bool Restricted = false)
{
    public string Status => Available ? "可达" : Restricted ? "访问受限" : "失败";
}

internal sealed record NetworkReport(
    DateTimeOffset At, IReadOnlyList<NetworkResult> Results, string? ExitIp, string? Country, string? Risk);

internal static class NetworkDiagnostics
{
    private sealed record Site(string Id, string Name, string Url, bool AcceptsUnauthorized = false);
    private sealed record Evidence(int Connect, int? Http, int Tls, TimeSpan Latency, int ExitCode);

    private const int TraceBodyLimit = 2048;
    private const int RiskBodyLimit = 6144;
    private const string TraceBoundary = "CATUNNEL_TRACE_BODY_V1";
    private static readonly Regex ResultPattern = new(
        @"\ACATUNNEL_NETWORK_V1 ([a-z]+) ([0-9]{3}) ([0-9]{3}) ([0-9]{1,5}) ([0-9]{1,2}(?:\.[0-9]{1,8})?) ([0-9]{1,3})\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex IpPattern = new(@"\A[0-9A-Fa-f:.]{1,45}\z", RegexOptions.CultureInvariant);
    private static readonly Site OpenAi = new("openai", "OpenAI API", "https://api.openai.com/v1/models", true);
    private static readonly Site ClaudeNetwork = new("trace", "Claude 网络连通", "https://claude.ai/cdn-cgi/trace");
    private static readonly Site ClaudeApi = new("claude", "Claude API", "https://api.anthropic.com/v1/models", true);
    private static readonly Site Google = new("google", "Google", "https://www.google.com/generate_204");
    private static readonly (string Key, string Label)[] RiskFlags =
    [
        ("is_datacenter", "机房"), ("isResidential", "住宅"), ("is_vpn", "VPN"), ("is_proxy", "代理"),
        ("is_tor", "Tor"), ("is_abuser", "滥用"), ("is_crawler", "爬虫")
    ];

    public static async Task<NetworkReport> CheckAsync(
        ManagedProfile profile, bool includeOptionalRisk, CancellationToken ct)
    {
        var at = DateTimeOffset.Now;
        var port = profile.RemotePort;
        // Collect the trace separately until all status lines are written, so none can mix with the response body.
        var batch = $"({Probe(port, OpenAi)}) & ({Probe(port, ClaudeApi)}) & ({Probe(port, Google)}) & " +
            $"trace=$( ({Probe(port, ClaudeNetwork, TraceBodyLimit)}) | head -c {TraceBodyLimit + 128}); " +
            $"wait; printf '{TraceBoundary}\\n%s\\n' \"$trace\"";
        var output = await ManagedSsh.RunReadOnlyAsync(profile, Shell(batch), ct).ConfigureAwait(false);
        var (websiteOutput, traceOutput) = SplitBatch(output);
        var (traceBody, traceEvidence) = ParseBody(traceOutput, ClaudeNetwork.Id, TraceBodyLimit);
        var traceResult = Evaluate(ClaudeNetwork, traceEvidence, traceOutput?.ExitCode);
        var (ip, country) = traceResult.Available ? ParseTrace(traceBody) : (null, null);
        if (traceResult.Available && ip is null)
            traceResult = traceResult with { Available = false, Detail = "Claude 响应未包含有效的出口 IP。" };

        NetworkResult[] results =
        [
            EvaluateWebsite(OpenAi, websiteOutput), traceResult,
            EvaluateWebsite(ClaudeApi, websiteOutput), EvaluateWebsite(Google, websiteOutput)
        ];

        var risk = profile.AssessIpRisk && includeOptionalRisk
            ? await CheckRiskAsync(profile, ip, ct).ConfigureAwait(false)
            : null;
        return new(at, Array.AsReadOnly(results), ip, country, risk);
    }

    public static string Ping0Url(string? exitIp)
    {
        var ip = CanonicalIp(exitIp);
        return ip is null ? "https://ping0.cc/" : "https://ping0.cc/ip/" + Uri.EscapeDataString(ip);
    }

    private static string Shell(string command) => "sh -c '" + command.Replace("'", "'\\''") + "'";

    private static string Probe(int port, Site site, int bodyLimit = 0)
    {
        var options = bodyLimit == 0
            ? "--output /dev/null "
            : FormattableString.Invariant($"--max-filesize {bodyLimit} --limit-rate 8k ");
        var headers = site == ClaudeApi ? "--header 'anthropic-version: 2023-06-01' " : "";
        var marker = $"CATUNNEL_NETWORK_V1 {site.Id} %{{http_connect}} %{{http_code}} %{{ssl_verify_result}} %{{time_total}}";
        var prefix = bodyLimit == 0 ? "" : "\\n";
        var command = "LC_ALL=C curl -q --silent --connect-timeout 7 --max-time 12 " +
            "--proto '=https' --noproxy '' --proxy http://127.0.0.1:" +
            port.ToString(CultureInfo.InvariantCulture) + " " + options + headers +
            $"--write-out '{prefix}{marker}' '{site.Url}'";
        return bodyLimit == 0
            ? $"result=$({command}); status=$?; printf '%s %s\\n' \"$result\" \"$status\""
            : $"{command}; printf ' %s\\n' \"$?\"";
    }

    private static ((int ExitCode, string Output)? Websites, (int ExitCode, string Output)? Trace) SplitBatch(
        (int ExitCode, string Output)? response)
    {
        if (response is not { ExitCode: 0 } result)
            return (response, response);
        var output = result.Output.Replace("\r\n", "\n", StringComparison.Ordinal);
        var boundary = "\n" + TraceBoundary + "\n";
        var separator = output.IndexOf(boundary, StringComparison.Ordinal);
        return separator < 0 ? (response, (0, "")) : ((0, output[..separator]), (0, output[(separator + boundary.Length)..]));
    }

    private static NetworkResult EvaluateWebsite(Site site, (int ExitCode, string Output)? response)
    {
        Evidence? evidence = null;
        if (response is { ExitCode: 0 } result)
        {
            foreach (var line in result.Output.Split('\n'))
            {
                var item = ParseEvidence(line.TrimEnd('\r'), site.Id);
                if (item is null)
                    continue;
                if (evidence is not null)
                    return Evaluate(site, null, result.ExitCode);
                evidence = item;
            }
        }
        return Evaluate(site, evidence, response?.ExitCode);
    }

    private static (string Body, Evidence? Evidence) ParseBody(
        (int ExitCode, string Output)? response, string id, int bodyLimit)
    {
        if (response is not { ExitCode: 0 } result)
            return ("", null);
        var output = result.Output.TrimEnd('\r', '\n');
        var separator = output.LastIndexOf('\n');
        if (separator < 0 || separator > bodyLimit)
            return ("", null);
        var body = output[..separator];
        if (Encoding.UTF8.GetByteCount(body) > bodyLimit || body.Contains("CATUNNEL_NETWORK_V1", StringComparison.Ordinal))
            return ("", null);
        return (body, ParseEvidence(output[(separator + 1)..], id));
    }

    private static Evidence? ParseEvidence(string line, string id)
    {
        var match = ResultPattern.Match(line);
        if (!match.Success || match.Groups[1].Value != id)
            return null;
        var connect = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var http = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        var tls = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
        var seconds = double.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture);
        var exitCode = int.Parse(match.Groups[6].Value, CultureInfo.InvariantCulture);
        if ((connect != 0 && connect is < 100 or > 599) || (http != 0 && http is < 100 or > 599) ||
            seconds > 20 || exitCode > 255)
            return null;
        return new(connect, http == 0 ? null : http, tls, TimeSpan.FromSeconds(seconds), exitCode);
    }

    private static NetworkResult Evaluate(Site site, Evidence? evidence, int? sshExitCode)
    {
        NetworkResult Failure(string detail) => new(site.Name, false, evidence?.Http, evidence?.Latency, detail);

        if (sshExitCode is null)
            return Failure("检测超时或输出超过长度限制。");
        if (evidence?.ExitCode == 28)
            return Failure("HTTPS 请求超时。");
        if (sshExitCode == 255)
            return Failure("检测用 SSH 会话未完成。");
        if (evidence is null)
            return Failure("未获得有效的检测结果。");
        if (evidence.Connect == 0)
            return Failure(evidence.ExitCode == 7 ? "无法连接远端回环代理端口。" : "代理 CONNECT 未建立。");
        if (evidence.Connect != 200)
            return Failure($"代理 CONNECT 返回 HTTP {evidence.Connect}。");
        if (evidence.Tls != 0 || evidence.ExitCode is 35 or 60)
            return Failure("TLS 连接或证书验证失败。");
        if (evidence.ExitCode != 0)
            return Failure($"HTTPS 请求失败（curl 退出码 {evidence.ExitCode}）。");
        if (evidence.Http is >= 200 and <= 299)
            return new(site.Name, true, evidence.Http, evidence.Latency, "HTTPS 请求已通过代理。");
        if (evidence.Http == 401 && site.AcceptsUnauthorized)
            return new(site.Name, true, evidence.Http, evidence.Latency, "API 可达，HTTP 401 为未认证请求的预期响应。");
        if (evidence.Http is 401 or 403 or 429)
            return Failure("站点已响应，请求受到站点限制。") with { Restricted = true };
        return Failure(evidence.Http is null ? "未收到站点 HTTP 响应。" : "站点返回非成功状态。");
    }

    private static (string? Ip, string? Country) ParseTrace(string body)
    {
        string? exitIp = null;
        string? country = null;
        foreach (var rawLine in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
                continue;
            var separator = line.IndexOf('=');
            if (separator < 1 || !line[..separator].All(c => c is >= 'a' and <= 'z' or '_'))
                return (null, null);
            var value = line[(separator + 1)..];
            switch (line[..separator])
            {
                case "ip":
                    if (exitIp is not null || CanonicalIp(value) is not { } ip)
                        return (null, null);
                    exitIp = ip;
                    break;
                case "loc":
                    if (country is not null || value.Length != 2 || !value.All(char.IsAsciiLetter))
                        return (null, null);
                    country = value.ToUpperInvariant();
                    break;
            }
        }
        return (exitIp, exitIp is null ? null : country);
    }

    private static string? CanonicalIp(string? input)
    {
        if (input is null || !IpPattern.IsMatch(input) || !IPAddress.TryParse(input, out var address))
            return null;
        var canonical = address.ToString();
        if (!input.Contains(':'))
            return input == canonical ? canonical : null;
        var dotted = input[(input.LastIndexOf(':') + 1)..];
        return !dotted.Contains('.') || CanonicalIp(dotted) is not null ? canonical : null;
    }

    private static async Task<string> CheckRiskAsync(ManagedProfile profile, string? ip, CancellationToken ct)
    {
        if (ip is null)
            return "跳过评分，未取得有效的 Claude 出口 IP。";
        var site = new Site("risk", "Net.Coffee", "https://ip.net.coffee/api/iprisk/" + Uri.EscapeDataString(ip));
        var response = await ManagedSsh.RunReadOnlyAsync(profile, Shell(Probe(profile.RemotePort, site, RiskBodyLimit)), ct)
            .ConfigureAwait(false);
        var (body, evidence) = ParseBody(response, site.Id, RiskBodyLimit);
        var result = Evaluate(site, evidence, response?.ExitCode);
        if (!result.Available)
            return result.Detail;
        return ParseRisk(body, ip) ?? "评分响应格式无效，或与本次 Claude 出口 IP 不匹配。";
    }

    private static string? ParseRisk(string body, string ip)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 12 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!fields.TryAdd(property.Name, property.Value))
                    return null;

            if (fields.TryGetValue("error", out var error) && error.ValueKind != JsonValueKind.Null ||
                fields.TryGetValue("success", out var success) && success.ValueKind is not (JsonValueKind.True or JsonValueKind.Null) ||
                !fields.TryGetValue("ip", out var source) || source.ValueKind != JsonValueKind.String ||
                CanonicalIp(source.GetString()) is not { } sourceIp || !MatchesRiskIp(fields, sourceIp, ip))
                return null;

            var labels = new List<string>();
            if (fields.TryGetValue("trust_score", out var score) && score.ValueKind != JsonValueKind.Null)
            {
                if (score.ValueKind != JsonValueKind.Number || !score.TryGetDouble(out var value) ||
                    !double.IsFinite(value) || value is < 0 or > 100)
                    return null;
                labels.Add($"信任分 {value:0.##}/100");
            }

            var marked = new List<string>();
            var known = false;
            foreach (var (key, label) in RiskFlags)
            {
                if (!fields.TryGetValue(key, out var flag) || flag.ValueKind == JsonValueKind.Null)
                    continue;
                if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return null;
                known = true;
                if (flag.GetBoolean())
                    marked.Add(label);
            }
            if (known)
                labels.Add(marked.Count > 0 ? $"服务标记 {string.Join("、", marked)}" : "已提供的风险标记均为否");
            return labels.Count == 0 ? null : string.Join("  ·  ", labels);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool MatchesRiskIp(Dictionary<string, JsonElement> fields, string sourceIp, string ip)
    {
        if (!fields.TryGetValue("cidr", out var cidr) || cidr.ValueKind == JsonValueKind.Null)
            return sourceIp == ip;
        if (cidr.ValueKind != JsonValueKind.String ||
            !IPNetwork.TryParse(cidr.GetString(), out var network) || network.PrefixLength == 0)
            return false;
        var source = IPAddress.Parse(sourceIp);
        var expected = IPAddress.Parse(ip);
        return network.BaseAddress.AddressFamily == source.AddressFamily && source.AddressFamily == expected.AddressFamily &&
            network.Contains(source) && network.Contains(expected);
    }
}
