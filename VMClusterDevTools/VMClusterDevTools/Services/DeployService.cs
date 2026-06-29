using System.Diagnostics;
using System.IO;
using VMClusterDevTools.Models;

namespace VMClusterDevTools.Services;

public class DeployService
{
    private readonly AppConfig _appConfig;
    private readonly Action<string> _log;
    private readonly Action<string, string>? _setStatus;

    private readonly Action<int, int>? _setProgress;

    public DeployService(AppConfig appConfig, Action<string> log, Action<string, string>? setStatus = null, Action<int, int>? setProgress = null)
    {
        _appConfig = appConfig;
        _log = log;
        _setStatus = setStatus;
        _setProgress = setProgress;
    }

    // --- Validate ---

    public async Task ValidateAsync(Cluster cluster, CancellationToken ct = default)
    {
        _log("=== Validating setup ===");

        _log($"Checking PsExec at '{_appConfig.PsExecPath}' ...");
        try
        {
            var (exit, output) = await RunProcessAsync(_appConfig.PsExecPath, "", ct);
            _log(exit == 0 || output.Contains("PsExec", StringComparison.OrdinalIgnoreCase)
                ? "  ✔ PsExec found."
                : $"  ⚠ PsExec returned exit code {exit}.");
        }
        catch (Exception ex)
        {
            _log($"  ✘ PsExec not available: {ex.Message}");
        }

        foreach (var agent in cluster.Agents)
        {
            _log($"Checking agent '{agent.Hostname}' ...");

            // Check write access for file copy steps across all actions
            var destPaths = _appConfig.Actions.SelectMany(a => a.Steps)
                .Select<ActionStep, string?>(s => s switch
                {
                    DirectoryCopyStep dcs => dcs.ResolvedDestination(agent),
                    FileListCopyStep flcs => flcs.ResolvedDestination(agent),
                    _ => null,
                })
                .Where(d => d is not null)
                .Distinct()!;

            foreach (var dest in destPaths)
            {
                _log($"  Checking write access to '{dest}' ...");
                try
                {
                    Directory.CreateDirectory(dest);
                    var testFile = Path.Combine(dest, ".deploy_test");
                    await File.WriteAllTextAsync(testFile, "test", ct);
                    File.Delete(testFile);
                    _log("    ✔ Write OK.");
                }
                catch (Exception ex)
                {
                    _log($"    ✘ Write failed: {ex.Message}");
                }
            }

            _log($"  Checking PsExec to {agent.Hostname} ...");
            try
            {
                var (exit, _) = await RunProcessAsync(_appConfig.PsExecPath, $@"\\{agent.Hostname} cmd /c echo OK", ct);
                _log(exit == 0 ? "    ✔ PsExec OK." : $"    ⚠ PsExec exit code {exit}.");
            }
            catch (Exception ex)
            {
                _log($"    ✘ PsExec failed: {ex.Message}");
            }
        }

        _log("=== Validation complete ===");
    }

    // --- Execute actions ---

    public async Task ExecuteAsync(IEnumerable<DeployAction> actions, IEnumerable<Agent> agents, CancellationToken ct = default)
    {
        var enabledAgents = agents.Where(a => a.Enabled).ToList();
        var totalAgents = enabledAgents.Count;
        var enabledActions = actions.Where(a => a.Enabled).ToList();
        var totalActions = enabledActions.Count;

        int totalWork = enabledActions.Sum(a => a.Steps.Count) * totalAgents;
        int completedWork = 0;
        _setProgress?.Invoke(0, totalWork);

        for (int acti = 0; acti < totalActions; acti++)
        {
            var action = enabledActions[acti];
            _log("");
            _log($"┌─ Action: {action.Name}");
            var totalSteps = action.Steps.Count;

            for (int ai = 0; ai < totalAgents; ai++)
            {
                var agent = enabledAgents[ai];
                _log($"│");
                _log($"│  Agent [{ai + 1}/{totalAgents}]: {agent.Hostname}");

                for (int si = 0; si < totalSteps; si++)
                {
                    var step = action.Steps[si];
                    ct.ThrowIfCancellationRequested();
                    _setStatus?.Invoke(
                        $"Action {acti + 1}/{totalActions}: {action.Name}  │  Agent {ai + 1}/{totalAgents}: {agent.Hostname}  │  Step {si + 1}/{totalSteps}: {step.Name}",
                        "SubtextBrush");
                    _log($"│  ├─ Step [{si + 1}/{totalSteps}]: {step.Name}");

                    switch (step)
                    {
                        case DirectoryCopyStep dcs:
                            await ExecuteDirectoryCopyAsync(dcs, agent, ct);
                            break;
                        case FileListCopyStep flcs:
                            await ExecuteFileListCopyAsync(flcs, agent, ct);
                            break;
                        case RemoteTerminalCommandStep tcs:
                            await ExecuteCommandAsync(tcs, agent, ct);
                            break;
                        default:
                            _log($"│  │    ✘ Unknown step type: {step.GetType().Name}");
                            break;
                    }

                    _setProgress?.Invoke(++completedWork, totalWork);
                }
            }

            _log($"│");
            _log($"└─ Done: {action.Name}");
        }

        _log("");
        _log("✔ All actions completed.");
    }

