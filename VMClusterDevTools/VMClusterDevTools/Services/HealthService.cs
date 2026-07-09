using System.Diagnostics;
using System.IO;
using System.Net.Http;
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

/// <summary>Result of the API Gateway health-endpoint check.</summary>
public record ApiGatewayHealthStatus(bool Healthy, string? Detail);

/// <summary>
/// Performs read-only health checks (running processes/services, recent crash dumps,
/// API Gateway reachability) against a remote DataMiner agent.
/// </summary>
public class HealthService
{
    private static readonly Regex CrashDumpRegex = new(
        @"^(?<process>.+?)#(?<pid>\d+)_(?<y>\d{4})_(?<mo>\d{2})_(?<d>\d{2}) (?<h>\d{2})_(?<mi>\d{2})_(?<s>\d{2})(\.high)?\.zip$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Matches Windows Error Reporting dump files, e.g. "SLDataMiner.exe.20592.dmp".</summary>
    private static readonly Regex WerDumpRegex = new(
        @"^(?<process>.+?)\.exe\.(?<pid>\d+)\.dmp$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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

    private static async Task<bool?> CheckProcessRunningAsync(string hostname, string imageName, CancellationToken ct)
    {
        var (exitCode, output) = await RunProcessAsync(
            "tasklist.exe",
            ["/S", hostname, "/FI", $"IMAGENAME eq {imageName}", "/NH", "/FO", "CSV"],
            ct);

        if (output.Contains("No tasks are running", StringComparison.OrdinalIgnoreCase))
            return false;

        if (exitCode == 0 && output.Contains(imageName, StringComparison.OrdinalIgnoreCase))
            return true;

        // Unreachable host / RPC error / access denied etc.
        if (exitCode != 0)
            throw new InvalidOperationException(FirstLine(output));

        return false;
    }

    private static async Task<bool?> CheckServiceRunningAsync(string hostname, string serviceName, CancellationToken ct)
    {
        var (exitCode, output) = await RunProcessAsync(
            "sc.exe",
            [$@"\\{hostname}", "query", serviceName],
            ct);

        if (exitCode != 0 || output.Contains("FAILED", StringComparison.OrdinalIgnoreCase))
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
    public async Task<ApiGatewayHealthStatus> CheckApiGatewayAsync(string hostname, CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            var response = await client.GetAsync($"https://{hostname}/apigateway/health", ct);
            var body = (await response.Content.ReadAsStringAsync(ct)).Trim();

            var healthy = response.IsSuccessStatusCode && string.Equals(body, "Healthy", StringComparison.OrdinalIgnoreCase);
            return new ApiGatewayHealthStatus(healthy, string.IsNullOrWhiteSpace(body) ? $"HTTP {(int)response.StatusCode}" : body);
        }
        catch (Exception ex)
        {
            return new ApiGatewayHealthStatus(false, ex.Message);
        }
    }

    private static string FirstLine(string output)
    {
        var line = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(line) ? "Unknown error." : line.Trim();
    }

    private static async Task<(int ExitCode, string Output)> RunProcessAsync(string fileName, IEnumerable<string> arguments, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };

        foreach (var arg in arguments)
            process.StartInfo.ArgumentList.Add(arg);

        process.Start();
        var stdout = await process.StandardOutput.ReadToEndAsync(ct);
        var stderr = await process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}";
        return (process.ExitCode, combined);
    }
}
