using System.Windows;
using System.Windows.Controls;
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
                card.Status.Text = info.Error;
                card.Status.SetResourceReference(TextBlock.ForegroundProperty, "RedBrush");
                return;
            }

            card.DataMinerId.Text = info.DataMinerId ?? "Unavailable";
            card.NodeId.Text = info.NodeId ?? "Unavailable";
            card.Status.Text = "Loaded";
            card.Status.SetResourceReference(TextBlock.ForegroundProperty, "GreenBrush");
        });
    }

    private AgentConfigCard BuildAgentCard(Agent agent)
    {
        var name = ValueText(agent.Hostname);
        var dataMinerId = ValueText("Loading...");
        var nodeId = ValueText("Loading...");
        var status = ValueText("Loading...", "SubtextBrush");

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        row.Children.Add(name);
        Grid.SetColumn(dataMinerId, 1);
        row.Children.Add(dataMinerId);
        Grid.SetColumn(nodeId, 2);
        row.Children.Add(nodeId);
        Grid.SetColumn(status, 3);
        row.Children.Add(status);

        var root = new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row,
        };
        root.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        root.SetResourceReference(Border.BorderBrushProperty, "Surface2Brush");

        return new AgentConfigCard
        {
            Root = root,
            DataMinerId = dataMinerId,
            NodeId = nodeId,
            Status = status,
        };
    }

    private TextBlock ValueText(string text, string? brush = "TextBrush")
    {
        var textBlock = new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        if (brush is not null)
            textBlock.SetResourceReference(TextBlock.ForegroundProperty, brush);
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
        public required TextBlock Status { get; init; }
    }
}
