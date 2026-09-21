using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using VMClusterDevTools.Models;

namespace VMClusterDevTools.Services;

public class DeployService
{
    private readonly AppConfig _appConfig;
    private readonly Func<Agent, Action<string>> _logFactory;
    private readonly Action<Agent, int, int>? _setAgentHeader;
    private readonly Action<int, int>? _setProgress;
    private readonly Action<Agent, bool>? _onAgentComplete;
    private readonly string _buildConfiguration;
    private readonly RemoteCommandRunner _remoteCommandRunner;

    public DeployService(
        AppConfig appConfig,
        Func<Agent, Action<string>> logFactory,
        Action<Agent, int, int>? setAgentHeader = null,
        Action<int, int>? setProgress = null,
        Action<Agent, bool>? onAgentComplete = null,
        string buildConfiguration = "Debug")
    {
        _appConfig = appConfig;
        _logFactory = logFactory;
        _setAgentHeader = setAgentHeader;
        _setProgress = setProgress;
        _onAgentComplete = onAgentComplete;
        _buildConfiguration = string.IsNullOrWhiteSpace(buildConfiguration) ? "Debug" : buildConfiguration;
        _remoteCommandRunner = new RemoteCommandRunner(appConfig.PsExecPath, appConfig.UseWinRm);
    }

    // --- Validate ---

    public async Task ValidateAsync(Cluster cluster, CancellationToken ct = default)
    {
        var log = _logFactory(cluster.Agents.FirstOrDefault() ?? new Agent());

        log("=== Validating setup ===");

        log($"Checking PsExec at '{_appConfig.PsExecPath}' ...");
        try
        {
            var (exit, output) = await ProcessRunner.RunAsync(_appConfig.PsExecPath, "", ct);
            log(exit == 0 || output.Contains("PsExec", StringComparison.OrdinalIgnoreCase)
                ? "  ✔ PsExec found."
                : $"  ⚠ PsExec returned exit code {exit}.");
        }
        catch (Exception ex)
        {
            log($"  ✘ PsExec not available: {ex.Message}");
        }

        foreach (var agent in cluster.Agents)
        {
            var agentLog = _logFactory(agent);
            agentLog($"Checking agent '{agent.Hostname}' ...");

            var destPaths = _appConfig.Actions.SelectMany(a => a.Steps)
                .Select<ActionStep, string?>(s => s switch
                {
                    DirectoryCopyStep dcs => dcs.ResolvedDestination(agent, _buildConfiguration),
                    FileListCopyStep flcs => flcs.ResolvedDestination(agent, _buildConfiguration),
                    _ => null,
                })
                .Where(d => d is not null)
                .Distinct()!;

            foreach (var dest in destPaths)
            {
                agentLog($"  Checking write access to '{dest}' ...");
                try
                {
                    Directory.CreateDirectory(dest);
                    var testFile = Path.Combine(dest, ".deploy_test");
                    await File.WriteAllTextAsync(testFile, "test", ct);
                    File.Delete(testFile);
                    agentLog("    ✔ Write OK.");
                }
                catch (Exception ex)
                {
                    agentLog($"    ✘ Write failed: {ex.Message}");
                }
            }

            agentLog($"  Checking remote command execution on {agent.Hostname} ...");
            try
            {
                var result = await _remoteCommandRunner.RunAsync(agent.Hostname, "cmd /c echo OK", ct);
                var transport = result.Transport == RemoteTransport.WinRm ? "WinRM" : "PsExec";
                agentLog(result.ExitCode == 0
                    ? $"    ✔ Remote execution OK via {transport} ({result.Duration.TotalSeconds:F1}s)."
                    : $"    ⚠ Remote execution via {transport} returned exit code {result.ExitCode}.");

                if (result.IsSlowPsExec)
                {
                    agentLog($"    ⚠ PsExec is slow on this agent. Enable the 'Remote Service Management'");
                    agentLog($"      firewall rule group to avoid the Service Control Manager RPC timeout:");
                    agentLog($"      Enable-NetFirewallRule -CimSession {agent.Hostname} -Group \"@FirewallAPI.dll,-29254\"");
                }
            }
            catch (Exception ex)
            {
                agentLog($"    ✘ Remote execution failed: {ex.Message}");
            }
        }

        log("=== Validation complete ===");
    }

