using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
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

        var row = cell.DataContext as AgentConfigRow;
        var text = cell.Column?.Header?.ToString() switch
        {
            "Agent" => row?.AgentName,
            "DataMiner ID" => row?.DataMinerId,
            "Node ID" => row?.NodeId,
            "IP" => row?.IpAddresses,
            "Swarming" => row?.SwarmingEnabled,
            "Database" => row?.DatabaseType,
            "Failover" => row?.Failover,
            "Softlaunch" => row?.Softlaunch,
            "Status" => row?.Status,
            _ => null,
        };

        if (!string.IsNullOrEmpty(text))
        {
            Clipboard.SetText(text);
            ShowCopyToast();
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

    private void ConfigStatus_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 &&
            sender is TextBlock { DataContext: AgentConfigRow row } &&
            row.Status is not ("Loaded" or "Loading..."))
        {
            MessageBox.Show(
                row.Status,
                $"Configuration error: {row.AgentName}",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            e.Handled = true;
        }
    }

    private void StartRefresh(Cluster cluster)
    {
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _configRows.Clear();

        var rows = new List<(Agent Agent, AgentConfigRow Row)>();
        foreach (var agent in cluster.Agents)
        {
            var row = new AgentConfigRow(agent.Hostname);
            _configRows.Add(row);
            rows.Add((agent, row));
        }

        foreach (var (agent, row) in rows)
            _ = Task.Run(() => RefreshAgentAsync(agent, row, cts.Token), cts.Token);
    }

    private async Task RefreshAgentAsync(Agent agent, AgentConfigRow row, CancellationToken ct)
    {
        var info = await _configService.GetAgentConfigAsync(agent.Hostname, ct);
        if (ct.IsCancellationRequested)
            return;

        RunOnUi(() =>
        {
            if (info.Error is not null)
            {
                row.DataMinerId = info.DataMinerId ?? "Unavailable";
                row.NodeId = info.NodeId ?? "Unavailable";
                row.IpAddresses = info.IpAddresses ?? "Unavailable";
                row.SwarmingEnabled = FormatBoolean(info.SwarmingEnabled);
                row.DatabaseType = info.DatabaseType ?? "Unavailable";
                row.Failover = FormatFailover(info.Failover);
                row.Softlaunch = info.Softlaunch ?? "Unavailable";
                row.Status = info.Error;
                return;
            }

            row.DataMinerId = info.DataMinerId ?? "Unavailable";
            row.NodeId = info.NodeId ?? "Unavailable";
            row.IpAddresses = info.IpAddresses ?? "";
            row.SwarmingEnabled = FormatBoolean(info.SwarmingEnabled);
            row.DatabaseType = info.DatabaseType ?? "Unavailable";
            row.Failover = FormatFailover(info.Failover);
            row.Softlaunch = info.Softlaunch ?? "";
            row.Status = "Loaded";
        });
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
        public AgentConfigRow(string agentName)
        {
            AgentName = agentName;
        }

        public string AgentName { get; }
        public string DataMinerId { get => _dataMinerId; set => Set(ref _dataMinerId, value); }
        public string NodeId { get => _nodeId; set => Set(ref _nodeId, value); }
        public string IpAddresses { get => _ipAddresses; set => Set(ref _ipAddresses, value); }
        public string SwarmingEnabled { get => _swarmingEnabled; set => Set(ref _swarmingEnabled, value); }
        public string DatabaseType { get => _databaseType; set => Set(ref _databaseType, value); }
        public string Failover { get => _failover; set => Set(ref _failover, value); }
        public string Softlaunch { get => _softlaunch; set => Set(ref _softlaunch, value); }
        public string Status { get => _status; set => Set(ref _status, value); }

        public event PropertyChangedEventHandler? PropertyChanged;

        private string _dataMinerId = "Loading...";
        private string _nodeId = "Loading...";
        private string _ipAddresses = "Loading...";
        private string _swarmingEnabled = "Loading...";
        private string _databaseType = "Loading...";
        private string _failover = "Loading...";
        private string _softlaunch = "Loading...";
        private string _status = "Loading...";

        private void Set(ref string field, string value, [CallerMemberName] string? propertyName = null)
        {
            if (field == value)
                return;

            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