    private async Task ExecuteDirectoryCopyAsync(DirectoryCopyStep step, Agent agent, CancellationToken ct)
    {
        var source = step.ResolvedSource(agent);
        var dest = step.ResolvedDestination(agent);

        if (Directory.Exists(source))
        {
            await CopyDirectoryAsync(source, dest, step.MaxRetries, step.RetryDelayMs, step.SkipExisting, ct);
        }
        else if (File.Exists(source))
        {
            Directory.CreateDirectory(dest);
            var destFile = Path.Combine(dest, Path.GetFileName(source));
            await CopyFileWithRetryAsync(source, destFile, step.MaxRetries, step.RetryDelayMs, step.SkipExisting, ct);
        }
        else
        {
            _log($"│  │    ✘ Source not found: {source}");
        }
    }

    private async Task ExecuteFileListCopyAsync(FileListCopyStep step, Agent agent, CancellationToken ct)
    {
        var dest = step.ResolvedDestination(agent);

        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["agent"] = agent.Hostname,
        };

        var files = step.ResolvedFiles(variables).ToList();

        // Pre-validate all files exist before touching the destination
        var missing = files.Where(f => !File.Exists(f)).ToList();
        if (missing.Count > 0)
        {
            _log($"│  │    ✘ Aborting '{step.Name}' — {missing.Count} file(s) not found:");
            foreach (var m in missing)
                _log($"│  │      • {m}");
            throw new FileNotFoundException($"Missing {missing.Count} file(s) required by step '{step.Name}'. See log for details.");
        }

        Directory.CreateDirectory(dest);

        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var destFile = Path.Combine(dest, Path.GetFileName(files[i]));
            await CopyFileWithRetryAsync(files[i], destFile, step.MaxRetries, step.RetryDelayMs, step.SkipExisting, ct);
        }
    }

    private async Task CopyDirectoryAsync(string sourceDir, string destDir, int maxRetries, int retryDelayMs, bool skipExisting, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            await CopyFileWithRetryAsync(file, destFile, maxRetries, retryDelayMs, skipExisting, ct);
        }

        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var destSubDir = Path.Combine(destDir, Path.GetFileName(dir));
            await CopyDirectoryAsync(dir, destSubDir, maxRetries, retryDelayMs, skipExisting, ct);
        }
    }

    private async Task CopyFileWithRetryAsync(string source, string dest, int maxRetries, int retryDelayMs, bool skipExisting, CancellationToken ct)
    {
        if (skipExisting && File.Exists(dest))
        {
            _log($"│  │    → Skipped (exists): {Path.GetFileName(source)}");
            return;
        }

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(source, dest, overwrite: true);
                _log($"│  │    ✔ {Path.GetFileName(source)}");
                return;
            }
            catch (IOException ex) when (attempt <= maxRetries)
            {
                _log($"│  │    ⚠ Retry {attempt}/{maxRetries} for {Path.GetFileName(source)}: {ex.Message}");
                await Task.Delay(retryDelayMs, ct);
            }
            catch (UnauthorizedAccessException)
            {
                _log($"│  │    ✘ Access denied (no retry): {Path.GetFileName(source)}");
                throw;
            }
        }
    }

    private async Task ExecuteCommandAsync(RemoteTerminalCommandStep step, Agent agent, CancellationToken ct)
    {
        var command = step.ResolvedCommand(agent);

        // Every command runs remotely via: psexec \\{agent} <command>
        var exe = _appConfig.PsExecPath;
        var args = $"\\\\{agent.Hostname} {command}";
        _log($"│  │    Executing remote command: {command}");

        var (exitCode, output) = await RunProcessAsync(exe, args, ct);
        if (!string.IsNullOrWhiteSpace(output))
        {
            foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (IsPsExecBannerLine(line)) continue;
                _log($"│  │    {line}");
            }
        }
        _log($"│  │    Exit code: {exitCode}");
    }

    private static bool IsPsExecBannerLine(string line) =>
        line.StartsWith("PsExec v", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Copyright (C)", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Sysinternals -", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Starting PSEXESVC service on", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Copying authentication key to", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Connecting to", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Connecting with PsExec service on", StringComparison.OrdinalIgnoreCase);

    private static async Task<(int ExitCode, string Output)> RunProcessAsync(string fileName, string arguments, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };

        process.Start();
        var stdout = await process.StandardOutput.ReadToEndAsync(ct);
        var stderr = await process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}";
        return (process.ExitCode, combined);
    }
}
