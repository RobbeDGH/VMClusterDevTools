using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools.Views;

public partial class HealthView : UserControl
{
    private static readonly HealthCheckTarget[] ProcessTargets =
    [
        new HealthCheckTarget { DisplayName = "SLDataMiner", Kind = HealthCheckKind.Process, Target = "SLDataMiner.exe" },
        new HealthCheckTarget { DisplayName = "SLNet", Kind = HealthCheckKind.Process, Target = "SLNet.exe" },
        new HealthCheckTarget { DisplayName = "DataMiner Orchestrator", Kind = HealthCheckKind.Service, Target = "DataMiner Orchestrator" },
    ];

    private static readonly TimeSpan CrashDumpWindow = TimeSpan.FromHours(1);

    private HealthService _healthService = new(new AppConfig());
    private AppConfig _appConfig = new();
    public event Action<Cluster?>? ClusterChanged;
    private CancellationTokenSource? _cts;

    public HealthView()
    {
        InitializeComponent();
    }

    public void Activate(AppConfig config, Cluster? selectedCluster)
    {
        _appConfig = config;
        _healthService = new HealthService(config);
        HealthClusterSelector.ItemsSource = _appConfig.Clusters;

        var toSelect = selectedCluster ?? _appConfig.Clusters.FirstOrDefault();
        if (toSelect is not null)
        {
            HealthClusterSelector.SelectedItem = null;
            HealthClusterSelector.SelectedItem = toSelect;
        }
        else
        {
            HealthClusterSelector.SelectedItem = null;
            HealthCardsPanel.Items.Clear();
        }
    }

