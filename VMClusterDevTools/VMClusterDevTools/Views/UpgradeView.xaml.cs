using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using VMClusterDevTools.Models;
using IOPath = System.IO.Path;

namespace VMClusterDevTools.Views;

public partial class UpgradeView : UserControl
{
    private const string UpgradeRootTemplate = @"\\{agent}\DxMs (Data)\DataMiner Orchestrator\Logs\Upgrades";
    private const double LabelWidth = 150;
    private const double RowHeight = 86;
    private const double TimelineTop = 42;
    private const double TimelineRightPadding = 40;

    private static readonly Regex s_phaseStart = new(
        @"Starting\s+'([^']+)'\.\s*Total\s+steps:",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex s_phaseEnd = new(
        @"Finished\s+'([^']+)':",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private sealed record UpgradeOption(string DisplayName, string DirectoryName)
    {
        public override string ToString() => DisplayName;
    }
    private sealed record Phase(string Name, DateTime Start, DateTime? End);
    private sealed record NodeTimeline(string NodeName, List<Phase> Phases);

    private AppConfig _appConfig = new();
    private Cluster? _selectedCluster;
    private UpgradeOption? _selectedUpgrade;
    private int _loadVersion;

    public UpgradeView()
    {
        InitializeComponent();
    }

    public void Activate(AppConfig config, Cluster? selectedCluster)
    {
        _appConfig = config;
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

        _selectedCluster = cluster;
        _selectedUpgrade = null;
        ClearTimeline("Loading upgrades...");
        var version = ++_loadVersion;
        var discoveryAgent = cluster.Agents.FirstOrDefault();
        if (discoveryAgent is null)
        {
            UpgradeSelector.ItemsSource = null;
            ClearTimeline("The selected cluster has no nodes.");
            return;
        }

        var options = await Task.Run(() => FindUpgrades(discoveryAgent.Hostname));
        if (version != _loadVersion)
            return;

        UpgradeSelector.ItemsSource = options;
        UpgradeSelector.SelectedIndex = options.Count > 0 ? 0 : -1;
        if (options.Count == 0)
            ClearTimeline($"No upgrades found on {discoveryAgent.Hostname}.");
    }

    private async void UpgradeSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UpgradeSelector.SelectedItem is not UpgradeOption upgrade || _selectedCluster is null)
            return;

        _selectedUpgrade = upgrade;
        var version = ++_loadVersion;
        ClearTimeline("Loading progress logs...");
        var timelines = await Task.Run(() => LoadTimelines(_selectedCluster, upgrade));
        if (version != _loadVersion)
            return;

        RenderTimelines(timelines);
    }

