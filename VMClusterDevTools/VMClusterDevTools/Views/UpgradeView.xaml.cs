using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;
using IOPath = System.IO.Path;

namespace VMClusterDevTools.Views;

public partial class UpgradeView : UserControl
{
    private const string UpgradeRootTemplate = @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner Orchestrator\Logs\Upgrades";
    private const double LabelWidth = 150;
    private const double RowHeight = 42;
    private const double TimelineTop = 42;
    private const double TimelineRightPadding = 40;

    private static readonly Regex s_phaseStart = new(
        @"Starting\s+'([^']+)'\.\s*Total\s+steps:",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex s_phaseEnd = new(
        @"Finished\s+'([^']+)':",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex s_stepStart = new(
        @"Executing\s+'([^']+)'",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex s_stepEnd = new(
        @"Completed\s+step\s+'([^']+)'",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex s_actionStart = new(
        @"(?:\[stdout\]\s*)?Checking\s+action:\s*(.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex s_serviceStart = new(
        @"(?:Disabling|Stopping)\s+service:\s*(.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex s_serviceEnd = new(
        @"Service\s+stopped:\s*(.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex s_timestamp = new(
        @"(?<!\d)(\d{4}[-/]\d{2}[-/]\d{2}[ T]\d{2}[:.]\d{2}[:.]\d{2}(?:[.,]\d{1,7})?)(?!\d)",
        RegexOptions.Compiled);
    private static readonly Regex s_legacyStartup = new(
        @"^Starting up \(\d+%\)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly string[] s_timestampFormats =
    [
        "yyyy-MM-dd HH:mm:ss.fffffff",
        "yyyy-MM-dd HH:mm:ss.fff",
        "yyyy-MM-dd HH.mm.ss.fffffff",
        "yyyy-MM-dd HH.mm.ss.fff",
        "yyyy/MM/dd HH:mm:ss.fffffff",
        "yyyy/MM/dd HH:mm:ss.fff",
        "yyyy/MM/dd HH.mm.ss.fffffff",
        "yyyy/MM/dd HH.mm.ss.fff",
        "yyyy-MM-ddTHH:mm:ss.fffffff",
        "yyyy-MM-ddTHH:mm:ss.fff",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd HH.mm.ss",
        "yyyy/MM/dd HH:mm:ss",
        "yyyy/MM/dd HH.mm.ss",
        "yyyy-MM-ddTHH:mm:ss",
    ];

    private sealed record UpgradeOption(string DisplayName, string DirectoryName)
    {
        public override string ToString() => DisplayName;
    }
    private sealed record UpgradeDiscovery(List<UpgradeOption> Options, List<string> UnreachableNodes);
    private sealed record Step(
        string Name,
        DateTime Start,
        DateTime? End,
        List<CustomAction> Actions,
        List<ServiceOperation> Services);
    private sealed record CustomAction(string Name, DateTime Start, DateTime? End);
    private sealed record ServiceOperation(string Name, DateTime Start, DateTime? End);
    private sealed record Phase(string Name, DateTime Start, DateTime? End, List<Step> Steps);
    private sealed record NodeTimeline(string NodeName, string? ProgressLogPath, List<Phase> Phases, string? UnreachableDetail = null);
    private sealed record LocalLogFile(string Path, string NodeName);

    private AppConfig _appConfig = new();
    private Cluster? _selectedCluster;
    private UpgradeOption? _selectedUpgrade;
    private string? _selectedFolder;
    private LogSource _activeSource = LogSource.Cluster;
    private int _loadVersion;
    private readonly ScaleTransform _zoomTransform = new(1, 1);
    private List<NodeTimeline>? _renderedTimelines;
    private double _zoom = 1;
    private bool _showSteps;
    private bool _showStartup;
    private bool _isPanning;
    private Point _panStartPoint;
    private double _panStartHorizontalOffset;
    private double _panStartVerticalOffset;
    public event Action<Cluster?>? ClusterChanged;

    private enum LogSource
    {
        Cluster,
        LocalFolder,
    }

    public UpgradeView()
    {
        InitializeComponent();
        TimelineCanvas.LayoutTransform = _zoomTransform;
    }

    public void Activate(AppConfig config, Cluster? selectedCluster)
    {
        _appConfig = config;
        if (_activeSource == LogSource.LocalFolder)
            return;

        _selectedCluster = selectedCluster ?? _appConfig.Clusters.FirstOrDefault();
        UpgradeClusterSelector.ItemsSource = _appConfig.Clusters;
        UpgradeClusterSelector.SelectedItem = _selectedCluster;
    }

    private async void UpgradeClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UpgradeClusterSelector.SelectedItem is not Cluster cluster)
        {
            UpgradeSelector.ItemsSource = null;
            ClearTimeline("");
            return;
        }

        _activeSource = LogSource.Cluster;
        _selectedCluster = cluster;
        ClusterChanged?.Invoke(cluster);
        _selectedUpgrade = null;
        await ReloadUpgradeOptionsAsync();
    }

    private async Task ReloadUpgradeOptionsAsync()
    {
        if (_selectedCluster is null)
            return;

        var cluster = _selectedCluster;
        var selectedDirectoryName = _selectedUpgrade?.DirectoryName;
        ClearTimeline("Loading upgrades...");
        var version = ++_loadVersion;
        if (cluster.Agents.Count == 0)
        {
            UpgradeSelector.ItemsSource = null;
            ClearTimeline("The selected cluster has no nodes.");
            return;
        }

        var discovery = await FindUpgradesAsync(cluster.Agents);
        if (version != _loadVersion)
            return;

        var options = discovery.Options;
        UpgradeSelector.ItemsSource = options;
        var selectedUpgrade = options.FirstOrDefault(option =>
            string.Equals(option.DirectoryName, selectedDirectoryName, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault();

        UpgradeSelector.SelectedItem = selectedUpgrade;
        if (selectedUpgrade is null)
            ClearTimeline($"No upgrade logs found in the selected cluster.{FormatUnreachableNodes(discovery.UnreachableNodes)}");
    }

    private async void UpgradeSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UpgradeSelector.SelectedItem is not UpgradeOption upgrade || _selectedCluster is null)
            return;

        _activeSource = LogSource.Cluster;
        _selectedUpgrade = upgrade;
        await ReloadTimelinesAsync();
    }

    private async Task ReloadTimelinesAsync()
    {
        if (_selectedUpgrade is null || _selectedCluster is null)
            return;

        var cluster = _selectedCluster;
        var upgrade = _selectedUpgrade;
        var version = ++_loadVersion;
        ClearTimeline("Loading progress logs...");
        var timelines = await LoadTimelinesAsync(cluster, upgrade);
        if (version != _loadVersion)
            return;

        RenderTimelines(timelines);
    }

    private async void BrowseLogFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the folder containing upgrade log files",
            InitialDirectory = _selectedFolder,
        };
        if (dialog.ShowDialog() != true)
            return;

        _selectedFolder = dialog.FolderName;
        _activeSource = LogSource.LocalFolder;
        _selectedCluster = null;
        _selectedUpgrade = null;
        UpgradeClusterSelector.SelectedItem = null;
        UpgradeSelector.ItemsSource = null;
        await LoadFolderLogsAsync();
    }

    private async Task LoadFolderLogsAsync()
    {
        if (string.IsNullOrWhiteSpace(_selectedFolder))
        {
            ClearTimeline("Select a folder containing upgrade log files.");
            return;
        }

        var folder = _selectedFolder;
        ClearTimeline("Loading log files...");
        var version = ++_loadVersion;
        List<LocalLogFile> logFiles;
        try
        {
            var topLevelLogs = Directory.EnumerateFiles(folder, "*.log", SearchOption.TopDirectoryOnly)
                .Select(path => new LocalLogFile(path, IOPath.GetFileName(path)));
            var nodeUpgradeLogs = Directory.EnumerateFiles(folder, "progress.log", SearchOption.AllDirectories)
                .Select(path => (Path: path, RelativePath: IOPath.GetRelativePath(folder, path)))
                .Select(log => (log.Path, Parts: log.RelativePath.Split(
                    [IOPath.DirectorySeparatorChar, IOPath.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries)))
                .Where(log => log.Parts.Length == 3)
                .Select(log => new LocalLogFile(log.Path, log.Parts[0]));
            logFiles = topLevelLogs
                .Concat(nodeUpgradeLogs)
                .OrderBy(log => log.NodeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(log => log.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (IOException ex)
        {
            ClearTimeline($"Could not read the selected folder: {ex.Message}");
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            ClearTimeline($"Could not read the selected folder: {ex.Message}");
            return;
        }

        if (logFiles.Count == 0)
        {
            ClearTimeline("No .log files or node upgrade progress logs were found in the selected folder.");
            return;
        }

        var timelines = await Task.Run(() => logFiles
            .Select(log => LoadLocalTimeline(log.Path, log.NodeName))
            .ToList());
        if (version != _loadVersion)
            return;

        RenderTimelines(timelines);
        if (timelines.Any(timeline => timeline.Phases.Count > 0))
            UpgradeStatus.Text = $"Loaded {timelines.Count} log file{(timelines.Count == 1 ? "" : "s")}.";
    }

    private async void RefreshUpgradeLogs_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSource == LogSource.LocalFolder)
            await LoadFolderLogsAsync();
        else
            await ReloadUpgradeOptionsAsync();
    }

    private static async Task<UpgradeDiscovery> FindUpgradesAsync(IEnumerable<Agent> agents)
    {
        var agentDiscoveries = await Task.WhenAll(agents.Select(async agent =>
        {
            var reachability = await AgentReachability.CheckAsync(agent.Hostname, CancellationToken.None);
            var upgrades = reachability.IsReachable
                ? await Task.Run(() => FindUpgradesOnAgent(agent.Hostname))
                : [];
            return (Upgrades: upgrades, UnreachableNode: reachability.IsReachable ? null : agent.Hostname);
        }));

        var options = agentDiscoveries
            .SelectMany(discovery => discovery.Upgrades)
            .GroupBy(upgrade => upgrade.DirectoryName, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                DirectoryName = group.Key,
                StartTimestamp = group
                    .OrderBy(upgrade => upgrade.StartTimestamp ?? DateTimeOffset.MaxValue)
                    .Select(upgrade => upgrade.StartTimestamp)
                    .First(),
                LastWriteTime = group.Max(upgrade => upgrade.LastWriteTime),
            })
            .OrderByDescending(upgrade => upgrade.LastWriteTime)
            .ThenBy(upgrade => upgrade.DirectoryName, StringComparer.OrdinalIgnoreCase)
            .Select(upgrade => new UpgradeOption(
                upgrade.StartTimestamp is null
                    ? upgrade.DirectoryName
                    : $"{upgrade.StartTimestamp.Value:yyyy-MM-dd HH:mm:ss} · {upgrade.DirectoryName}",
                upgrade.DirectoryName))
            .ToList();

        var unreachableNodes = agentDiscoveries
            .Where(discovery => discovery.UnreachableNode is not null)
            .Select(discovery => discovery.UnreachableNode!)
            .ToList();

        return new UpgradeDiscovery(options, unreachableNodes);
    }

    private static IEnumerable<(string DirectoryName, DateTimeOffset? StartTimestamp, DateTimeOffset LastWriteTime)> FindUpgradesOnAgent(string agent)
    {
        var root = UpgradeRootTemplate.Replace("{agent}", agent, StringComparison.OrdinalIgnoreCase);
        try
        {
            return Directory.Exists(root)
                ? Directory.GetDirectories(root)
                    .Where(directory => File.Exists(IOPath.Combine(directory, "progress.log")))
                    .Select(directory => (
                        DirectoryName: IOPath.GetFileName(directory),
                        StartTimestamp: GetProgressLogStartTimestamp(IOPath.Combine(directory, "progress.log")),
                        LastWriteTime: new DateTimeOffset(File.GetLastWriteTimeUtc(
                            IOPath.Combine(directory, "progress.log")))))
                    .ToList()
                : [];
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static DateTimeOffset? GetProgressLogStartTimestamp(string progressLogPath)
    {
        try
        {
            foreach (var line in File.ReadLines(progressLogPath))
            {
                var fields = line.Split('|', 3);
                if (fields.Length < 2
                    || !DateTime.TryParseExact(
                        fields[1],
                        "yyyy-MM-dd HH:mm:ss.fff",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var timestamp))
                {
                    continue;
                }

                return new DateTimeOffset(timestamp);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static async Task<List<NodeTimeline>> LoadTimelinesAsync(Cluster cluster, UpgradeOption upgrade)
    {
        var timelines = await Task.WhenAll(cluster.Agents.Select(async agent =>
        {
            var reachability = await AgentReachability.CheckAsync(agent.Hostname, CancellationToken.None);
            if (!reachability.IsReachable)
                return new NodeTimeline(agent.Hostname, null, [], reachability.Detail);

            return await Task.Run(() => LoadTimeline(agent, upgrade));
        }));

        return timelines.ToList();
    }

    private static NodeTimeline LoadTimeline(Agent agent, UpgradeOption upgrade)
    {
        var path = IOPath.Combine(
            UpgradeRootTemplate.Replace("{agent}", agent.Hostname, StringComparison.OrdinalIgnoreCase),
            upgrade.DirectoryName,
            "progress.log");

        try
        {
            return File.Exists(path)
                ? new NodeTimeline(agent.Hostname, path, ParseProgressLog(File.ReadLines(path)))
                : new NodeTimeline(agent.Hostname, null, []);
        }
        catch (IOException)
        {
            return new NodeTimeline(agent.Hostname, null, []);
        }
        catch (UnauthorizedAccessException)
        {
            return new NodeTimeline(agent.Hostname, null, []);
        }
    }

    private static NodeTimeline LoadLocalTimeline(string path, string nodeName)
    {
        try
        {
            return File.Exists(path)
                ? new NodeTimeline(nodeName, path, ParseProgressLog(File.ReadLines(path)))
                : new NodeTimeline(nodeName, null, []);
        }
        catch (IOException ex)
        {
            return new NodeTimeline(nodeName, null, [], ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new NodeTimeline(nodeName, null, [], ex.Message);
        }
    }

    private static List<Phase> ParseProgressLog(IEnumerable<string> lines)
    {
        var phases = new List<Phase>();
        foreach (var line in lines)
        {
            if (!TryParseLogTimestamp(line, out var timestamp))
                continue;

            if (TryParseLegacyPhase(line, timestamp, phases))
                continue;

            var start = s_phaseStart.Match(line);
            if (start.Success)
            {
                phases.Add(new Phase(start.Groups[1].Value, timestamp, null, []));
                continue;
            }

            var stepStart = s_stepStart.Match(line);
            if (stepStart.Success)
            {
                var phase = phases.LastOrDefault(item => item.End is null);
                phase?.Steps.Add(new Step(stepStart.Groups[1].Value, timestamp, null, [], []));
                continue;
            }

            var actionStart = s_actionStart.Match(line);
            if (actionStart.Success)
            {
                var phase = phases.LastOrDefault(item => item.End is null);
                var step = phase?.Steps.LastOrDefault(item =>
                    item.End is null &&
                    item.Name.Contains("Execute upgrade actions", StringComparison.OrdinalIgnoreCase));
                if (step is not null)
                {
                    CloseOpenAction(step, timestamp);
                    step.Actions.Add(new CustomAction(actionStart.Groups[1].Value.Trim(), timestamp, null));
                }

                continue;
            }

            var serviceStart = s_serviceStart.Match(line);
            if (serviceStart.Success)
            {
                var step = phases.LastOrDefault(item => item.End is null)?.Steps.LastOrDefault(item => item.End is null);
                if (step is not null &&
                    !step.Services.Any(service =>
                        service.End is null &&
                        string.Equals(service.Name, serviceStart.Groups[1].Value.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    step.Services.Add(new ServiceOperation(serviceStart.Groups[1].Value.Trim(), timestamp, null));
                }

                continue;
            }

            var serviceEnd = s_serviceEnd.Match(line);
            if (serviceEnd.Success)
            {
                var step = phases.LastOrDefault(item => item.End is null)?.Steps.LastOrDefault(item => item.End is null);
                if (step is not null)
                    CloseOpenService(step, serviceEnd.Groups[1].Value.Trim(), timestamp);

                continue;
            }

            var stepEnd = s_stepEnd.Match(line);
            if (stepEnd.Success)
            {
                var matched = false;
                for (var phaseIndex = phases.Count - 1; phaseIndex >= 0; phaseIndex--)
                {
                    var phase = phases[phaseIndex];
                    for (var stepIndex = phase.Steps.Count - 1; stepIndex >= 0; stepIndex--)
                    {
                        if (phase.Steps[stepIndex].End is null &&
                            string.Equals(phase.Steps[stepIndex].Name, stepEnd.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                        {
                            var step = phase.Steps[stepIndex];
                            CloseOpenAction(step, timestamp);
                            CloseOpenServices(step, timestamp);
                            phase.Steps[stepIndex] = step with { End = timestamp };
                            matched = true;
                            break;
                        }
                    }

                    if (matched)
                        break;
                }

                continue;
            }

            var end = s_phaseEnd.Match(line);
            if (!end.Success)
                continue;

            for (var i = phases.Count - 1; i >= 0; i--)
            {
                if (phases[i].End is null &&
                    string.Equals(phases[i].Name, end.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                {
                    phases[i] = phases[i] with { End = timestamp };
                    break;
                }
            }
        }

        return phases;
    }

    private static bool TryParseLegacyPhase(string line, DateTime timestamp, List<Phase> phases)
    {
        var fields = line.Split('|', 4);
        if (fields.Length != 4)
            return false;

        var type = fields[2].Trim();
        var message = fields[3].Trim();
        if (type.Equals("information", StringComparison.OrdinalIgnoreCase) &&
            message.Equals("Checking prerequisites", StringComparison.OrdinalIgnoreCase))
        {
            phases.Add(new Phase("Prerequisites", timestamp, null, []));
            return true;
        }

        if (type.Equals("upload_complete", StringComparison.OrdinalIgnoreCase) &&
            message.Equals("Upload received completely", StringComparison.OrdinalIgnoreCase))
        {
            CloseLegacyPhase(phases, "Prerequisites", timestamp);
            return true;
        }

        if (type.Equals("information", StringComparison.OrdinalIgnoreCase) &&
            message.Equals("Launching local upgrade", StringComparison.OrdinalIgnoreCase))
        {
            phases.Add(new Phase("Offline upgrade", timestamp, null, []));
            return true;
        }

        if (type.Equals("information", StringComparison.OrdinalIgnoreCase) &&
            message.Equals("Completed.", StringComparison.OrdinalIgnoreCase))
        {
            if (CloseLegacyPhase(phases, "Offline upgrade", timestamp))
                phases.Add(new Phase("Start DataMiner", timestamp, null, []));

            return true;
        }

        if (!s_legacyStartup.IsMatch(message))
            return false;

        if (type.Equals("progress", StringComparison.OrdinalIgnoreCase))
        {
            if (!phases.Any(phase => phase.End is null &&
                phase.Name.Equals("Start DataMiner", StringComparison.OrdinalIgnoreCase)))
            {
                phases.Add(new Phase("Start DataMiner", timestamp, null, []));
            }

            return true;
        }

        if (type.Equals("local_complete", StringComparison.OrdinalIgnoreCase))
        {
            CloseLegacyPhase(phases, "Start DataMiner", timestamp);
            return true;
        }

        return false;
    }

    private static bool CloseLegacyPhase(List<Phase> phases, string name, DateTime timestamp)
    {
        for (var i = phases.Count - 1; i >= 0; i--)
        {
            if (phases[i].End is null && phases[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                phases[i] = phases[i] with { End = timestamp };
                return true;
            }
        }

        return false;
    }

    private static bool TryParseLogTimestamp(string line, out DateTime timestamp)
    {
        foreach (var field in line.Split('|'))
        {
            var value = field.Trim();
            if (TryParseTimestamp(value, out timestamp))
            {
                return true;
            }
        }

        var match = s_timestamp.Match(line);
        if (match.Success && TryParseTimestamp(match.Groups[1].Value, out timestamp))
            return true;

        timestamp = default;
        return false;
    }

    private static bool TryParseTimestamp(string value, out DateTime timestamp) =>
        DateTime.TryParseExact(
            value,
            s_timestampFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out timestamp)
        || DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces,
            out timestamp);

    private static void CloseOpenAction(Step step, DateTime end)
    {
        for (var i = step.Actions.Count - 1; i >= 0; i--)
        {
            if (step.Actions[i].End is null)
            {
                step.Actions[i] = step.Actions[i] with { End = end };
                return;
            }
        }
    }

    private static void CloseOpenService(Step step, string name, DateTime end)
    {
        for (var i = step.Services.Count - 1; i >= 0; i--)
        {
            if (step.Services[i].End is null &&
                string.Equals(step.Services[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                step.Services[i] = step.Services[i] with { End = end };
                return;
            }
        }
    }

    private static void CloseOpenServices(Step step, DateTime end)
    {
        for (var i = 0; i < step.Services.Count; i++)
        {
            if (step.Services[i].End is null)
                step.Services[i] = step.Services[i] with { End = end };
        }
    }

    private void RenderTimelines(List<NodeTimeline> timelines)
    {
        _renderedTimelines = timelines;
        TimelineCanvas.Children.Clear();
        TimelineTextCanvas.Children.Clear();
        TimelineLabelsCanvas.Children.Clear();
        var visibleTimelines = timelines
            .Select(timeline => new NodeTimeline(
                timeline.NodeName,
                timeline.ProgressLogPath,
                _showStartup
                    ? timeline.Phases
                    : timeline.Phases.Where(phase => !IsStartupPhase(phase)).ToList(),
                timeline.UnreachableDetail))
            .ToList();
        var allPhases = visibleTimelines.SelectMany(timeline => timeline.Phases).ToList();
        if (allPhases.Count == 0)
        {
            TimelineCanvas.Width = 600;
            TimelineCanvas.Height = 80;
            TimelineTextCanvas.Width = 600;
            TimelineTextCanvas.Height = 80;
            TimelineContentGrid.Width = 600;
            TimelineContentGrid.Height = 80;
            TimelineLabelsCanvas.Width = LabelWidth;
            TimelineLabelsCanvas.Height = 80;
            UpgradeStatus.Text = $"No phases were found in the selected progress logs.{GetUnreachableStatus(timelines)}";
            return;
        }

        var start = allPhases.Min(phase => phase.Start);
        var end = allPhases.Max(phase => phase.End ?? phase.Start);
        if (end <= start)
            end = start.AddSeconds(1);

        var duration = (end - start).TotalSeconds;
        var scale = Math.Max(1.5, 900 / duration);
        var timelineWidth = Math.Max(900, duration * scale);
        var baseContentWidth = timelineWidth + TimelineRightPadding;
        var renderedContentWidth = baseContentWidth * _zoom;
        TimelineCanvas.Width = baseContentWidth;
        var totalHeight = TimelineTop + visibleTimelines.Sum(GetTimelineRowHeight) + 20;
        TimelineCanvas.Height = totalHeight;
        TimelineTextCanvas.Width = renderedContentWidth;
        TimelineTextCanvas.Height = totalHeight;
        TimelineContentGrid.Width = renderedContentWidth;
        TimelineContentGrid.Height = totalHeight;
        TimelineLabelsCanvas.Width = LabelWidth;
        TimelineLabelsCanvas.Height = totalHeight;

        AddLabelText(start.ToString("yyyy-MM-dd HH:mm:ss"), 12, 10, 11, FontWeights.Normal, "SubtextBrush");
        AddText(end.ToString("HH:mm:ss"), (timelineWidth - 55) * _zoom, 10, 11, FontWeights.Normal, "SubtextBrush");
        AddTimeMarkers(start, end, scale);

        var rowTop = TimelineTop;
        for (var i = 0; i < visibleTimelines.Count; i++)
        {
            var timeline = visibleTimelines[i];
            var y = rowTop;
            var compact = !_showSteps;
            var phaseTop = y + (compact ? 10 : 31);
            var phaseHeight = compact ? 20 : 24;
            AddNodeLabel(timeline, y + (compact ? 5 : 25), compact);
            if (timeline.ProgressLogPath is not null)
                AddProgressLogButton(timeline.ProgressLogPath, y + (compact ? 18 : 58), compact);

            AddLabelText(
                timeline.UnreachableDetail is null ? FormatNodeDuration(timeline.Phases) : "Unreachable",
                12,
                y + (compact ? 20 : 44),
                compact ? 9 : 10,
                timeline.UnreachableDetail is null ? FontWeights.Normal : FontWeights.SemiBold,
                timeline.UnreachableDetail is null ? "SubtextBrush" : "RedBrush");
            AddLine(0, y + (compact ? 38 : 43), timelineWidth, y + (compact ? 38 : 43), "Surface3Brush", 1);

            foreach (var phase in timeline.Phases.Select((value, index) => (value, index)))
            {
                var x = (phase.value.Start - start).TotalSeconds * scale;
                var phaseEnd = phase.value.End ?? phase.value.Start.AddSeconds(1);
                var width = Math.Max(5, (phaseEnd - phase.value.Start).TotalSeconds * scale);
                var phaseDurationText = phase.value.End is { } phaseEndTimeForTooltip
                    ? FormatDuration(phaseEndTimeForTooltip - phase.value.Start)
                    : "ongoing";
                var bar = new Rectangle
                {
                    Width = width,
                    Height = phaseHeight,
                    RadiusX = 4,
                    RadiusY = 4,
                    Fill = GetPhaseBrush(phase.value.Name, phase.index),
                    ToolTip = $"{phase.value.Name}\nDuration: {phaseDurationText}\n{phase.value.Start:yyyy-MM-dd HH:mm:ss.fff} - {(phase.value.End?.ToString("yyyy-MM-dd HH:mm:ss.fff") ?? "running")}",
                };
                Canvas.SetLeft(bar, x);
                Canvas.SetTop(bar, phaseTop);
                TimelineCanvas.Children.Add(bar);
                var renderedWidth = width * _zoom;
                if (renderedWidth >= 14)
                {
                    AddPhaseText($"{phase.value.Name} ({phaseDurationText})", x * _zoom, phaseTop,
                        renderedWidth, GetPhaseBrush(phase.value.Name, phase.index), compact);
                }

                if (_showSteps)
                {
                    var stepLanes = AssignStepLanes(phase.value.Steps);
                    for (var stepIndex = 0; stepIndex < phase.value.Steps.Count; stepIndex++)
                    {
                        var step = phase.value.Steps[stepIndex];
                        var stepEnd = step.End ?? step.Start.AddSeconds(1);
                        var stepWidth = Math.Max(3, (stepEnd - step.Start).TotalSeconds * scale);
                        var stepX = (step.Start - start).TotalSeconds * scale;
                        var stepY = y + 60 + stepLanes[stepIndex] * 22;
                        var stepDurationText = step.End is { } stepEndTimeForTooltip
                            ? FormatDuration(stepEndTimeForTooltip - step.Start)
                            : "ongoing";
                        var stepBar = new Rectangle
                        {
                            Width = stepWidth,
                            Height = 18,
                            RadiusX = 3,
                            RadiusY = 3,
                            Fill = GetStepBrush(stepIndex),
                            ToolTip = $"{step.Name}\nDuration: {stepDurationText}\n{step.Start:yyyy-MM-dd HH:mm:ss.fff} - {(step.End?.ToString("yyyy-MM-dd HH:mm:ss.fff") ?? "running")}",
                        };
                        Canvas.SetLeft(stepBar, stepX);
                        Canvas.SetTop(stepBar, stepY);
                        TimelineCanvas.Children.Add(stepBar);

                        var stepRenderedWidth = stepWidth * _zoom;
                        if (stepRenderedWidth >= 14)
                        {
                            AddStepText($"{step.Name} ({stepDurationText})", stepX * _zoom, stepY,
                                stepRenderedWidth, GetStepBrush(stepIndex));
                        }

                        for (var actionIndex = 0; actionIndex < step.Actions.Count; actionIndex++)
                        {
                            var action = step.Actions[actionIndex];
                            var actionEnd = action.End ?? step.End ?? action.Start.AddSeconds(1);
                            var actionWidth = Math.Max(2, (actionEnd - action.Start).TotalSeconds * scale);
                            var actionX = (action.Start - start).TotalSeconds * scale;
                            var actionY = stepY + 19;
                            var actionBar = new Rectangle
                            {
                                Width = actionWidth,
                                Height = 12,
                                RadiusX = 2,
                                RadiusY = 2,
                                Fill = (Brush)FindResource("Surface3Brush"),
                                ToolTip = $"{action.Name}\n{action.Start:yyyy-MM-dd HH:mm:ss.fff} - {actionEnd:yyyy-MM-dd HH:mm:ss.fff}",
                            };
                            Canvas.SetLeft(actionBar, actionX);
                            Canvas.SetTop(actionBar, actionY);
                            TimelineCanvas.Children.Add(actionBar);

                            var actionRenderedWidth = actionWidth * _zoom;
                            if (actionRenderedWidth >= 14)
                            {
                                AddActionText(action.Name, actionX * _zoom, actionY,
                                    actionRenderedWidth);
                            }
                        }

                        var serviceY = stepY + 19 + step.Actions.Count * 16;
                        foreach (var service in step.Services)
                        {
                            var serviceEnd = service.End ?? step.End ?? service.Start.AddSeconds(1);
                            var serviceWidth = Math.Max(2, (serviceEnd - service.Start).TotalSeconds * scale);
                            var serviceX = (service.Start - start).TotalSeconds * scale;
                            var serviceBar = new Rectangle
                            {
                                Width = serviceWidth,
                                Height = 12,
                                RadiusX = 2,
                                RadiusY = 2,
                                Fill = (Brush)FindResource("GreenBrush"),
                                ToolTip = $"{service.Name}\n{service.Start:yyyy-MM-dd HH:mm:ss.fff} - {serviceEnd:yyyy-MM-dd HH:mm:ss.fff}",
                            };
                            Canvas.SetLeft(serviceBar, serviceX);
                            Canvas.SetTop(serviceBar, serviceY);
                            TimelineCanvas.Children.Add(serviceBar);

                            var serviceRenderedWidth = serviceWidth * _zoom;
                            if (serviceRenderedWidth >= 14)
                                AddServiceText(service.Name, serviceX * _zoom, serviceY, serviceRenderedWidth);
                        }
                    }
                }
            }

            rowTop += GetTimelineRowHeight(timeline);
        }

        var totalAgentTime = GetTimelineDuration(timelines
            .SelectMany(timeline => timeline.Phases)
            .ToList());
        var totalDowntime = timelines
            .SelectMany(timeline => timeline.Phases)
            .Where(IsDowntimePhase)
            .Aggregate(
                TimeSpan.Zero,
                (total, phase) => total + GetPhaseDuration(phase));
        UpgradeStatus.Text = $"{visibleTimelines.Count} node(s), {allPhases.Count} phase(s). " +
            $"Total agent time: {FormatAggregateDuration(totalAgentTime)}. " +
            $"Total downtime: {FormatAggregateDuration(totalDowntime)}.{GetUnreachableStatus(timelines)}";
    }

    private static string GetUnreachableStatus(IEnumerable<NodeTimeline> timelines)
    {
        var unreachableNodes = timelines
            .Where(timeline => timeline.UnreachableDetail is not null)
            .Select(timeline => timeline.NodeName)
            .ToList();
        return FormatUnreachableNodes(unreachableNodes);
    }

    private static string FormatUnreachableNodes(IEnumerable<string> nodes)
    {
        var unreachableNodes = nodes.ToList();
        return unreachableNodes.Count == 0
            ? ""
            : $" Unreachable: {string.Join(", ", unreachableNodes)}.";
    }

    private static bool IsStartupPhase(Phase phase) =>
        phase.Name.Contains("Start DataMiner", StringComparison.OrdinalIgnoreCase);

    private static bool IsDowntimePhase(Phase phase) =>
        IsStartupPhase(phase) ||
        phase.Name.Contains("offline", StringComparison.OrdinalIgnoreCase) &&
        phase.Name.Contains("upgrade", StringComparison.OrdinalIgnoreCase);

    private double GetTimelineRowHeight(NodeTimeline timeline)
    {
        if (!_showSteps)
            return RowHeight;

        var laneCount = timeline.Phases
            .Select(phase => AssignStepLanes(phase.Steps).DefaultIfEmpty(-1).Max() + 1)
            .DefaultIfEmpty(0)
            .Max();
        var actionRows = timeline.Phases
            .SelectMany(phase => phase.Steps)
            .Count(step => step.Actions.Count > 0);
        var serviceRows = timeline.Phases
            .SelectMany(phase => phase.Steps)
            .Count(step => step.Services.Count > 0);
        return 82 + laneCount * 22 + (actionRows + serviceRows) * 16;
    }

    private static List<int> AssignStepLanes(List<Step> steps)
    {
        var laneEnds = new List<DateTime>();
        var lanes = new List<int>(steps.Count);

        foreach (var step in steps)
        {
            var stepEnd = step.End ?? DateTime.MaxValue;
            var lane = laneEnds.FindIndex(end => end <= step.Start);
            if (lane < 0)
            {
                lane = laneEnds.Count;
                laneEnds.Add(stepEnd);
            }
            else
            {
                laneEnds[lane] = stepEnd;
            }

            lanes.Add(lane);
        }

        return lanes;
    }

    private Brush GetPhaseBrush(string phaseName, int index)
    {
        var key = phaseName.ToLowerInvariant() switch
        {
            var name when name.Contains("prereq") => "GreenBrush",
            var name when name.Contains("orch") && name.Contains("upgrade") => "AccentBrush",
            var name when name.Contains("online") && name.Contains("upgrade") => "YellowBrush",
            var name when name.Contains("offline") && name.Contains("upgrade") => "RedBrush",
            var name when name.Contains("dataminer") && name.Contains("start") => "OrangeBrush",
            _ => (index % 3) switch
            {
                0 => "AccentBrush",
                1 => "GreenBrush",
                _ => "OrangeBrush",
            },
        };
        return (Brush)FindResource(key);
    }

    private Brush GetStepBrush(int index)
    {
        var key = (index % 3) switch
        {
            0 => "AccentHoverBrush",
            1 => "Surface3Brush",
            _ => "SubtextBrush",
        };
        return (Brush)FindResource(key);
    }

    private void AddText(string text, double left, double top, double fontSize, FontWeight weight, string brushKey, double? maxWidth = null)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = (Brush)FindResource(brushKey),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (maxWidth is not null)
            block.Width = maxWidth.Value;
        Canvas.SetLeft(block, left);
        Canvas.SetTop(block, top);
        TimelineTextCanvas.Children.Add(block);
    }

    private void AddPhaseText(string text, double left, double top, double width, Brush background, bool compact)
    {
        var container = new Border
        {
            Width = width,
            Height = compact ? 20 : 24,
            Padding = compact ? new Thickness(5, 0, 5, 0) : new Thickness(6, 0, 6, 0),
            Background = background,
            ClipToBounds = true,
        };
        var block = new TextBlock
        {
            Text = text,
            FontSize = compact ? 9 : 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("AccentFgBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        container.Child = block;
        Canvas.SetLeft(container, left);
        Canvas.SetTop(container, top);
        TimelineTextCanvas.Children.Add(container);
    }

    private void AddStepText(string text, double left, double top, double width, Brush background)
    {
        var container = new Border
        {
            Width = width,
            Height = 18,
            Padding = new Thickness(5, 0, 5, 0),
            Background = background,
            ClipToBounds = true,
        };
        container.Child = new TextBlock
        {
            Text = text,
            FontSize = 9,
            Foreground = (Brush)FindResource("AccentFgBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Canvas.SetLeft(container, left);
        Canvas.SetTop(container, top);
        TimelineTextCanvas.Children.Add(container);
    }

    private void AddActionText(string text, double left, double top, double width)
    {
        var container = new Border
        {
            Width = width,
            Height = 12,
            Padding = new Thickness(3, 0, 3, 0),
            Background = (Brush)FindResource("Surface3Brush"),
            ClipToBounds = true,
        };
        container.Child = new TextBlock
        {
            Text = text,
            FontSize = 8,
            Foreground = (Brush)FindResource("TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Canvas.SetLeft(container, left);
        Canvas.SetTop(container, top);
        TimelineTextCanvas.Children.Add(container);
    }

    private void AddServiceText(string text, double left, double top, double width)
    {
        var container = new Border
        {
            Width = width,
            Height = 12,
            Padding = new Thickness(3, 0, 3, 0),
            Background = (Brush)FindResource("GreenBrush"),
            ClipToBounds = true,
        };
        container.Child = new TextBlock
        {
            Text = text,
            FontSize = 8,
            Foreground = (Brush)FindResource("AccentFgBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Canvas.SetLeft(container, left);
        Canvas.SetTop(container, top);
        TimelineTextCanvas.Children.Add(container);
    }

    private static string FormatNodeDuration(List<Phase> phases)
    {
        var duration = GetTimelineDuration(phases);
        return duration == TimeSpan.Zero ? "" : $"Total: {FormatDuration(duration)}";
    }

    private static TimeSpan GetTimelineDuration(List<Phase> phases)
    {
        if (phases.Count == 0)
            return TimeSpan.Zero;

        var start = phases.Min(phase => phase.Start);
        var end = phases.Max(phase => phase.End ?? phase.Start);
        return end - start;
    }

    private static TimeSpan GetPhaseDuration(Phase phase) =>
        phase.End is { } end ? end - phase.Start : TimeSpan.Zero;

    private static string FormatAggregateDuration(TimeSpan duration)
    {
        var totalSeconds = Math.Max(0, (long)Math.Round(duration.TotalSeconds));
        return $"{totalSeconds / 60} min {totalSeconds % 60:00} sec";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalMilliseconds < 1000)
            return $"{Math.Max(0, duration.TotalMilliseconds):0} ms";
        if (duration.TotalSeconds < 60)
            return $"{duration.TotalSeconds:0.0} s";
        if (duration.TotalMinutes < 60)
            return $"{duration.TotalMinutes:0.0} min";
        return $"{duration.TotalHours:0.0} h";
    }

    private void AddTimeMarkers(DateTime start, DateTime end, double scale)
    {
        var interval = GetMarkerInterval(scale * _zoom);
        var firstMarker = start.AddSeconds(Math.Ceiling(start.TimeOfDay.TotalSeconds / interval) * interval
            - start.TimeOfDay.TotalSeconds);

        for (var marker = firstMarker; marker <= end; marker = marker.AddSeconds(interval))
        {
            var x = (marker - start).TotalSeconds * scale;
            AddDashedLine(x * _zoom, TimelineTop, x * _zoom, TimelineCanvas.Height, "SubtextBrush");
            AddText(marker.ToString(interval < 60 ? "HH:mm:ss" : "HH:mm"),
                x * _zoom + 4, 26, 10, FontWeights.Normal, "SubtextBrush");
        }
    }

    private static double GetMarkerInterval(double renderedScale)
    {
        var candidates = new[] { 1d, 5, 10, 30, 60, 300, 600, 1800, 3600, 7200, 14400, 21600, 43200, 86400 };
        var selected = candidates.FirstOrDefault(interval => interval * renderedScale >= 100);
        return selected > 0 ? selected : candidates[^1];
    }

    private void AddDashedLine(double x1, double y1, double x2, double y2, string brushKey)
    {
        var line = new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = (Brush)FindResource(brushKey),
            StrokeThickness = 1,
            Opacity = 0.35,
            StrokeDashArray = [3, 3],
        };
        TimelineTextCanvas.Children.Add(line);
    }

    private void AddLabelText(string text, double left, double top, double fontSize, FontWeight weight, string brushKey)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = (Brush)FindResource(brushKey),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Canvas.SetLeft(block, left);
        Canvas.SetTop(block, top);
        TimelineLabelsCanvas.Children.Add(block);
    }

    private void AddNodeLabel(NodeTimeline timeline, double top, bool compact)
    {
        var block = new TextBlock
        {
            Text = timeline.NodeName,
            Width = 92,
            FontSize = compact ? 11 : 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource(timeline.UnreachableDetail is null ? "TextBrush" : "RedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = timeline.UnreachableDetail is null
                ? timeline.NodeName
                : $"{timeline.NodeName}: unreachable ({timeline.UnreachableDetail})",
        };
        Canvas.SetLeft(block, 12);
        Canvas.SetTop(block, top);
        TimelineLabelsCanvas.Children.Add(block);
    }

    private void AddProgressLogButton(string path, double top, bool compact)
    {
        var button = new Button
        {
            Content = "Open",
            Width = compact ? 34 : 38,
            Height = compact ? 16 : 18,
            Padding = new Thickness(2, 0, 2, 0),
            FontSize = compact ? 8 : 9,
            Tag = path,
            ToolTip = $"Open {path}",
        };
        button.Click += ProgressLogButton_Click;
        Canvas.SetLeft(button, compact ? 105 : 12);
        Canvas.SetTop(button, top);
        TimelineLabelsCanvas.Children.Add(button);
    }

    private void ProgressLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path })
            return;

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not open the progress log.\n\n{ex.Message}",
                "Open progress log",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void AddLine(double x1, double y1, double x2, double y2, string brushKey, double thickness)
    {
        var line = new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = (Brush)FindResource(brushKey),
            StrokeThickness = thickness,
        };
        TimelineCanvas.Children.Add(line);
    }

    private void ClearTimeline(string status)
    {
        TimelineCanvas.Children.Clear();
        TimelineTextCanvas.Children.Clear();
        TimelineLabelsCanvas.Children.Clear();
        TimelineCanvas.Width = 600;
        TimelineCanvas.Height = 80;
        TimelineTextCanvas.Width = 600;
        TimelineTextCanvas.Height = 80;
        TimelineContentGrid.Width = 600;
        TimelineContentGrid.Height = 80;
        TimelineLabelsCanvas.Width = LabelWidth;
        TimelineLabelsCanvas.Height = 80;
        UpgradeStatus.Text = status;
    }

    private void TimelineScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            TimelineVerticalScrollViewer.ScrollToVerticalOffset(
                TimelineVerticalScrollViewer.VerticalOffset - e.Delta);
            e.Handled = true;
            return;
        }

        var pointer = e.GetPosition(TimelineScrollViewer);
        var factor = e.Delta > 0 ? 1.2 : 1 / 1.2;
        SetZoom(_zoom * factor, pointer);
        e.Handled = true;
    }

    private void TimelineScrollViewer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle)
            return;

        _isPanning = true;
        _panStartPoint = e.GetPosition(TimelineScrollViewer);
        _panStartHorizontalOffset = TimelineScrollViewer.HorizontalOffset;
        _panStartVerticalOffset = TimelineVerticalScrollViewer.VerticalOffset;
        TimelineScrollViewer.Cursor = Cursors.SizeAll;
        TimelineScrollViewer.CaptureMouse();
        e.Handled = true;
    }

    private void TimelineScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning)
            return;

        var current = e.GetPosition(TimelineScrollViewer);
        TimelineScrollViewer.ScrollToHorizontalOffset(
            _panStartHorizontalOffset - (current.X - _panStartPoint.X));
        TimelineVerticalScrollViewer.ScrollToVerticalOffset(
            _panStartVerticalOffset - (current.Y - _panStartPoint.Y));
        e.Handled = true;
    }

    private void TimelineScrollViewer_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !_isPanning)
            return;

        _isPanning = false;
        TimelineScrollViewer.Cursor = Cursors.Arrow;
        TimelineScrollViewer.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void ResetZoom_Click(object sender, RoutedEventArgs e)
    {
        SetZoom(1, new Point(0, 0), keepAnchor: false);
        TimelineScrollViewer.ScrollToHorizontalOffset(0);
        TimelineScrollViewer.ScrollToVerticalOffset(0);
    }

    private void ShowStepsCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _showSteps = ShowStepsCheckBox.IsChecked == true;
        if (_renderedTimelines is not null)
            RenderTimelines(_renderedTimelines);
    }

    private void ShowStartupCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _showStartup = ShowStartupCheckBox.IsChecked == true;
        if (_renderedTimelines is not null)
            RenderTimelines(_renderedTimelines);
    }

    private void SetZoom(double requestedZoom, Point viewportPoint, bool keepAnchor = true)
    {
        var newZoom = Math.Clamp(requestedZoom, 0.25, 100);
        if (Math.Abs(newZoom - _zoom) < 0.001)
            return;

        var logicalX = (TimelineScrollViewer.HorizontalOffset + viewportPoint.X) / _zoom;
        _zoom = newZoom;
        _zoomTransform.ScaleX = _zoom;
        _zoomTransform.ScaleY = 1;
        if (_renderedTimelines is not null)
            RenderTimelines(_renderedTimelines);

        if (!keepAnchor)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            TimelineScrollViewer.UpdateLayout();
            TimelineScrollViewer.ScrollToHorizontalOffset(logicalX * _zoom - viewportPoint.X);
        }, DispatcherPriority.Loaded);
    }
}