    private void HealthClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HealthClusterSelector.SelectedItem is Cluster cluster)
        {
            ClusterChanged?.Invoke(cluster);
            StartRefresh(cluster);
        }
    }

    private void BtnRefreshHealth_Click(object sender, RoutedEventArgs e)
    {
        if (HealthClusterSelector.SelectedItem is Cluster cluster)
            StartRefresh(cluster);
    }

    private void StartRefresh(Cluster cluster)
    {
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;

        HealthCardsPanel.Items.Clear();

        var cards = new List<(Agent Agent, AgentHealthCard Card)>();
        foreach (var agent in cluster.Agents)
        {
            var card = BuildAgentCard(agent);
            HealthCardsPanel.Items.Add(card.Root);
            cards.Add((agent, card));
        }

        foreach (var (agent, card) in cards)
            _ = Task.Run(() => RefreshAgentAsync(agent, card, cts.Token), cts.Token);
    }

    // ── Background refresh ──────────────────────────────────────────

    private async Task RefreshAgentAsync(Agent agent, AgentHealthCard card, CancellationToken ct)
    {
        var anyDown = false;
        var anyWarning = false;

        var processTasks = card.ProcessIndicators
            .Select(async item => (item, Result: await _healthService.CheckTargetAsync(agent.Hostname, item.Target, ct)))
            .ToArray();
        var pingTask = _healthService.CheckPingAsync(agent.Hostname, ct);
        var crashDumpTask = _healthService.GetRecentCrashDumpsAsync(agent.Hostname, CrashDumpWindow, ct);
        var apiGatewayHealthTask = _healthService.CheckApiGatewayHealthAsync(agent.Hostname, ct);
        var apiGatewayRootTask = _healthService.CheckApiGatewayRootAsync(agent.Hostname, ct);

        var processResults = await Task.WhenAll(processTasks);
        foreach (var (item, result) in processResults)
        {
            if (ct.IsCancellationRequested) return;

            bool? ok = result.Error is not null ? null : result.IsRunning;
            if (ok == false) anyDown = true;
            else if (ok is null) anyWarning = true;

            RunOnUi(() => item.Indicator.SetResult(ok, result.Error));
        }

        var pingStatus = await pingTask;
        if (ct.IsCancellationRequested) return;

        if (pingStatus.IsReachable == false) anyDown = true;
        else if (pingStatus.IsReachable is null) anyWarning = true;

        RunOnUi(() => card.PingIndicator.SetResult(pingStatus.IsReachable, pingStatus.Detail));

        if (ct.IsCancellationRequested) return;

        List<CrashDumpInfo>? crashDumps = null;
        string? crashDumpError = null;
        try
        {
            crashDumps = await crashDumpTask;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            crashDumpError = ex.Message;
        }

        if (ct.IsCancellationRequested) return;

        if (crashDumpError is not null)
        {
            RunOnUi(() =>
            {
                card.CrashDumpIndicator.SetResult(null, crashDumpError);
                card.CrashDumpText.Text = "Could not check crash dumps.";
            });
            anyWarning = true;
        }
        else
        {
            RunOnUi(() =>
            {
                if (crashDumps!.Count == 0)
                {
                    card.CrashDumpIndicator.SetResult(true);
                    card.CrashDumpText.Text = "None in the last hour.";
                }
                else
                {
                    card.CrashDumpIndicator.SetResult(false);
                    card.CrashDumpText.Text = string.Join(
                        Environment.NewLine,
                        crashDumps.Select(d => $"{d.ProcessName} — {d.Timestamp:HH:mm:ss}"));
                }
            });

            if (crashDumps!.Count > 0) anyWarning = true;
        }

        if (ct.IsCancellationRequested) return;

        var apiGatewayStatuses = await Task.WhenAll(apiGatewayRootTask, apiGatewayHealthTask);
        foreach (var (indicator, status) in card.WebIndicators.Zip(apiGatewayStatuses))
        {
            if (ct.IsCancellationRequested) return;

            RunOnUi(() => indicator.SetResult(status.Healthy, status.Detail));

            if (!status.Healthy) anyDown = true;
        }

        RunOnUi(() => card.Overall.SetResult(anyDown ? false : anyWarning ? null : true));
    }

    private void RunOnUi(Action action)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(action);
            return;
        }

        action();
    }

    // ── Card construction ───────────────────────────────────────────

    private AgentHealthCard BuildAgentCard(Agent agent)
    {
        var overall = new StatusIndicator(this, size: 14);

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var hostText = new TextBlock { Text = agent.Hostname, FontSize = 14, FontWeight = FontWeights.SemiBold };
        hostText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        DockPanel.SetDock(overall.Container, Dock.Right);
        header.Children.Add(overall.Container);
        header.Children.Add(hostText);

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(Separator());
        stack.Children.Add(SectionHeader("Processes"));

        var processIndicators = new List<(HealthCheckTarget Target, StatusIndicator Indicator)>();
        foreach (var target in ProcessTargets)
        {
            var indicator = new StatusIndicator(this, size: 12);
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            DockPanel.SetDock(indicator.Container, Dock.Left);
            row.Children.Add(indicator.Container);

            var label = new TextBlock { Text = target.DisplayName, VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            row.Children.Add(label);

            stack.Children.Add(row);
            processIndicators.Add((target, indicator));
        }

        stack.Children.Add(Separator());
        stack.Children.Add(CrashDumpSectionHeader(agent.Hostname));

        var crashDumpIndicator = new StatusIndicator(this, size: 12);
        var crashDumpRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        DockPanel.SetDock(crashDumpIndicator.Container, Dock.Left);
        crashDumpRow.Children.Add(crashDumpIndicator.Container);
        var crashDumpText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        crashDumpText.SetResourceReference(TextBlock.ForegroundProperty, "SubtextBrush");
        crashDumpRow.Children.Add(crashDumpText);
        stack.Children.Add(crashDumpRow);

        stack.Children.Add(Separator());
        stack.Children.Add(SectionHeader("Network"));

        var pingIndicator = new StatusIndicator(this, size: 12);
        stack.Children.Add(CreateStatusRow(pingIndicator, "Ping"));

        var webIndicators = new List<StatusIndicator>();
        foreach (var label in new[] { "Root", "/apigateway/health" })
        {
            var indicator = new StatusIndicator(this, size: 12);
            stack.Children.Add(CreateStatusRow(indicator, label));
            webIndicators.Add(indicator);
        }

        var root = new Border
        {
            Width = 300,
            Margin = new Thickness(0, 0, 12, 12),
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = stack,
        };
        root.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        root.SetResourceReference(Border.BorderBrushProperty, "Surface2Brush");

        return new AgentHealthCard
        {
            Root = root,
            Overall = overall,
            PingIndicator = pingIndicator,
            ProcessIndicators = processIndicators,
            CrashDumpIndicator = crashDumpIndicator,
            CrashDumpText = crashDumpText,
            WebIndicators = webIndicators,
        };
    }

    private static DockPanel CreateStatusRow(StatusIndicator indicator, string label)
    {
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        DockPanel.SetDock(indicator.Container, Dock.Left);
        row.Children.Add(indicator.Container);

        var labelText = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        labelText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        row.Children.Add(labelText);
        return row;
    }

    private static Border Separator()
    {
        var sep = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8) };
        sep.SetResourceReference(Border.BackgroundProperty, "Surface2Brush");
        return sep;
    }

    private static TextBlock SectionHeader(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4),
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "SubtextBrush");
        return tb;
    }

    private DockPanel CrashDumpSectionHeader(string hostname)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var label = SectionHeader("Crash Dumps (last hour)");

        var button = new Button
        {
            Content = "\uE8B7",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 13,
            Width = 24,
            Height = 22,
            Padding = new Thickness(0),
            Margin = new Thickness(4, -4, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ToolTip = "Open crash dump folder",
            Tag = hostname,
        };
        button.SetResourceReference(Control.ForegroundProperty, "SubtextBrush");
        button.Click += CrashDumpFolder_Click;

        DockPanel.SetDock(button, Dock.Right);
        header.Children.Add(button);
        header.Children.Add(label);
        return header;
    }

    private void CrashDumpFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hostname })
            return;

        var path = $@"\\{hostname}\C$\Skyline DataMiner\Logging\CrashDump";
        Process.Start(new ProcessStartInfo("explorer.exe", path));
    }

    private sealed class AgentHealthCard
    {
        public required Border Root { get; init; }
        public required StatusIndicator Overall { get; init; }
        public required StatusIndicator PingIndicator { get; init; }
        public required List<(HealthCheckTarget Target, StatusIndicator Indicator)> ProcessIndicators { get; init; }
        public required StatusIndicator CrashDumpIndicator { get; init; }
        public required TextBlock CrashDumpText { get; init; }
        public required List<StatusIndicator> WebIndicators { get; init; }
    }

    /// <summary>
    /// A small UI element that shows a spinning "loading" indicator until <see cref="SetResult"/> is called,
    /// at which point it swaps to a check / cross / warning glyph.
    /// </summary>
    private sealed class StatusIndicator
    {
        private readonly Path _spinner;
        private readonly TextBlock _resultIcon;

        public Grid Container { get; }

        public StatusIndicator(FrameworkElement owner, double size)
        {
            _spinner = CreateSpinner(size);
            _resultIcon = new TextBlock
            {
                FontWeight = FontWeights.Bold,
                FontSize = size,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Visibility = Visibility.Collapsed,
            };

            Container = new Grid
            {
                Width = size + 4,
                Height = size + 4,
                Margin = new Thickness(0, 0, 8, 0),
            };
            Container.Children.Add(_spinner);
            Container.Children.Add(_resultIcon);
        }

        /// <summary>ok = true (running/healthy), false (down/unhealthy), null (could not be determined).</summary>
        public void SetResult(bool? ok, string? tooltip = null)
        {
            _spinner.Visibility = Visibility.Collapsed;
            _resultIcon.Visibility = Visibility.Visible;
            _resultIcon.Text = ok switch { true => "\u2714", false => "\u2718", null => "\u26A0" };
            var brushKey = ok switch { true => "GreenBrush", false => "RedBrush", null => "OrangeBrush" };
            _resultIcon.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            Container.ToolTip = tooltip;
        }

        private static Path CreateSpinner(double size)
        {
            var path = new Path
            {
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                Data = Geometry.Parse("M 8,1 A 7,7 0 1 1 1,8"),
                StrokeThickness = 2,
                RenderTransformOrigin = new Point(0.5, 0.5),
            };
            path.SetResourceReference(Shape.StrokeProperty, "AccentBrush");

            var rotate = new RotateTransform(0);
            path.RenderTransform = rotate;

            var animation = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            rotate.BeginAnimation(RotateTransform.AngleProperty, animation);

            return path;
        }
    }
}
