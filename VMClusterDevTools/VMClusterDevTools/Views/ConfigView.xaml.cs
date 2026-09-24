using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools.Views;

public partial class ConfigView : UserControl
{
    private AppConfig _appConfig = new();
    private ConfigService _configService = new(new AppConfig());
    private CancellationTokenSource? _cts;

    public event Action<Cluster?>? ClusterChanged;

    public ConfigView()
    {
        InitializeComponent();
    }

    public void Activate(AppConfig config, Cluster? selectedCluster)
    {
        _appConfig = config;
        _configService = new ConfigService(config);
        ConfigClusterSelector.ItemsSource = _appConfig.Clusters;

        var toSelect = selectedCluster ?? _appConfig.Clusters.FirstOrDefault();
        ConfigClusterSelector.SelectedItem = null;
        ConfigClusterSelector.SelectedItem = toSelect;
        if (toSelect is null)
            ConfigCardsPanel.Items.Clear();
    }

    private void ConfigClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ConfigClusterSelector.SelectedItem is Cluster cluster)
        {
            ClusterChanged?.Invoke(cluster);
            StartRefresh(cluster);
        }
    }

    private void BtnRefreshConfig_Click(object sender, RoutedEventArgs e)
    {
        if (ConfigClusterSelector.SelectedItem is Cluster cluster)
            StartRefresh(cluster);
    }

    private void StartRefresh(Cluster cluster)
    {
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        ConfigCardsPanel.Items.Clear();

        var cards = new List<(Agent Agent, AgentConfigCard Card)>();
        foreach (var agent in cluster.Agents)
        {
            var card = BuildAgentCard(agent);
            ConfigCardsPanel.Items.Add(card.Root);
            cards.Add((agent, card));
        }

        foreach (var (agent, card) in cards)
            _ = Task.Run(() => RefreshAgentAsync(agent, card, cts.Token), cts.Token);
    }

    private async Task RefreshAgentAsync(Agent agent, AgentConfigCard card, CancellationToken ct)
    {
        var info = await _configService.GetAgentConfigAsync(agent.Hostname, ct);
        if (ct.IsCancellationRequested)
            return;

        RunOnUi(() =>
        {
            if (info.Error is not null)
            {
                card.DataMinerId.Text = "Unavailable";
                card.NodeId.Text = "Unavailable";
                card.Error.Text = info.Error;
                card.Error.Visibility = Visibility.Visible;
                return;
            }

            card.DataMinerId.Text = info.DataMinerId ?? "Unavailable";
            card.NodeId.Text = info.NodeId ?? "Unavailable";
        });
    }

    private AgentConfigCard BuildAgentCard(Agent agent)
    {
        var name = ValueText(agent.Hostname);
        var dataMinerId = ValueText("Loading...");
        var nodeId = ValueText("Loading...");
        var error = ValueText("", "RedBrush");
        error.Visibility = Visibility.Collapsed;

        var stack = new StackPanel();
        stack.Children.Add(name);
        stack.Children.Add(Separator());
        stack.Children.Add(SectionHeader("DataMiner ID"));
        stack.Children.Add(dataMinerId);
        stack.Children.Add(SectionHeader("Node ID"));
        stack.Children.Add(nodeId);
        stack.Children.Add(error);

        var root = new Border
        {
            Width = 360,
            Margin = new Thickness(0, 0, 12, 12),
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = stack,
        };
        root.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        root.SetResourceReference(Border.BorderBrushProperty, "Surface2Brush");

        return new AgentConfigCard
        {
            Root = root,
            DataMinerId = dataMinerId,
            NodeId = nodeId,
            Error = error,
        };
    }

    private TextBlock ValueText(string text, string? brush = "TextBrush")
    {
        var textBlock = new TextBlock
        {
            Text = text,
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap,
        };
        if (brush is not null)
            textBlock.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return textBlock;
    }

    private static Border Separator()
    {
        var separator = new Border { Height = 1, Margin = new Thickness(0, 2, 0, 8) };
        separator.SetResourceReference(Border.BackgroundProperty, "Surface2Brush");
        return separator;
    }

    private static TextBlock SectionHeader(string text)
    {
        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 3),
        };
        textBlock.SetResourceReference(TextBlock.ForegroundProperty, "SubtextBrush");
        return textBlock;
    }

    private void RunOnUi(Action action)
    {
        if (Dispatcher.CheckAccess())
            action();
        else
            Dispatcher.Invoke(action);
    }

    private sealed class AgentConfigCard
    {
        public required Border Root { get; init; }
        public required TextBlock DataMinerId { get; init; }
        public required TextBlock NodeId { get; init; }
        public required TextBlock Error { get; init; }
    }
}