    private static List<UpgradeOption> FindUpgrades(string agent)
    {
        var root = UpgradeRootTemplate.Replace("{agent}", agent, StringComparison.OrdinalIgnoreCase);
        try
        {
            return Directory.Exists(root)
                ? Directory.GetDirectories(root)
                    .Where(directory => File.Exists(IOPath.Combine(directory, "progress.log")))
                    .Select(directory => new UpgradeOption(IOPath.GetFileName(directory), IOPath.GetFileName(directory)))
                    .OrderByDescending(option => option.DisplayName, StringComparer.OrdinalIgnoreCase)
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

    private static List<NodeTimeline> LoadTimelines(Cluster cluster, UpgradeOption upgrade)
    {
        var result = new List<NodeTimeline>();
        foreach (var agent in cluster.Agents)
        {
            var path = IOPath.Combine(
                UpgradeRootTemplate.Replace("{agent}", agent.Hostname, StringComparison.OrdinalIgnoreCase),
                upgrade.DirectoryName,
                "progress.log");

            try
            {
                if (File.Exists(path))
                    result.Add(new NodeTimeline(agent.Hostname, ParseProgressLog(File.ReadLines(path))));
                else
                    result.Add(new NodeTimeline(agent.Hostname, []));
            }
            catch (IOException)
            {
                result.Add(new NodeTimeline(agent.Hostname, []));
            }
            catch (UnauthorizedAccessException)
            {
                result.Add(new NodeTimeline(agent.Hostname, []));
            }
        }

        return result;
    }

    private static List<Phase> ParseProgressLog(IEnumerable<string> lines)
    {
        var phases = new List<Phase>();
        foreach (var line in lines)
        {
            var fields = line.Split('|', 4);
            if (fields.Length < 4 ||
                !DateTime.TryParseExact(fields[1], "yyyy-MM-dd HH:mm:ss.fff",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
                continue;

            var start = s_phaseStart.Match(fields[3]);
            if (start.Success)
            {
                phases.Add(new Phase(start.Groups[1].Value, timestamp, null));
                continue;
            }

            var end = s_phaseEnd.Match(fields[3]);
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

    private void RenderTimelines(List<NodeTimeline> timelines)
    {
        TimelineCanvas.Children.Clear();
        var allPhases = timelines.SelectMany(timeline => timeline.Phases).ToList();
        if (allPhases.Count == 0)
        {
            TimelineCanvas.Width = 600;
            TimelineCanvas.Height = 80;
            UpgradeStatus.Text = "No phases were found in the selected progress logs.";
            return;
        }

        var start = allPhases.Min(phase => phase.Start);
        var end = allPhases.Max(phase => phase.End ?? phase.Start);
        if (end <= start)
            end = start.AddSeconds(1);

        var duration = (end - start).TotalSeconds;
        var scale = Math.Max(1.5, 900 / duration);
        var timelineWidth = Math.Max(900, duration * scale);
        var contentWidth = LabelWidth + timelineWidth + TimelineRightPadding;
        TimelineCanvas.Width = contentWidth;
        TimelineCanvas.Height = TimelineTop + timelines.Count * RowHeight + 20;

        AddText("Timeline", 8, 10, 12, FontWeights.SemiBold, "TextBrush");
        AddText(start.ToString("yyyy-MM-dd HH:mm:ss"), LabelWidth, 10, 11, FontWeights.Normal, "SubtextBrush");
        AddText(end.ToString("HH:mm:ss"), LabelWidth + timelineWidth - 55, 10, 11, FontWeights.Normal, "SubtextBrush");

        for (var i = 0; i < timelines.Count; i++)
        {
            var timeline = timelines[i];
            var y = TimelineTop + i * RowHeight;
            AddText(timeline.NodeName, 12, y + 25, 13, FontWeights.SemiBold, "TextBrush");
            AddLine(LabelWidth, y + 43, LabelWidth + timelineWidth, y + 43, "Surface3Brush", 1);

            foreach (var phase in timeline.Phases.Select((value, index) => (value, index)))
            {
                var x = LabelWidth + (phase.value.Start - start).TotalSeconds * scale;
                var phaseEnd = phase.value.End ?? phase.value.Start.AddSeconds(1);
                var width = Math.Max(5, (phaseEnd - phase.value.Start).TotalSeconds * scale);
                var bar = new Rectangle
                {
                    Width = width,
                    Height = 24,
                    RadiusX = 4,
                    RadiusY = 4,
                    Fill = GetPhaseBrush(phase.index),
                    ToolTip = $"{phase.value.Name}\n{phase.value.Start:yyyy-MM-dd HH:mm:ss.fff} - {(phase.value.End?.ToString("yyyy-MM-dd HH:mm:ss.fff") ?? "running")}",
                };
                Canvas.SetLeft(bar, x);
                Canvas.SetTop(bar, y + 31);
                TimelineCanvas.Children.Add(bar);
                if (width >= 20)
                    AddText(phase.value.Name, x + 6, y + 35, 10, FontWeights.SemiBold, "AccentFgBrush", width - 10);
            }
        }

        UpgradeStatus.Text = $"{timelines.Count} node(s), {allPhases.Count} phase(s).";
    }

    private Brush GetPhaseBrush(int index)
    {
        var key = (index % 3) switch
        {
            0 => "AccentBrush",
            1 => "GreenBrush",
            _ => "OrangeBrush",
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
        TimelineCanvas.Children.Add(block);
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
        TimelineCanvas.Width = 600;
        TimelineCanvas.Height = 80;
        UpgradeStatus.Text = status;
    }
}
