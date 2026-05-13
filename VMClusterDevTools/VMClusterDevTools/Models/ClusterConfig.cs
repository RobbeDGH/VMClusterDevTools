using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VMClusterDevTools.Models;

public class AppConfig
{
    public List<ClusterConfig> Clusters { get; set; } = [];

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(), new DeployActionConverter() },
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

public class ClusterConfig
{
    public string Name { get; set; } = "";
    public List<Agent> Agents { get; set; } = [];
    public List<DeployAction> Actions { get; set; } = [];
    public string PsExecPath { get; set; } = "psexec";

    public override string ToString() => Name;
}

public class Agent
{
    public string Hostname { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

[JsonConverter(typeof(DeployActionConverter))]
public abstract class DeployAction
{
    public string Name { get; set; } = "";
    public string Type => GetType().Name;
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Replace {agent} placeholder with the actual hostname.
    /// </summary>
    protected static string Resolve(string template, Agent agent, string? psExecPath = null)
    {
        var result = template.Replace("{agent}", agent.Hostname, StringComparison.OrdinalIgnoreCase);
        if (psExecPath is not null)
            result = result.Replace("{psexec}", psExecPath, StringComparison.OrdinalIgnoreCase);
        return result;
    }
}

public class FileCopyAction : DeployAction
{
    /// <summary>Source folder or file path (local).</summary>
    public string Source { get; set; } = "";

    /// <summary>Destination path template. Use {agent} for the hostname, e.g. \\{agent}\share\folder</summary>
    public string Destination { get; set; } = "";

    /// <summary>Max retries on transient errors (file in use).</summary>
    public int MaxRetries { get; set; } = 5;

    /// <summary>Delay between retries in milliseconds.</summary>
    public int RetryDelayMs { get; set; } = 2000;

    public string ResolvedSource(Agent agent) => Resolve(Source, agent);
    public string ResolvedDestination(Agent agent) => Resolve(Destination, agent);
}

public class TerminalCommandAction : DeployAction
{
    /// <summary>Command template. Use {agent} for the hostname, {psexec} for the PsExec path.</summary>
    public string Command { get; set; } = "";

    public string ResolvedCommand(Agent agent, string? psExecPath = null) => Resolve(Command, agent, psExecPath);
}

/// <summary>
/// Polymorphic JSON converter for DeployAction.
/// </summary>
public class DeployActionConverter : JsonConverter<DeployAction>
{
    public override DeployAction? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        var type = root.GetProperty("Type").GetString();

        var raw = root.GetRawText();
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        return type switch
        {
            nameof(FileCopyAction) => JsonSerializer.Deserialize<FileCopyAction>(raw, opts),
            nameof(TerminalCommandAction) => JsonSerializer.Deserialize<TerminalCommandAction>(raw, opts),
            _ => throw new JsonException($"Unknown action type: {type}"),
        };
    }

    public override void Write(Utf8JsonWriter writer, DeployAction value, JsonSerializerOptions options)
    {
        var opts = new JsonSerializerOptions { WriteIndented = true, PropertyNameCaseInsensitive = true };
        JsonSerializer.Serialize(writer, value, value.GetType(), opts);
    }
}
