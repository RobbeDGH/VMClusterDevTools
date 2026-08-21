using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VMClusterDevTools.Models;

public class AppConfig
{
    public string PsExecPath { get; set; } = "psexec";

    /// <summary>
    /// Runs remote terminal commands over WinRM, falling back to PsExec per agent when WinRM
    /// cannot be reached. Set to false to always use PsExec.
    /// </summary>
    public bool UseWinRm { get; set; } = true;

    public List<Cluster> Clusters { get; set; } = [];
    public List<DeployAction> Actions { get; set; } = [];

    /// <summary>
    /// Maps a Debug-named native dependency (e.g. "libcurl-d.dll") to its Release-named
    /// equivalent (e.g. "libcurl.dll"), for third-party binaries whose filename differs
    /// per build configuration beyond just the containing folder.
    /// </summary>
    public Dictionary<string, string> BuildConfigurationReleaseFileNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(), new ActionStepConverter() },
        PropertyNameCaseInsensitive = true,
    };

    public static AppConfig Load(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<AppConfig>(json, s_jsonOptions) ?? new AppConfig();
    }

    public void Save(string path)
    {
        var json = JsonSerializer.Serialize(this, s_jsonOptions);
        File.WriteAllText(path, json);
    }
}

public class Cluster
{
    public string Name { get; set; } = "";
    public List<Agent> Agents { get; set; } = [];

    public override string ToString() => Name;
}

public class Agent
{
    public string Hostname { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Enabled { get; set; } = true;
    public override string ToString() => Hostname;
}

// ── Health check models ──

public enum HealthCheckKind
{
    /// <summary>Checked via a remote "tasklist" query for a running image name (e.g. "SLDataMiner.exe").</summary>
    Process,
    /// <summary>Checked via a remote "sc query" for a Windows service name (e.g. "DataMiner Orchestrator").</summary>
    Service,
}

/// <summary>
/// Describes a single process/service the Health tab should check on every agent.
/// </summary>
public class HealthCheckTarget
{
    public string DisplayName { get; init; } = "";
    public HealthCheckKind Kind { get; init; }
    /// <summary>Image name (with .exe) for <see cref="HealthCheckKind.Process"/> or service name for <see cref="HealthCheckKind.Service"/>.</summary>
    public string Target { get; init; } = "";
}

// ── Visual Studio Attach models ──

public enum CodeType
{
    Native,
    ManagedFramework,
    ManagedCore,
}

public static class CodeTypeExtensions
{
    public static string ToDisplayString(this CodeType codeType) => codeType switch
    {
        CodeType.Native => "Native",
        CodeType.ManagedFramework => "Managed (.NET Framework 4.x)",
        CodeType.ManagedCore => "Managed (.NET Core, .NET 5+)",
        _ => codeType.ToString(),
    };
}

public class AttachProcessConfig
{
    public string DisplayName { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public string SolutionName { get; set; } = "";
    public CodeType CodeType { get; set; }
}

/// <summary>
/// A high-level action consisting of an ordered sequence of steps.
/// </summary>
public class DeployAction
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public List<ActionStep> Steps { get; set; } = [];
}

/// <summary>
/// A single step within an action. Polymorphic: DirectoryCopyStep, FileListCopyStep, or RemoteTerminalCommandStep.
/// </summary>
[JsonConverter(typeof(ActionStepConverter))]
public abstract class ActionStep
{
    public string Name { get; set; } = "";
    public string Type => GetType().Name;

    protected static string Resolve(string template, Agent agent, string buildConfiguration)
        => ApplyBuildConfiguration(template.Replace("{agent}", agent.Hostname, StringComparison.OrdinalIgnoreCase), buildConfiguration);

    /// <summary>Replaces the "{configuration}" placeholder with the selected build configuration (e.g. "Debug" or "Release").</summary>
    protected static string ApplyBuildConfiguration(string value, string buildConfiguration)
        => string.IsNullOrEmpty(value) ? value : value.Replace("{configuration}", buildConfiguration, StringComparison.OrdinalIgnoreCase);
}

public class DirectoryCopyStep : ActionStep
{
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
    public int MaxRetries { get; set; } = 5;
    public int RetryDelayMs { get; set; } = 2000;
    /// <summary>When true, files that already exist at the destination are skipped.</summary>
    public bool SkipExisting { get; set; } = false;

