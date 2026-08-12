using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using VMClusterDevTools.Models;
using IOPath = System.IO.Path;

namespace VMClusterDevTools.Views;

public partial class UpgradeView : UserControl
{
    private const string UpgradeRootTemplate = @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner Orchestrator\Logs\Upgrades";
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
    private readonly ScaleTransform _zoomTransform = new(1, 1);
    private List<NodeTimeline>? _renderedTimelines;
    private double _zoom = 1;
    private bool _isPanning;
    private Point _panStartPoint;
    private double _panStartHorizontalOffset;

    public UpgradeView()
    {
        InitializeComponent();
        TimelineCanvas.LayoutTransform = _zoomTransform;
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
        _renderedTimelines = timelines;
        TimelineCanvas.Children.Clear();
        TimelineTextCanvas.Children.Clear();
        TimelineLabelsCanvas.Children.Clear();
        var allPhases = timelines.SelectMany(timeline => timeline.Phases).ToList();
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
        var baseContentWidth = timelineWidth + TimelineRightPadding;
        var renderedContentWidth = baseContentWidth * _zoom;
        TimelineCanvas.Width = baseContentWidth;
        TimelineCanvas.Height = TimelineTop + timelines.Count * RowHeight + 20;
        TimelineTextCanvas.Width = renderedContentWidth;
        TimelineTextCanvas.Height = TimelineCanvas.Height;
        TimelineContentGrid.Width = renderedContentWidth;
        TimelineContentGrid.Height = TimelineCanvas.Height;
        TimelineLabelsCanvas.Width = LabelWidth;
        TimelineLabelsCanvas.Height = TimelineCanvas.Height;

        AddLabelText("Timeline", 8, 10, 12, FontWeights.SemiBold, "TextBrush");
        AddText(start.ToString("yyyy-MM-dd HH:mm:ss"), 0, 10, 11, FontWeights.Normal, "SubtextBrush");
        AddText(end.ToString("HH:mm:ss"), (timelineWidth - 55) * _zoom, 10, 11, FontWeights.Normal, "SubtextBrush");
        AddTimeMarkers(start, end, scale);

        for (var i = 0; i < timelines.Count; i++)
        {
            var timeline = timelines[i];
            var y = TimelineTop + i * RowHeight;
            AddLabelText(timeline.NodeName, 12, y + 25, 13, FontWeights.SemiBold, "TextBrush");
            AddLabelText(FormatNodeDuration(timeline.Phases), 12, y + 44, 10, FontWeights.Normal, "SubtextBrush");
            AddLine(0, y + 43, timelineWidth, y + 43, "Surface3Brush", 1);

            foreach (var phase in timeline.Phases.Select((value, index) => (value, index)))
            {
                var x = (phase.value.Start - start).TotalSeconds * scale;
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
                var renderedWidth = width * _zoom;
                if (renderedWidth >= 14)
                {
                    var durationText = phase.value.End is { } phaseEndTime
                        ? FormatDuration(phaseEndTime - phase.value.Start)
                        : "ongoing";
                    AddPhaseText($"{phase.value.Name} ({durationText})", x * _zoom, y + 31,
                        renderedWidth, GetPhaseBrush(phase.index));
                }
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
        TimelineTextCanvas.Children.Add(block);
    }

    private void AddPhaseText(string text, double left, double top, double width, Brush background)
    {
        var container = new Border
        {
            Width = width,
            Height = 24,
            Padding = new Thickness(6, 0, 6, 0),
            Background = background,
            ClipToBounds = true,
        };
        var block = new TextBlock
        {
            Text = text,
            FontSize = 10,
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

    private static string FormatNodeDuration(List<Phase> phases)
    {
        if (phases.Count == 0)
            return "";

        var start = phases.Min(phase => phase.Start);
        var end = phases.Max(phase => phase.End ?? phase.Start);
        return $"Total: {FormatDuration(end - start)}";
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

    private void SetZoom(double requestedZoom, Point viewportPoint, bool keepAnchor = true)
    {
        var newZoom = Math.Clamp(requestedZoom, 0.25, 20);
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