    // --- Execute actions ---

    public async Task ExecuteAsync(IEnumerable<DeployAction> actions, IEnumerable<Agent> agents, CancellationToken ct = default)
    {
        var enabledAgents = agents.Where(a => a.Enabled).ToList();
        var enabledActions = actions.Where(a => a.Enabled).ToList();
        var totalActions = enabledActions.Count;

        int totalWork = enabledActions.Sum(a => a.Steps.Count) * enabledAgents.Count;
        int completedWork = 0;
        _setProgress?.Invoke(0, totalWork);

        var agentTasks = enabledAgents.Select(agent => Task.Run(async () =>
        {
            var log = _logFactory(agent);
            bool success = false;
            int totalSteps = enabledActions.Sum(a => a.Steps.Count);
            int agentStepsDone = 0;
            try
            {
                if (enabledActions.Count > 0 && !await CheckAgentReachabilityAsync(agent.Hostname, log, ct))
                    return;

                for (int acti = 0; acti < totalActions; acti++)
                {
                    ct.ThrowIfCancellationRequested();
                    var action = enabledActions[acti];

                    log("");
                    log($"┌─ Action: {action.Name}");
                    var actionSteps = action.Steps.Count;

                    for (int si = 0; si < actionSteps; si++)
                    {
                        var step = action.Steps[si];
                        ct.ThrowIfCancellationRequested();
                        log($"│  ├─ Step [{si + 1}/{actionSteps}]: {step.Name}");

                        switch (step)
                        {
                            case DirectoryCopyStep dcs:
                                await ExecuteDirectoryCopyAsync(dcs, agent, log, ct);
                                break;
                            case FileListCopyStep flcs:
                                await ExecuteFileListCopyAsync(flcs, agent, log, ct);
                                break;
                            case RemoteTerminalCommandStep tcs:
                                await ExecuteCommandAsync(tcs, agent, log, ct);
                                break;
                            default:
                                log($"│  │    ✘ Unknown step type: {step.GetType().Name}");
                                break;
                        }

                        _setProgress?.Invoke(Interlocked.Increment(ref completedWork), totalWork);
                        _setAgentHeader?.Invoke(agent, ++agentStepsDone, totalSteps);
                    }

                    log($"│");
                    log($"└─ Done: {action.Name}");
                }

                log("");
                log($"✔ All actions completed for {agent.Hostname}.");
                success = true;
            }
            catch (OperationCanceledException)
            {
                log("Cancelled.");
                throw;
            }
            catch (Exception ex)
            {
                log($"✘ Error: {ex.Message}");
            }
            finally
            {
                _onAgentComplete?.Invoke(agent, success);
            }
        }, ct)).ToList();

        await Task.WhenAll(agentTasks);
    }

