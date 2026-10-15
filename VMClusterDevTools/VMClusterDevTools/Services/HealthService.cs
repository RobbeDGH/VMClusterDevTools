using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using VMClusterDevTools.Models;

namespace VMClusterDevTools.Services;

/// <summary>
/// Result of a single process/service health check on one agent.
/// IsRunning is null when the check itself failed (agent unreachable, access denied, ...).
/// </summary>
public record ProcessHealthStatus(string DisplayName, bool? IsRunning, string? Error);

/// <summary>A recent crash dump found under the agent's CrashDump folder.</summary>
public record CrashDumpInfo(string ProcessName, DateTime Timestamp);

/// <summary>Result of a network reachability check.</summary>
public record NetworkHealthStatus(string DisplayName, bool? IsReachable, string? Detail);

/// <summary>Result of an API Gateway web-endpoint check.</summary>
public record WebEndpointHealthStatus(string DisplayName, bool Healthy, string? Detail);

/// <summary>
/// Performs read-only health checks (running processes/services, recent crash dumps,
/// API Gateway reachability) against a remote DataMiner agent.
/// </summary>
public class HealthService
{
    private readonly RemoteCommandRunner _remoteCommandRunner;

    private static readonly Regex CrashDumpRegex = new(
        @"^(?<process>.+?)#(?<pid>\d+)_(?<y>\d{4})_(?<mo>\d{2})_(?<d>\d{2}) (?<h>\d{2})_(?<mi>\d{2})_(?<s>\d{2})(\.high)?\.zip$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Matches Windows Error Reporting dump files, e.g. "SLDataMiner.exe.20592.dmp".</summary>
    private static readonly Regex WerDumpRegex = new(
        @"^(?<process>.+?)\.exe\.(?<pid>\d+)\.dmp$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public HealthService(AppConfig appConfig)
    {
        _remoteCommandRunner = new RemoteCommandRunner(appConfig.PsExecPath, appConfig.UseWinRm);
    }

    public async Task<ProcessHealthStatus> CheckTargetAsync(string hostname, HealthCheckTarget target, CancellationToken ct)
    {
        try
        {
            var isRunning = target.Kind == HealthCheckKind.Service
                ? await CheckServiceRunningAsync(hostname, target.Target, ct)
                : await CheckProcessRunningAsync(hostname, target.Target, ct);

            return new ProcessHealthStatus(target.DisplayName, isRunning, null);
        }
        catch (Exception ex)
        {
            return new ProcessHealthStatus(target.DisplayName, null, ex.Message);
        }
    }

    public async Task<NetworkHealthStatus> CheckPingAsync(string hostname, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(hostname, 1000);
            ct.ThrowIfCancellationRequested();

            return reply.Status == IPStatus.Success
                ? new NetworkHealthStatus("Ping", true, $"{reply.RoundtripTime} ms")
                : new NetworkHealthStatus("Ping", false, reply.Status.ToString());
        }
        catch (PingException ex)
        {
            return new NetworkHealthStatus("Ping", null, ex.Message);
        }
    }

    private async Task<bool?> CheckProcessRunningAsync(string hostname, string imageName, CancellationToken ct)
    {
        var result = await _remoteCommandRunner.RunAsync(
            hostname,
            $"tasklist.exe /FI \"IMAGENAME eq {imageName}\" /NH /FO CSV",
            ct);
        var output = result.Output;

        if (output.Contains("No tasks are running", StringComparison.OrdinalIgnoreCase))
            return false;

        if (result.ExitCode == 0 && output.Contains(imageName, StringComparison.OrdinalIgnoreCase))
            return true;

        if (result.ExitCode != 0)
            throw new InvalidOperationException(FirstLine(output));

        return false;
    }

    private async Task<bool?> CheckServiceRunningAsync(string hostname, string serviceName, CancellationToken ct)
    {
        var result = await _remoteCommandRunner.RunAsync(
            hostname,
            $"sc.exe query \"{serviceName}\"",
            ct);
        var output = result.Output;

        if (result.ExitCode != 0 || output.Contains("FAILED", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(FirstLine(output));

        return output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Enumerates crash dump zip files under the agent's CrashDump folder that were created within the given window.
    /// Deduplicates the ".zip" / ".high.zip" pair produced for the same crash.
    /// </summary>
    public Task<List<CrashDumpInfo>> GetRecentCrashDumpsAsync(string hostname, TimeSpan window, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var path = $@"\\{hostname}\C$\Skyline DataMiner\Logging\CrashDump";
            var results = new Dictionary<string, CrashDumpInfo>();

            if (!Directory.Exists(path))
                return results.Values.ToList();

            var cutoff = DateTime.Now - window;

            foreach (var file in Directory.EnumerateFiles(path, "*.zip"))
            {
                ct.ThrowIfCancellationRequested();

                var name = Path.GetFileName(file);
                var match = CrashDumpRegex.Match(name);
                if (!match.Success)
                    continue;

                var timestamp = new DateTime(
                    int.Parse(match.Groups["y"].Value),
                    int.Parse(match.Groups["mo"].Value),
                    int.Parse(match.Groups["d"].Value),
                    int.Parse(match.Groups["h"].Value),
                    int.Parse(match.Groups["mi"].Value),
                    int.Parse(match.Groups["s"].Value));

                if (timestamp < cutoff)
                    continue;

                var process = match.Groups["process"].Value;
                var key = $"{process}|{match.Groups["pid"].Value}|{timestamp:O}";
                results[key] = new CrashDumpInfo(process, timestamp);
            }

            // Windows Error Reporting dumps are split per-process into subfolders, e.g.
            // "CrashDump\wer\SLDataMiner\SLDataMiner.exe.20592.dmp". They carry no timestamp
            // in the filename, so the file's last-write time is used instead.
            var werPath = Path.Combine(path, "wer");
            if (Directory.Exists(werPath))
            {
                foreach (var processDir in Directory.EnumerateDirectories(werPath))
                {
                    ct.ThrowIfCancellationRequested();

                    foreach (var file in Directory.EnumerateFiles(processDir, "*.dmp"))
                    {
                        ct.ThrowIfCancellationRequested();

                        var name = Path.GetFileName(file);
                        var match = WerDumpRegex.Match(name);
                        if (!match.Success)
                            continue;

                        var timestamp = File.GetLastWriteTime(file);
                        if (timestamp < cutoff)
                            continue;

                        var process = match.Groups["process"].Value;
                        var key = $"{process}|{match.Groups["pid"].Value}|{timestamp:O}";
                        results[key] = new CrashDumpInfo(process, timestamp);
                    }
                }
            }

            return results.Values.OrderByDescending(c => c.Timestamp).ToList();
        }, ct);
    }

    /// <summary>Calls "https://{hostname}/apigateway/health" and expects the body "Healthy".</summary>
    public Task<WebEndpointHealthStatus> CheckApiGatewayHealthAsync(string hostname, CancellationToken ct)
    {
        return CheckApiGatewayEndpointAsync(
            hostname,
            "Health",
            "/apigateway/health",
            body => string.Equals(body, "Healthy", StringComparison.OrdinalIgnoreCase),
            ct);
    }

    /// <summary>Calls the API Gateway root page and expects a successful HTTP response.</summary>
    public Task<WebEndpointHealthStatus> CheckApiGatewayRootAsync(string hostname, CancellationToken ct)
    {
        return CheckApiGatewayEndpointAsync(hostname, "Root", "/root/", _ => true, ct);
    }

    private static async Task<WebEndpointHealthStatus> CheckApiGatewayEndpointAsync(
        string hostname,
        string displayName,
        string path,
        Func<string, bool> bodyIsHealthy,
        CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            var response = await client.GetAsync($"https://{hostname}{path}", ct);
            var body = (await response.Content.ReadAsStringAsync(ct)).Trim();

            var healthy = response.IsSuccessStatusCode && bodyIsHealthy(body);
            var detail = healthy
                ? null
                : response.IsSuccessStatusCode
                    ? "Unexpected response"
                    : $"HTTP {(int)response.StatusCode}";
            return new WebEndpointHealthStatus(displayName, healthy, detail);
        }
        catch (Exception ex)
        {
            return new WebEndpointHealthStatus(displayName, false, ex.Message);
        }
    }

    private static string FirstLine(string output)
    {
        var line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(line) ? "Unknown error." : line.Trim();
    }
}
