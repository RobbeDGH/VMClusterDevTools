using System.Collections.Concurrent;
using System.IO;
using VMClusterDevTools.Models;

namespace VMClusterDevTools.Services;

public sealed class DeployCliRunner
{
    private readonly TextWriter _output;

    public DeployCliRunner(TextWriter output)
    {
        _output = output;
    }

    public async Task<int> RunAsync(string[] args, string defaultConfigPath, CancellationToken ct)
    {
        var options = CliOptions.Parse(args, defaultConfigPath);
        if (options.ShowHelp)
        {
            PrintHelp();
            return 0;
        }

        var config = AppConfig.Load(options.ConfigPath);
        var cluster = config.Clusters.FirstOrDefault(c => string.Equals(c.Name, options.Cluster, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Cluster '{options.Cluster}' was not found.");

        var selectedAgents = SelectAgents(cluster, options.Agents);

        if (options.Mode == CliMode.Execute)
            EnableActions(config.Actions, options.Actions);

        var logger = CreateLogger();

        _output.WriteLine($"Cluster: {cluster.Name}");
        _output.WriteLine($"Agents: {string.Join(", ", selectedAgents.Select(a => a.Hostname))}");
        if (options.Mode == CliMode.Execute)
        {
            _output.WriteLine($"Build configuration: {options.BuildConfiguration}");
            _output.WriteLine($"Actions: {string.Join(", ", config.Actions.Where(a => a.Enabled).Select(a => a.Name))}");
        }

        if (options.Mode == CliMode.Validate)
        {
            var selectedCluster = new Cluster
            {
                Name = cluster.Name,
                Agents = selectedAgents,
            };

            var service = new DeployService(config, logger);
            await service.ValidateAsync(selectedCluster, ct);
            return 0;
        }

        var agentSuccess = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var executeService = new DeployService(
            config,
            logger,
            onAgentComplete: (agent, success) => agentSuccess[agent.Hostname] = success,
            buildConfiguration: options.BuildConfiguration);

        await executeService.ExecuteAsync(config.Actions, selectedAgents, ct);
        var success = selectedAgents.All(a => agentSuccess.TryGetValue(a.Hostname, out var ok) && ok);
        return success ? 0 : 1;
    }

    private Func<Agent, Action<string>> CreateLogger()
    {
        return agent => message => _output.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{agent.Hostname}] {message}");
    }

    private static List<Agent> SelectAgents(Cluster cluster, IReadOnlyList<string> requestedAgents)
    {
        if (requestedAgents.Count == 0)
        {
            return cluster.Agents.Select(a => new Agent
            {
                Hostname = a.Hostname,
                Enabled = true,
            }).ToList();
        }

        var requested = requestedAgents.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = cluster.Agents
            .Where(a => requested.Contains(a.Hostname))
            .Select(a => new Agent
            {
                Hostname = a.Hostname,
                Enabled = true,
            })
            .ToList();

        var missing = requested.Where(name => selected.All(a => !string.Equals(a.Hostname, name, StringComparison.OrdinalIgnoreCase))).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"Unknown agent(s) for cluster '{cluster.Name}': {string.Join(", ", missing)}.");

        return selected;
    }

    private static void EnableActions(List<DeployAction> actions, IReadOnlyList<string> requestedActions)
    {
        HashSet<string>? selected = null;
        if (requestedActions.Count > 0)
            selected = requestedActions.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var action in actions)
            action.Enabled = selected is null || selected.Contains(action.Name);

        if (selected is null) return;

        var available = actions.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = selected.Where(name => !available.Contains(name)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"Unknown action(s): {string.Join(", ", missing)}.");
    }

    private void PrintHelp()
    {
        _output.WriteLine("VMClusterDevTools CLI deploy mode");
        _output.WriteLine("");
        _output.WriteLine("Usage:");
        _output.WriteLine("  VMClusterDevTools.exe --deploy --cluster <name> [--actions <a,b,c>] [--agents <x,y>] [--configuration <Debug|Release>] [--config <path>]");
        _output.WriteLine("  VMClusterDevTools.exe --validate --cluster <name> [--agents <x,y>] [--config <path>]");
        _output.WriteLine("");
        _output.WriteLine("  --configuration defaults to Debug and does not use the desktop app's selection.");
        _output.WriteLine("");
        _output.WriteLine("Examples:");
        _output.WriteLine("  VMClusterDevTools.exe --deploy --cluster \"Development lab\" --actions \"Deploy MyComponent\" --agents \"dev-node-01\" --configuration Release");
        _output.WriteLine("  VMClusterDevTools.exe --validate --cluster \"Crankshaft\" --agents \"SLC-H89-G01,SLC-H89-G02\"");
    }

    private enum CliMode
    {
        Execute,
        Validate,
    }

    private sealed class CliOptions
    {
        private CliOptions(CliMode mode, string cluster, string configPath, IReadOnlyList<string> actions, IReadOnlyList<string> agents, string buildConfiguration, bool showHelp)
        {
            Mode = mode;
            Cluster = cluster;
            ConfigPath = configPath;
            Actions = actions;
            Agents = agents;
            BuildConfiguration = buildConfiguration;
            ShowHelp = showHelp;
        }

        public CliMode Mode { get; }
        public string Cluster { get; }
        public string ConfigPath { get; }
        public IReadOnlyList<string> Actions { get; }
        public IReadOnlyList<string> Agents { get; }
        public string BuildConfiguration { get; }
        public bool ShowHelp { get; }

        public static CliOptions Parse(string[] args, string defaultConfigPath)
        {
            if (args.Any(a => string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase)))
                return new CliOptions(CliMode.Execute, "", defaultConfigPath, [], [], "Debug", showHelp: true);

            var mode = GetMode(args);
            var cluster = GetValue(args, "--cluster") ?? throw new InvalidOperationException("Missing required argument: --cluster <name>.");
            var configPath = GetValue(args, "--config") ?? defaultConfigPath;
            var actions = SplitList(GetValue(args, "--actions"));
            var agents = SplitList(GetValue(args, "--agents"));
            var buildConfiguration = GetBuildConfiguration(args, mode);

            return new CliOptions(mode, cluster, configPath, actions, agents, buildConfiguration, showHelp: false);
        }

        private static string GetBuildConfiguration(string[] args, CliMode mode)
        {
            var index = Array.FindIndex(args, arg => string.Equals(arg, "--configuration", StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return "Debug";

            if (mode != CliMode.Execute)
                throw new InvalidOperationException("--configuration is only supported with --deploy.");

            var value = index + 1 < args.Length ? args[index + 1] : null;
            if (string.Equals(value, "Debug", StringComparison.OrdinalIgnoreCase))
                return "Debug";

            if (string.Equals(value, "Release", StringComparison.OrdinalIgnoreCase))
                return "Release";

            throw new InvalidOperationException("--configuration requires a value of Debug or Release.");
        }

        private static CliMode GetMode(string[] args)
        {
            var deploy = args.Any(a => string.Equals(a, "--deploy", StringComparison.OrdinalIgnoreCase));
            var validate = args.Any(a => string.Equals(a, "--validate", StringComparison.OrdinalIgnoreCase));
            if (deploy == validate)
                throw new InvalidOperationException("Specify exactly one mode: --deploy or --validate.");

            return deploy ? CliMode.Execute : CliMode.Validate;
        }

        private static string? GetValue(string[] args, string key)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }

            return null;
        }

        private static List<string> SplitList(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return [];
            return raw
                .Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
