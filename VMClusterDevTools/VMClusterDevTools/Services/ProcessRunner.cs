using System.Diagnostics;

namespace VMClusterDevTools.Services;

/// <summary>
/// Runs external console tools and captures their combined output.
/// </summary>
public static class ProcessRunner
{
    /// <summary>
    /// Runs <paramref name="fileName"/> with a pre-formatted argument string.
    /// Prefer the <see cref="IEnumerable{T}"/> overload whenever the arguments are known individually,
    /// as it lets the runtime handle quoting.
    /// </summary>
    public static Task<(int ExitCode, string Output)> RunAsync(string fileName, string arguments, CancellationToken ct) =>
        RunAsync(fileName, startInfo => startInfo.Arguments = arguments, ct);

    /// <summary>
    /// Runs <paramref name="fileName"/> with individually quoted arguments.
    /// </summary>
    public static Task<(int ExitCode, string Output)> RunAsync(string fileName, IEnumerable<string> arguments, CancellationToken ct) =>
        RunAsync(fileName, startInfo =>
        {
            foreach (var arg in arguments)
                startInfo.ArgumentList.Add(arg);
        }, ct);

    private static async Task<(int ExitCode, string Output)> RunAsync(string fileName, Action<ProcessStartInfo> configureArguments, CancellationToken ct)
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

        configureArguments(process.StartInfo);

        process.Start();

        // Both pipes must be drained concurrently: a child that fills one buffer while we
        // are blocked reading the other would never be able to exit.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(stdoutTask, stderrTask);
        await process.WaitForExitAsync(ct);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}";
        return (process.ExitCode, combined);
    }
}