    public string ResolvedSource(Agent agent, string buildConfiguration) => Resolve(Source, agent, buildConfiguration);
    public string ResolvedDestination(Agent agent, string buildConfiguration) => Resolve(Destination, agent, buildConfiguration);
}

/// <summary>
/// A terminal command executed remotely on an agent. The stored <see cref="Command"/> is the real
/// command only; it is always run via "psexec \\{agent}" using the configured PsExec path.
/// </summary>
public class RemoteTerminalCommandStep : ActionStep
{
    public string Command { get; set; } = "";

    /// <summary>Resolves the real command, expanding the {agent} placeholder.</summary>
    public string ResolvedCommand(Agent agent, string buildConfiguration) => Resolve(Command, agent, buildConfiguration);
}

/// <summary>
/// Copies a whitelist of files from different source paths to a single destination folder.
/// Each entry in Files is a full or {variable}-resolved source path.
/// </summary>
public class FileListCopyStep : ActionStep
{
    /// <summary>Optional base path prepended to relative entries in Files. Supports {agent} and {variable} placeholders.</summary>
    public string BasePath { get; set; } = "";

    /// <summary>
    /// List of file paths to copy. Can be absolute or relative to BasePath.
    /// Supports placeholders like {server}.
    /// </summary>
    public List<string> Files { get; set; } = [];

    public string Destination { get; set; } = "";
    public int MaxRetries { get; set; } = 5;
    public int RetryDelayMs { get; set; } = 2000;
    public bool SkipExisting { get; set; } = false;

    public string ResolvedDestination(Agent agent, string buildConfiguration) => Resolve(Destination, agent, buildConfiguration);

    public IEnumerable<string> ResolvedFiles(Dictionary<string, string> variables, string buildConfiguration, Dictionary<string, string>? releaseFileNameAliases = null)
    {
        var basePath = ApplyBuildConfiguration(BasePath, buildConfiguration);
        var isRelease = string.Equals(buildConfiguration, "Release", StringComparison.OrdinalIgnoreCase);

        foreach (var file in Files)
        {
            var path = file;
            foreach (var kv in variables)
                path = path.Replace($"{{{kv.Key}}}", kv.Value, StringComparison.OrdinalIgnoreCase);

            path = ApplyBuildConfiguration(path, buildConfiguration);

            var fullPath = Path.IsPathRooted(path) || string.IsNullOrEmpty(basePath)
                ? path
                : Path.Combine(basePath, path);

            if (isRelease && releaseFileNameAliases is { Count: > 0 })
            {
                var fileName = Path.GetFileName(fullPath);
                if (releaseFileNameAliases.TryGetValue(fileName, out var releaseFileName))
                {
                    var directory = Path.GetDirectoryName(fullPath);
                    fullPath = string.IsNullOrEmpty(directory) ? releaseFileName : Path.Combine(directory, releaseFileName);
                }
            }

            yield return fullPath;
        }
    }
}

public class ActionStepConverter : JsonConverter<ActionStep>
{
    public override ActionStep? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        var type = root.GetProperty("Type").GetString();

        var raw = root.GetRawText();
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        return type switch
        {
            nameof(DirectoryCopyStep) => JsonSerializer.Deserialize<DirectoryCopyStep>(raw, opts),
            nameof(RemoteTerminalCommandStep) => JsonSerializer.Deserialize<RemoteTerminalCommandStep>(raw, opts),
            nameof(FileListCopyStep) => JsonSerializer.Deserialize<FileListCopyStep>(raw, opts),
            _ => throw new JsonException($"Unknown step type: {type}"),
        };
    }

    public override void Write(Utf8JsonWriter writer, ActionStep value, JsonSerializerOptions options)
    {
        var opts = new JsonSerializerOptions { WriteIndented = true, PropertyNameCaseInsensitive = true };
        JsonSerializer.Serialize(writer, value, value.GetType(), opts);
    }
}
