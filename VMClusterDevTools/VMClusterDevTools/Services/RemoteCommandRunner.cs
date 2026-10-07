using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace VMClusterDevTools.Services;

public enum RemoteTransport
{
    WinRm,
    PsExec,
}

public record RemoteCommandResult(int ExitCode, string Output, RemoteTransport Transport, TimeSpan Duration)
{
    /// <summary>
    /// A healthy PsExec call completes well under a second. Each Service Control Manager call that
    /// has to time out on RPC over TCP before falling back to the named pipe costs 21 seconds, and
    /// PsExec makes two of them (installing and removing PSEXESVC), so anything past this threshold
    /// means at least one such timeout occurred.
    /// </summary>
    private static readonly TimeSpan s_slowPsExecThreshold = TimeSpan.FromSeconds(10);

    public bool IsSlowPsExec => Transport == RemoteTransport.PsExec && Duration >= s_slowPsExecThreshold;
}

/// <summary>
/// Executes a command on a remote agent, preferring WinRM and falling back to PsExec.
/// </summary>
/// <remarks>
/// WinRM is preferred because it only needs port 5985 and involves no service installation.
/// PsExec installs PSEXESVC through the Service Control Manager, whose client tries RPC over
/// TCP before the named pipe; on agents where the "Remote Service Management" firewall rules
/// are disabled that attempt is silently dropped and costs a full 21 second TCP timeout per
/// SCM call. PsExec remains as a fallback for agents that are not reachable over WinRM,
/// such as machines outside the domain.
/// </remarks>
public class RemoteCommandRunner
{
    private const string TransportFailureMarker = "__WINRM_TRANSPORT_FAILURE__";

    /// <summary>
    /// Remembers agents that already failed to answer over WinRM, so a deploy with many steps
    /// pays the failed connection attempt once instead of once per step.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _winRmUnavailable = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _psExecPath;
    private readonly bool _useWinRm;

    public RemoteCommandRunner(string psExecPath, bool useWinRm = true)
    {
        _psExecPath = psExecPath;
        _useWinRm = useWinRm;
    }

    public async Task<RemoteCommandResult> RunAsync(string hostname, string command, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();

        if (_useWinRm && !_winRmUnavailable.ContainsKey(hostname))
        {
            var (exitCode, output) = await RunViaWinRmAsync(hostname, command, ct);
            if (!output.Contains(TransportFailureMarker, StringComparison.Ordinal))
                return new RemoteCommandResult(exitCode, output, RemoteTransport.WinRm, stopwatch.Elapsed);

            _winRmUnavailable[hostname] = true;
        }

        return await RunViaPsExecAsync(hostname, command, ct);
    }

    public async Task<RemoteCommandResult> RunPowerShellAsync(string hostname, string arguments, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();

        if (_useWinRm && !_winRmUnavailable.ContainsKey(hostname))
        {
            var (exitCode, output) = await RunViaWinRmProcessAsync(hostname, "powershell.exe", arguments, ct);
            if (!output.Contains(TransportFailureMarker, StringComparison.Ordinal))
                return new RemoteCommandResult(exitCode, output, RemoteTransport.WinRm, stopwatch.Elapsed);

            _winRmUnavailable[hostname] = true;
        }

        return await RunViaPsExecAsync(hostname, $"powershell.exe {arguments}", ct);
    }

    public async Task<RemoteCommandResult> RunViaPsExecAsync(string hostname, string command, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var (psExecExit, psExecOutput) = await ProcessRunner.RunAsync(_psExecPath, $@"\\{hostname} {command}", ct);
        return new RemoteCommandResult(psExecExit, StripPsExecBanner(psExecOutput), RemoteTransport.PsExec, stopwatch.Elapsed);
    }

    private static Task<(int ExitCode, string Output)> RunViaWinRmAsync(string hostname, string command, CancellationToken ct)
        => RunViaWinRmProcessAsync(hostname, "cmd.exe", $"/d /s /c \"{command}\"", ct);

    private static async Task<(int ExitCode, string Output)> RunViaWinRmProcessAsync(
        string hostname,
        string executable,
        string arguments,
        CancellationToken ct)
    {
        var script = BuildWinRmScript(hostname, executable, arguments);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

        // Only stdout is used: powershell.exe serializes its error stream as CLIXML when redirected,
        // and the script already reports remote failures on stdout.
        var (exitCode, stdout, _) = await ProcessRunner.RunRawAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
            ct);
        return (exitCode, stdout);
    }

    /// <summary>
    /// Builds the local PowerShell script that starts an executable on the agent.
    /// The script is handed to powershell.exe base64 encoded, so neither the hostname nor the
    /// command needs to survive command line quoting.
    /// </summary>
    /// <remarks>
    /// The agent side starts the process through ProcessStartInfo rather than PowerShell's native
    /// command invocation, because the latter re-quotes the command line and corrupts commands that
    /// contain spaces or quoted paths.
    /// </remarks>
    private static string BuildWinRmScript(string hostname, string executable, string arguments) =>
        $$"""
        $ErrorActionPreference = 'Stop'
        $sessionOption = New-PSSessionOption -OpenTimeout 20000 -OperationTimeout 0 -CancelTimeout 10000
        try {
            $result = Invoke-Command -ComputerName '{{EscapeSingleQuotes(hostname)}}' -SessionOption $sessionOption -ScriptBlock {
                param($remoteExecutable, $remoteArguments)
                $ErrorActionPreference = 'Continue'
                $startInfo = New-Object System.Diagnostics.ProcessStartInfo
                $startInfo.FileName = $remoteExecutable
                $startInfo.Arguments = $remoteArguments
                $startInfo.RedirectStandardOutput = $true
                $startInfo.RedirectStandardError = $true
                $startInfo.UseShellExecute = $false
                $startInfo.CreateNoWindow = $true
                $process = [System.Diagnostics.Process]::Start($startInfo)
                $stdoutTask = $process.StandardOutput.ReadToEndAsync()
                $stderrTask = $process.StandardError.ReadToEndAsync()
                $process.WaitForExit()
                [pscustomobject]@{ Output = $stdoutTask.Result + $stderrTask.Result; ExitCode = $process.ExitCode }
            } -ArgumentList '{{EscapeSingleQuotes(executable)}}', '{{EscapeSingleQuotes(arguments)}}'
        }
        catch [System.Management.Automation.Remoting.PSRemotingTransportException] {
            Write-Output '{{TransportFailureMarker}}'
            Write-Output $_.Exception.Message
            exit 1
        }
        catch {
            Write-Output $_.Exception.Message
            exit 1
        }
        if ($null -ne $result.Output) { Write-Output $result.Output.TrimEnd() }
        if ($null -eq $result.ExitCode) { exit 0 }
        exit $result.ExitCode
        """;

    private static string EscapeSingleQuotes(string value) => value.Replace("'", "''");

    private static string StripPsExecBanner(string output)
    {
        var lines = output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !IsPsExecBannerLine(line));
        return string.Join(Environment.NewLine, lines);
    }

    private static bool IsPsExecBannerLine(string line) =>
        line.StartsWith("PsExec v", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Copyright (C)", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Sysinternals -", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Starting PSEXESVC service on", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Copying authentication key to", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Connecting to", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Connecting with PsExec service on", StringComparison.OrdinalIgnoreCase);
}
