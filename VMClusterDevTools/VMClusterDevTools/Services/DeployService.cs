using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using VMClusterDevTools.Models;

namespace VMClusterDevTools.Services;

public sealed record AgentSetupValidationResult(
    string AgentName,
    bool IsAdminShareAccessible,
    string AdminShareMessage,
    bool IsRemoteCommandSuccessful,
    RemoteTransport? RemoteTransport,
    string RemoteCommandMessage,
    bool IsSlowPsExec);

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
            var result = await ValidateAgentSetupAsync(agent, ct);
            LogValidationResult(_logFactory(agent), result);
        }

        log("=== Validation complete ===");
    }

    public async Task ValidateClusterSetupAsync(
        Cluster cluster,
        Action<AgentSetupValidationResult> onAgentValidated,
        CancellationToken ct = default)
    {
        var validationTasks = cluster.Agents.Select(agent => Task.Run(async () =>
        {
            var result = await ValidateAgentSetupAsync(agent, ct);
            onAgentValidated(result);
        }, ct));
        await Task.WhenAll(validationTasks);
    }

    private async Task<AgentSetupValidationResult> ValidateAgentSetupAsync(Agent agent, CancellationToken ct)
    {
        var adminShare = $@"\\{agent.Hostname}\c$";
        var isAdminShareAccessible = false;
        var adminShareMessage = "";
        try
        {
            if (!Directory.Exists(adminShare))
                throw new DirectoryNotFoundException($"The administrative share '{adminShare}' is unavailable.");

            _ = Directory.EnumerateFileSystemEntries(adminShare).Take(1).ToArray();
            isAdminShareAccessible = true;
            adminShareMessage = "C$ is accessible.";
        }
        catch (Exception ex)
        {
            adminShareMessage = ex.Message;
        }

        try
        {
            var result = await _remoteCommandRunner.RunAsync(agent.Hostname, "cmd /c echo OK", ct);
            var transport = result.Transport == RemoteTransport.WinRm ? "WinRM" : "PsExec";
            var isRemoteCommandSuccessful = result.ExitCode == 0;
            var remoteCommandMessage = isRemoteCommandSuccessful
                ? $"Remote command completed via {transport} in {result.Duration.TotalSeconds:F1}s."
                : $"Remote command via {transport} returned exit code {result.ExitCode}.";
            return new AgentSetupValidationResult(
                agent.Hostname,
                isAdminShareAccessible,
                adminShareMessage,
                isRemoteCommandSuccessful,
                result.Transport,
                remoteCommandMessage,
                result.IsSlowPsExec);
        }
        catch (Exception ex)
        {
            return new AgentSetupValidationResult(
                agent.Hostname,
                isAdminShareAccessible,
                adminShareMessage,
                false,
                null,
                ex.Message,
                false);
        }
    }

    private static void LogValidationResult(Action<string> log, AgentSetupValidationResult result)
    {
        log($"Checking agent '{result.AgentName}' ...");
        log(result.IsAdminShareAccessible
            ? "  ✔ C$ is accessible."
            : $"  ✘ C$ access failed: {result.AdminShareMessage}");

        var transport = result.RemoteTransport == RemoteTransport.WinRm ? "WinRM" : "PsExec";
        log(result.IsRemoteCommandSuccessful
            ? $"  ✔ {result.RemoteCommandMessage}"
            : $"  ✘ Remote execution{(result.RemoteTransport is null ? "" : $" via {transport}")} failed: {result.RemoteCommandMessage}");

        if (result.IsSlowPsExec)
        {
            log("  ⚠ PsExec is slow on this agent. Enable the 'Remote Service Management'");
            log("    firewall rule group to avoid the Service Control Manager RPC timeout:");
            log($"    Enable-NetFirewallRule -CimSession {result.AgentName} -Group \"@FirewallAPI.dll,-29254\"");
        }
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
