using System.Diagnostics;
using System.IO;
using VMClusterDevTools.Models;

namespace VMClusterDevTools.Services;

public class DeployService
{
    private readonly ClusterConfig _config;
    private readonly Action<string> _log;

    public DeployService(ClusterConfig config, Action<string> log)
    {
        _config = config;
        _log = log;
    }

    // --- Validate ---

    public async Task ValidateAsync(CancellationToken ct = default)
    {
        _log("=== Validating setup ===");

        // Check PsExec
        _log($"Checking PsExec at '{_config.PsExecPath}' ...");
        try
        {
            var (exit, output) = await RunProcessAsync(_config.PsExecPath, "", ct);
            _log(exit == 0 || output.Contains("PsExec", StringComparison.OrdinalIgnoreCase)
                ? "  ✔ PsExec found."
                : $"  ⚠ PsExec returned exit code {exit}.");
        }
        catch (Exception ex)
        {
            _log($"  ✘ PsExec not available: {ex.Message}");
        }

        // Check agent connectivity & write access
        foreach (var agent in _config.Agents.Where(a => a.Enabled))
        {
            _log($"Checking agent '{agent.Hostname}' ...");

            // UNC reachability
            var uncRoot = $@"\\{agent.Hostname}";
            try
            {
                var exists = Directory.Exists(uncRoot);
                _log(exists ? $"  ✔ UNC path {uncRoot} reachable." : $"  ⚠ UNC path {uncRoot} not found (may be OK if no root share).");
            }
            catch (Exception ex)
            {
                _log($"  ✘ Cannot reach {uncRoot}: {ex.Message}");
            }

            // Try write test for each file copy action destination
            foreach (var action in _config.Actions.OfType<FileCopyAction>().Where(a => a.Enabled))
            {
                var dest = action.ResolvedDestination(agent);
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

            // PsExec connectivity
            _log($"  Checking PsExec to {agent.Hostname} ...");
            try
            {
                var (exit, _) = await RunProcessAsync(_config.PsExecPath, $@"\\{agent.Hostname} cmd /c echo OK", ct);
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
        foreach (var action in actions.Where(a => a.Enabled))
        {
            foreach (var agent in agents.Where(a => a.Enabled))
            {
                ct.ThrowIfCancellationRequested();
                _log($"--- [{agent.Hostname}] {action.Name} ---");

                switch (action)
                {
                    case FileCopyAction fca:
                        await ExecuteFileCopyAsync(fca, agent, ct);
                        break;
                    case TerminalCommandAction tca:
                        await ExecuteCommandAsync(tca, agent, ct);
                        break;
                    default:
                        _log($"  Unknown action type: {action.GetType().Name}");
                        break;
                }
            }
        }

        _log("=== All actions completed ===");
    }

    private async Task ExecuteFileCopyAsync(FileCopyAction action, Agent agent, CancellationToken ct)
    {
        var source = action.ResolvedSource(agent);
        var dest = action.ResolvedDestination(agent);

        if (Directory.Exists(source))
        {
            await CopyDirectoryAsync(source, dest, action.MaxRetries, action.RetryDelayMs, ct);
        }
        else if (File.Exists(source))
        {
            Directory.CreateDirectory(dest);
            var destFile = Path.Combine(dest, Path.GetFileName(source));
            await CopyFileWithRetryAsync(source, destFile, action.MaxRetries, action.RetryDelayMs, ct);
        }
        else
        {
            _log($"  ✘ Source not found: {source}");
        }
    }

    private async Task CopyDirectoryAsync(string sourceDir, string destDir, int maxRetries, int retryDelayMs, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            await CopyFileWithRetryAsync(file, destFile, maxRetries, retryDelayMs, ct);
        }

        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var destSubDir = Path.Combine(destDir, Path.GetFileName(dir));
            await CopyDirectoryAsync(dir, destSubDir, maxRetries, retryDelayMs, ct);
        }
    }

    private async Task CopyFileWithRetryAsync(string source, string dest, int maxRetries, int retryDelayMs, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(source, dest, overwrite: true);
                _log($"  Copied: {Path.GetFileName(source)}");
                return;
            }
            catch (IOException ex) when (attempt <= maxRetries)
            {
                _log($"  ⚠ Retry {attempt}/{maxRetries} for {Path.GetFileName(source)}: {ex.Message}");
                await Task.Delay(retryDelayMs, ct);
            }
            catch (UnauthorizedAccessException)
            {
                _log($"  ✘ Access denied (no retry): {Path.GetFileName(source)}");
                throw;
            }
        }
    }

    private async Task ExecuteCommandAsync(TerminalCommandAction action, Agent agent, CancellationToken ct)
    {
        var command = action.ResolvedCommand(agent, _config.PsExecPath);
        _log($"  > {command}");

        // Split into exe + args, handling quoted exe paths
        string exe, args;
        if (command.StartsWith('"'))
        {
            var endQuote = command.IndexOf('"', 1);
            exe = command[1..endQuote];
            args = endQuote + 1 < command.Length ? command[(endQuote + 2)..] : "";
        }
        else
        {
            var parts = command.Split(' ', 2);
            exe = parts[0];
            args = parts.Length > 1 ? parts[1] : "";
        }

        var (exitCode, output) = await RunProcessAsync(exe, args, ct);
        if (!string.IsNullOrWhiteSpace(output))
            _log($"  {output.TrimEnd()}");
        _log($"  Exit code: {exitCode}");
    }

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
