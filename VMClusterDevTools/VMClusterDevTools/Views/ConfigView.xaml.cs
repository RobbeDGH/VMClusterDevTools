using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools.Views;

public partial class ConfigView : UserControl
{
    private AppConfig _appConfig = new();
    private ConfigService _configService = new(new AppConfig());
    private CancellationTokenSource? _cts;
    private readonly ObservableCollection<AgentConfigRow> _configRows = [];
    private readonly DispatcherTimer _copyToastTimer;
    private static readonly (string Key, string Label)[] ConfigDefinitions =
    [
        ("DataMinerId", "DataMiner ID"),
        ("NodeId", "Node ID"),
        ("IpAddresses", "IP"),
        ("DatabaseType", "Database"),
        ("SwarmingEnabled", "Swarming"),
        ("Failover", "Failover"),
        ("Softlaunch", "Softlaunch"),
        ("DxMs", "DxMs"),
        ("Status", "Status"),
    ];

    public event Action<Cluster?>? ClusterChanged;

    public ConfigView()
    {
        InitializeComponent();
        ConfigTable.ItemsSource = _configRows;
        _copyToastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _copyToastTimer.Tick += CopyToastTimer_Tick;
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
            _configRows.Clear();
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

    private void ConfigTable_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (FindVisualParent<DataGridCell>(e.OriginalSource as DependencyObject) is not { } cell)
            return;

        if (cell.DataContext is not AgentConfigRow row)
            return;

        var columnName = cell.Column?.Header?.ToString();
        var text = columnName == "Config" ? row.Label : row.GetValue(columnName);

        if (!string.IsNullOrEmpty(text))
        {
            Clipboard.SetText(text);
            ShowCopyToast();

            if (e.ClickCount == 2 && row.Key == "Status" && text is not ("Loaded" or "Loading..."))
            {
                MessageBox.Show(
                    text,
                    $"Configuration error: {columnName}",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                e.Handled = true;
            }
        }
    }

    private void ShowCopyToast()
    {
        _copyToastTimer.Stop();
        CopyToast.Visibility = Visibility.Visible;
        _copyToastTimer.Start();
    }

    private void CopyToastTimer_Tick(object? sender, EventArgs e)
    {
        _copyToastTimer.Stop();
        CopyToast.Visibility = Visibility.Collapsed;
    }

    private void StartRefresh(Cluster cluster)
    {
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _configRows.Clear();

        while (ConfigTable.Columns.Count > 1)
            ConfigTable.Columns.RemoveAt(ConfigTable.Columns.Count - 1);

        var agents = cluster.Agents.ToArray();
        var cellStyle = (Style)ConfigTable.Resources["ConfigTableMultilineTextStyle"];
        foreach (var agent in agents)
        {
            ConfigTable.Columns.Add(new DataGridTextColumn
            {
                Header = agent.Hostname,
                Binding = new Binding($"Values[{agent.Hostname}]"),
                Width = DataGridLength.SizeToCells,
                ElementStyle = cellStyle,
            });
        }

        var rows = new Dictionary<string, AgentConfigRow>(StringComparer.Ordinal);
        foreach (var definition in ConfigDefinitions)
        {
            rows[definition.Key] = new AgentConfigRow(
                definition.Key,
                definition.Label,
                agents.Select(agent => agent.Hostname));
        }

        foreach (var definition in ConfigDefinitions)
        {
            var row = rows[definition.Key];
            _configRows.Add(row);
        }

        foreach (var agent in agents)
            _ = Task.Run(() => RefreshAgentAsync(agent, rows, cts.Token), cts.Token);
    }

    private async Task RefreshAgentAsync(
        Agent agent,
        IReadOnlyDictionary<string, AgentConfigRow> rows,
        CancellationToken ct)
    {
        var info = await _configService.GetAgentConfigAsync(agent.Hostname, ct);
        if (ct.IsCancellationRequested)
            return;

        RunOnUi(() =>
        {
            if (info.Error is not null)
            {
                SetAgentValue(rows, agent.Hostname, info, info.Error);
                return;
            }

            SetAgentValue(rows, agent.Hostname, info, "Loaded");
        });
    }

    private static void SetAgentValue(
        IReadOnlyDictionary<string, AgentConfigRow> rows,
        string agentName,
        AgentConfigInfo info,
        string status)
    {
        rows["DataMinerId"].SetValue(agentName, info.DataMinerId ?? "Unavailable");
        rows["NodeId"].SetValue(agentName, info.NodeId ?? "Unavailable");
        rows["IpAddresses"].SetValue(agentName, info.IpAddresses ?? "Unavailable");
        rows["DatabaseType"].SetValue(agentName, info.DatabaseType ?? "Unavailable");
        rows["SwarmingEnabled"].SetValue(agentName, FormatBoolean(info.SwarmingEnabled));
        rows["Failover"].SetValue(agentName, FormatFailover(info.Failover));
        rows["Softlaunch"].SetValue(agentName, info.Softlaunch ?? (info.Error is null ? "" : "Unavailable"));
        rows["DxMs"].SetValue(agentName, info.DxMs ?? (info.Error is null ? "" : "Unavailable"));
        rows["Status"].SetValue(agentName, status);
    }

    private void RunOnUi(Action action)
    {
        if (Dispatcher.CheckAccess())
            action();
        else
            Dispatcher.Invoke(action);
    }

    private static string FormatBoolean(bool? value) => value switch
    {
        true => "\u2714",
        false => "\u2718",
        _ => "Unavailable",
    };

    private static string FormatFailover(string? value) =>
        string.Equals(value, "False", StringComparison.OrdinalIgnoreCase) ? "\u2718" : value ?? "Unavailable";

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match)
                return match;

            child = VisualTreeHelper.GetParent(child);
        }

        return null;
    }

    private sealed class AgentConfigRow : INotifyPropertyChanged
    {
        public AgentConfigRow(string key, string label, IEnumerable<string> agentNames)
        {
            Key = key;
            Label = label;
            foreach (var agentName in agentNames)
                Values[agentName] = "Loading...";
        }

        public string Key { get; }
        public string Label { get; }
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public event PropertyChangedEventHandler? PropertyChanged;

        public string? GetValue(string? agentName) =>
            agentName is not null && Values.TryGetValue(agentName, out var value) ? value : null;

        public void SetValue(string agentName, string value)
        {
            if (Values.TryGetValue(agentName, out var existing) && existing == value)
                return;

            Values[agentName] = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Values)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs($"Values[{agentName}]"));
        }
    }
}