    private static async Task<bool> CheckAgentReachabilityAsync(string hostname, Action<string> log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        log($"Checking reachability of {hostname} ...");

        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(hostname, 1000);
            if (reply.Status == IPStatus.Success)
            {
                log($"  ✔ Agent reachable ({reply.RoundtripTime} ms).");
                return true;
            }

            log($"  ✘ Agent is unreachable ({reply.Status}). Skipping actions.");
            return false;
        }
        catch (PingException ex)
        {
            log($"  ✘ Agent is unreachable: {ex.InnerException?.Message ?? ex.Message}. Skipping actions.");
            return false;
        }
    }

    private async Task ExecuteDirectoryCopyAsync(DirectoryCopyStep step, Agent agent, Action<string> log, CancellationToken ct)
    {
        var source = step.ResolvedSource(agent, _buildConfiguration);
        var dest = step.ResolvedDestination(agent, _buildConfiguration);

        if (Directory.Exists(source))
        {
            await CopyDirectoryAsync(source, dest, step.MaxRetries, step.RetryDelayMs, step.SkipExisting, log, ct);
        }
        else if (File.Exists(source))
        {
            Directory.CreateDirectory(dest);
            var destFile = Path.Combine(dest, Path.GetFileName(source));
            await CopyFileWithRetryAsync(source, destFile, step.MaxRetries, step.RetryDelayMs, step.SkipExisting, log, ct);
        }
        else
        {
            log($"│  │    ✘ Source not found: {source}");
        }
    }

    private async Task ExecuteFileListCopyAsync(FileListCopyStep step, Agent agent, Action<string> log, CancellationToken ct)
    {
        var dest = step.ResolvedDestination(agent, _buildConfiguration);

        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["agent"] = agent.Hostname,
        };

        var files = step.ResolvedFiles(variables, _buildConfiguration, _appConfig.BuildConfigurationReleaseFileNames).ToList();

        var missing = files.Where(f => !File.Exists(f)).ToList();
        if (missing.Count > 0)
        {
            log($"│  │    ✘ Aborting '{step.Name}' — {missing.Count} file(s) not found:");
            foreach (var m in missing)
                log($"│  │      • {m}");
            throw new FileNotFoundException($"Missing {missing.Count} file(s) required by step '{step.Name}'. See log for details.");
        }

        Directory.CreateDirectory(dest);

        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var destFile = Path.Combine(dest, Path.GetFileName(files[i]));
            await CopyFileWithRetryAsync(files[i], destFile, step.MaxRetries, step.RetryDelayMs, step.SkipExisting, log, ct);
        }
    }

    private async Task CopyDirectoryAsync(string sourceDir, string destDir, int maxRetries, int retryDelayMs, bool skipExisting, Action<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            await CopyFileWithRetryAsync(file, destFile, maxRetries, retryDelayMs, skipExisting, log, ct);
        }

        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var destSubDir = Path.Combine(destDir, Path.GetFileName(dir));
            await CopyDirectoryAsync(dir, destSubDir, maxRetries, retryDelayMs, skipExisting, log, ct);
        }
    }

    private static async Task CopyFileWithRetryAsync(string source, string dest, int maxRetries, int retryDelayMs, bool skipExisting, Action<string> log, CancellationToken ct)
    {
        if (skipExisting && File.Exists(dest))
        {
            log($"│  │    → Skipped (exists): {Path.GetFileName(source)}");
            return;
        }

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(source, dest, overwrite: true);
                log($"│  │    ✔ {Path.GetFileName(source)}");
                return;
            }
            catch (IOException ex) when (attempt <= maxRetries)
            {
                log($"│  │    ⚠ Retry {attempt}/{maxRetries} for {Path.GetFileName(source)}: {ex.Message}");
                await Task.Delay(retryDelayMs, ct);
            }
            catch (UnauthorizedAccessException)
            {
                log($"│  │    ✘ Access denied (no retry): {Path.GetFileName(source)}");
                throw;
            }
        }
    }

    private async Task ExecuteCommandAsync(RemoteTerminalCommandStep step, Agent agent, Action<string> log, CancellationToken ct)
    {
        var command = step.ResolvedCommand(agent, _buildConfiguration);
        log($"│  │    Executing remote command: {command}");

        var result = await _remoteCommandRunner.RunAsync(agent.Hostname, command, ct);
        log($"│  │    Transport: {(result.Transport == RemoteTransport.WinRm ? "WinRM" : "PsExec")}");

        if (result.IsSlowPsExec)
        {
            log($"│  │    ⚠ PsExec took {result.Duration.TotalSeconds:F1}s. The Service Control Manager most likely");
            log($"│  │      timed out on RPC over TCP and fell back to named pipes over SMB.");
            log($"│  │      Enable the 'Remote Service Management' firewall rule group on {agent.Hostname}:");
            log($"│  │      Enable-NetFirewallRule -CimSession {agent.Hostname} -Group \"@FirewallAPI.dll,-29254\"");
        }

        if (!string.IsNullOrWhiteSpace(result.Output))
        {
            foreach (var line in result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                log($"│  │    {line}");
        }

        log($"│  │    Exit code: {result.ExitCode}");
    }
}
