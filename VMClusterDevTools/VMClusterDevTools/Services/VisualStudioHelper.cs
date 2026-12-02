using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using EnvDTE;
using EnvDTE80;
using VMClusterDevTools.Models;
using Thread = System.Threading.Thread;

namespace VMClusterDevTools.Services;

public sealed record AttachAvailability(bool CanAttach, string Reason);

public record DebugAttachmentInfo(
    int VisualStudioProcessId,
    string SolutionPath,
    string Hostname,
    string ProcessName,
    int ProcessId,
    string TransportQualifier)
{
    public string SolutionFileName => string.IsNullOrWhiteSpace(SolutionPath) ? "No solution" : Path.GetFileName(SolutionPath);

    public string ProcessFileName => string.IsNullOrWhiteSpace(ProcessName) ? "Unknown process" : Path.GetFileName(ProcessName);
}

public static class VisualStudioHelper
{
    private const string DteVersionPrefix = "!VisualStudio.DTE.";
    private const int DefaultRemoteDebugPort = 4026;

    /// <summary>
    /// Reports availability and the reason when attaching is unavailable:
    ///   1. Exactly one VS instance has the given solution open.
    ///   2. The target process is running on the remote agent.
    /// </summary>
    public static AttachAvailability GetAttachAvailability(string agentHostname, AttachProcessConfig process)
    {
        try
        {
            var instances = GetRunningInstances();
            if (instances.Count == 0)
                return new(false, "No running Visual Studio instance was found.");

            var matching = instances
                .Where(i => !string.IsNullOrEmpty(i.Solution)
                            && i.Solution.Contains(process.SolutionName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matching.Count == 0)
                return new(false, $"Solution '{process.SolutionName}' is not open in Visual Studio.");

            if (matching.Count > 1)
                return new(false, $"Multiple Visual Studio instances have '{process.SolutionName}' open. Keep only one matching instance open.");

            var debugger = (Debugger2)matching[0].Dte.Debugger;
            var transport = debugger.Transports.Item("Default");
            var qualifier = $"{agentHostname}:{DefaultRemoteDebugPort}";
            var processes = debugger.GetProcesses(transport, qualifier);

            return FindProcess(processes, process.ProcessName) is not null
                ? new(true, "")
                : new(false, $"Process '{process.ProcessName}' was not found on '{qualifier}'. Make sure it is running.");
        }
        catch (Exception ex)
        {
            return new(false, $"Could not check attach availability on '{agentHostname}'. Check Visual Studio and the remote debugger. {ex.Message}");
        }
    }

    /// <summary>
    /// Attaches the best-matching running Visual Studio instance to a remote process.
    /// </summary>
    public static void AttachToRemoteProcess(
        string agentHostname,
        AttachProcessConfig process,
        Action<string>? log = null)
    {
        var qualifier = $"{agentHostname}:{DefaultRemoteDebugPort}";
        var engineName = process.CodeType.ToDisplayString();

        log?.Invoke($"Looking for Visual Studio instance with '{process.SolutionName}'...");
        var dte = FindVisualStudioInstance(process.SolutionName, log);

        var debugger = (Debugger2)dte.Debugger;
        var transport = debugger.Transports.Item("Default");
        var engine = transport.Engines.Item(engineName);

        log?.Invoke($"Querying processes on '{qualifier}'...");
        var processes = debugger.GetProcesses(transport, qualifier);

        Process2? target = FindProcess(processes, process.ProcessName);

        if (target is null)
            throw new InvalidOperationException(
                $"Process '{process.ProcessName}' was not found on '{qualifier}'.");

        log?.Invoke($"Attaching to '{target.Name}' (PID {target.ProcessID}) using '{engineName}'...");
        target.Attach2(new Engine[] { engine });

        log?.Invoke($"Successfully attached to {process.DisplayName} on {agentHostname}.");
    }

    /// <summary>Gets configured processes currently debugged by every running Visual Studio instance.</summary>
    public static IReadOnlyList<DebugAttachmentInfo> GetAttachedProcesses(IReadOnlyCollection<string> processNames)
    {
        ArgumentNullException.ThrowIfNull(processNames);
        var attachments = new List<DebugAttachmentInfo>();

        foreach (var instance in GetRunningInstances())
        {
            var debugger = (Debugger2)instance.Dte.Debugger;
            foreach (Process process in debugger.DebuggedProcesses)
            {
                if (!processNames.Any(processName => MatchesProcessName(process.Name, processName)))
                    continue;

                var process2 = process as Process2;
                if (process2 is not null && !process2.IsBeingDebugged)
                    continue;

                var qualifier = process2?.TransportQualifier ?? string.Empty;
                attachments.Add(new DebugAttachmentInfo(
                    instance.Pid,
                    instance.Solution,
                    ExtractHostname(qualifier),
                    process.Name,
                    process.ProcessID,
                    qualifier));
            }
        }

        return attachments;
    }

    /// <summary>Detaches the matching process from the Visual Studio debugger that owns it.</summary>
    public static void DetachProcess(DebugAttachmentInfo attachment)
    {
        var instance = GetRunningInstances()
            .FirstOrDefault(instance => instance.Pid == attachment.VisualStudioProcessId);

        if (instance.Dte is null)
        {
            throw new InvalidOperationException(
                $"Visual Studio process {attachment.VisualStudioProcessId} is no longer running.");
        }

        var debugger = (Debugger2)instance.Dte.Debugger;
        foreach (Process process in debugger.DebuggedProcesses)
        {
            var qualifier = process is Process2 process2 ? process2.TransportQualifier : string.Empty;
            if (process.ProcessID != attachment.ProcessId
                || !string.Equals(process.Name, attachment.ProcessName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(qualifier, attachment.TransportQualifier, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            process.Detach();
            return;
        }

        throw new InvalidOperationException(
            $"Process '{attachment.ProcessName}' (PID {attachment.ProcessId}) is no longer attached.");
    }

    /// <summary>
    /// Enumerates all running Visual Studio instances from the ROT.
    /// </summary>
    private static List<(DTE2 Dte, int Pid, string Solution)> GetRunningInstances()
    {
        int hr = GetRunningObjectTable(0, out var rot);
        if (hr != 0)
            throw new COMException("Could not get the Running Object Table.", hr);

        rot.EnumRunning(out var enumMoniker);
        enumMoniker.Reset();

        CreateBindCtx(0, out var bindCtx);
        var monikers = new IMoniker[1];
        var instances = new List<(DTE2 Dte, int Pid, string Solution)>();

        while (enumMoniker.Next(1, monikers, IntPtr.Zero) == 0)
        {
            monikers[0].GetDisplayName(bindCtx, null, out string displayName);

            if (!displayName.StartsWith(DteVersionPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            rot.GetObject(monikers[0], out object comObject);
            if (comObject is not DTE2 dte)
                continue;

            instances.Add((dte, ParsePid(displayName), GetSolution(dte)));
        }

        return instances;
    }

    /// <summary>
    /// Finds a running Visual Studio instance, preferring one with the given solution open.
    /// </summary>
    private static DTE2 FindVisualStudioInstance(string solutionName, Action<string>? log)
    {
        var instances = GetRunningInstances();

        if (instances.Count == 0)
            throw new InvalidOperationException(
                "No running Visual Studio instance was found.");

        if (instances.Count == 1)
        {
            log?.Invoke($"Using Visual Studio (PID {instances[0].Pid}) – {instances[0].Solution}");
            return instances[0].Dte;
        }

        // Multiple instances — prefer the one with the matching solution.
        var preferred = instances
            .Where(i => !string.IsNullOrEmpty(i.Solution))
            .FirstOrDefault(i => i.Solution.Contains(solutionName, StringComparison.OrdinalIgnoreCase));

        if (preferred.Dte is not null)
        {
            log?.Invoke($"Selected VS instance with '{solutionName}' solution (PID {preferred.Pid}).");
            return preferred.Dte;
        }

        // No VS instance has the matching solution open — fail explicitly.
        throw new InvalidOperationException(
            $"No running Visual Studio instance has '{solutionName}' open.");
    }

    private static Process2? FindProcess(Processes processes, string processName)
    {
        foreach (Process2 p in processes)
        {
            if (MatchesProcessName(p.Name, processName))
            {
                return p;
            }
        }

        return null;
    }

    private static bool MatchesProcessName(string candidate, string processName)
    {
        return string.Equals(candidate, processName, StringComparison.OrdinalIgnoreCase)
               || candidate.Contains(processName, StringComparison.OrdinalIgnoreCase);
    }

    private static int ParsePid(string displayName)
    {
        int idx = displayName.LastIndexOf(':');
        return idx >= 0 && int.TryParse(displayName[(idx + 1)..], out int pid) ? pid : -1;
    }

    private static string ExtractHostname(string transportQualifier)
    {
        if (string.IsNullOrWhiteSpace(transportQualifier))
            return "Local";

        var separatorIndex = transportQualifier.LastIndexOf(':');
        return separatorIndex > 0 && int.TryParse(transportQualifier[(separatorIndex + 1)..], out _)
            ? transportQualifier[..separatorIndex]
            : transportQualifier;
    }

    private static string GetSolution(DTE2 dte)
    {
        const int maxRetries = 3;
        const int callRejected = unchecked((int)0x80010001);
        const int retryLater = unchecked((int)0x8001010A);

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return dte.Solution?.FullName ?? string.Empty;
            }
            catch (COMException ex) when (attempt < maxRetries &&
                                         (ex.HResult == callRejected || ex.HResult == retryLater))
            {

                // Visual Studio can reject automation calls while processing debugger operations
                Thread.Sleep(100);
            }
        }
    }

    [DllImport("ole32.dll")]
    private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable prot);

    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(int reserved, out IBindCtx ppbc);
}
