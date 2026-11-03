using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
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
    private static readonly (string Key, string Label, bool IsMultiValue, bool IsComparable)[] ConfigDefinitions =
    [
        ("ServerVersion", "Server Version", false, true),
        ("WebVersion", "Web Version", false, true),
        ("DataMinerId", "DataMiner ID", false, false),
        ("NodeId", "Node ID", false, false),
        ("IpAddresses", "IP", true, false),
        ("DatabaseType", "Database", false, true),
        ("SwarmingEnabled", "Swarming", false, true),
        ("Failover", "Failover", false, true),
        ("Softlaunch", "Softlaunch", true, true),
        ("DxMs", "DxMs", true, true),
        ("Status", "Status", false, true),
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
            try
            {
                Clipboard.SetText(text);
                ShowCopyToast();
            }
            catch (ExternalException ex)
            {
                MessageBox.Show(
                    $"Could not copy the value because the Windows clipboard is unavailable.\n\n{ex.Message}",
                    "Copy value",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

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
        foreach (var agent in agents)
        {
            ConfigTable.Columns.Add(new DataGridTemplateColumn
            {
                Header = agent.Hostname,
                Width = DataGridLength.SizeToCells,
                CellTemplate = CreateConfigValueTemplate(agent.Hostname),
            });
        }

        var rows = new Dictionary<string, AgentConfigRow>(StringComparer.Ordinal);
        foreach (var definition in ConfigDefinitions)
        {
            rows[definition.Key] = new AgentConfigRow(
                definition.Key,
                definition.Label,
                definition.IsMultiValue,
                definition.IsComparable,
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

    private static DataTemplate CreateConfigValueTemplate(string agentName)
    {
        var textBlock = new FrameworkElementFactory(typeof(ConfigValueTextBlock));
        textBlock.SetBinding(
            ConfigValueTextBlock.ConfigValueProperty,
            new Binding($"Values[{agentName}]"));

        return new DataTemplate { VisualTree = textBlock };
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
        rows["ServerVersion"].SetValue(agentName, info.ServerVersion ?? "Unavailable");
        rows["WebVersion"].SetValue(agentName, info.WebVersion ?? "Unavailable");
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

            child = child switch
            {
                Visual => VisualTreeHelper.GetParent(child),
                FrameworkContentElement contentElement => contentElement.Parent,
                _ => null,
            };
        }

        return null;
    }

    private sealed class AgentConfigRow : INotifyPropertyChanged
    {
        public AgentConfigRow(
            string key,
            string label,
            bool isMultiValue,
            bool isComparable,
            IEnumerable<string> agentNames)
        {
            Key = key;
            Label = label;
            IsMultiValue = isMultiValue;
            IsComparable = isComparable;
            foreach (var agentName in agentNames)
                Values[agentName] = new ConfigValue("Loading...", IsMultiValue);
        }

        public string Key { get; }
        public string Label { get; }
        public bool IsMultiValue { get; }
        public bool IsComparable { get; }
        public Dictionary<string, ConfigValue> Values { get; } = new(StringComparer.Ordinal);

        public event PropertyChangedEventHandler? PropertyChanged;

        public string? GetValue(string? agentName) =>
            agentName is not null && Values.TryGetValue(agentName, out var value) ? value.Value : null;

        public void SetValue(string agentName, string value)
        {
            if (!Values.TryGetValue(agentName, out var cell) || cell.Value == value)
                return;

            cell.Value = value;
            RecalculateDifferences();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Values)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs($"Values[{agentName}]"));
        }

        private void RecalculateDifferences()
        {
            if (!IsComparable || Values.Count < 2 || Values.Values.Any(cell => cell.Value == "Loading..."))
            {
                foreach (var cell in Values.Values)
                    cell.UpdateDifference(false, []);

                return;
            }

            if (!IsMultiValue)
            {
                var isDifferent = Values.Values.Select(cell => cell.Value).Distinct(StringComparer.Ordinal).Skip(1).Any();
                foreach (var cell in Values.Values)
                    cell.UpdateDifference(isDifferent, []);

                return;
            }

            var occurrenceCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var cell in Values.Values)
            {
                foreach (var line in GetLines(cell.Value).Distinct(StringComparer.Ordinal))
                    occurrenceCounts[line] = occurrenceCounts.GetValueOrDefault(line) + 1;
            }

            foreach (var cell in Values.Values)
            {
                cell.UpdateDifference(
                    false,
                    GetLines(cell.Value).Where(line => occurrenceCounts.GetValueOrDefault(line) < Values.Count));
            }
        }

        private static IEnumerable<string> GetLines(string value) =>
            value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public sealed class ConfigValue : INotifyPropertyChanged
    {
        private string _value;
        private bool _isDifferent;

        public ConfigValue(string value, bool isMultiValue)
        {
            _value = value;
            IsMultiValue = isMultiValue;
        }

        public string Value
        {
            get => _value;
            set
            {
                if (_value == value)
                    return;

                _value = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        }

        public bool IsDifferent => _isDifferent;
        public bool IsMultiValue { get; }
        public HashSet<string> DifferentLines { get; } = new(StringComparer.Ordinal);

        public event PropertyChangedEventHandler? PropertyChanged;

        public void UpdateDifference(bool isDifferent, IEnumerable<string> differentLines)
        {
            var lines = differentLines.ToHashSet(StringComparer.Ordinal);
            if (_isDifferent == isDifferent && DifferentLines.SetEquals(lines))
                return;

            _isDifferent = isDifferent;
            DifferentLines.Clear();
            DifferentLines.UnionWith(lines);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    public sealed class ConfigValueTextBlock : TextBlock
    {
        private ConfigValue? _observedValue;

        public static readonly DependencyProperty ConfigValueProperty = DependencyProperty.Register(
            nameof(ConfigValue),
            typeof(ConfigValue),
            typeof(ConfigValueTextBlock),
            new PropertyMetadata(null, OnConfigValueChanged));

        public ConfigValue? ConfigValue
        {
            get => (ConfigValue?)GetValue(ConfigValueProperty);
            set => SetValue(ConfigValueProperty, value);
        }

        public ConfigValueTextBlock()
        {
            Padding = new Thickness(6, 3, 6, 3);
            VerticalAlignment = VerticalAlignment.Center;
            TextWrapping = TextWrapping.Wrap;
        }

        private void ConfigValue_PropertyChanged(object? sender, PropertyChangedEventArgs e) => UpdateDisplay();

        private static void OnConfigValueChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
        {
            var textBlock = (ConfigValueTextBlock)dependencyObject;
            if (textBlock._observedValue is not null)
                textBlock._observedValue.PropertyChanged -= textBlock.ConfigValue_PropertyChanged;

            textBlock._observedValue = e.NewValue as ConfigValue;
            if (textBlock._observedValue is not null)
                textBlock._observedValue.PropertyChanged += textBlock.ConfigValue_PropertyChanged;

            textBlock.UpdateDisplay();
        }

        private void UpdateDisplay()
        {
            Inlines.Clear();
            ClearValue(ForegroundProperty);
            FontWeight = FontWeights.Normal;
            TextDecorations = null;
            ToolTip = null;

            if (ConfigValue is null)
                return;

            var differenceBrush = TryFindResource("RedBrush") as Brush;
            if (!ConfigValue.IsMultiValue)
            {
                Text = ConfigValue.Value;
                if (!ConfigValue.IsDifferent)
                    return;

                Foreground = differenceBrush;
                FontWeight = FontWeights.SemiBold;
                TextDecorations = System.Windows.TextDecorations.Underline;
                ToolTip = "This value differs across the cluster";
                return;
            }

            Text = string.Empty;
            var lines = ConfigValue.Value.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var isDifferent = ConfigValue.DifferentLines.Contains(line.Trim());
                var run = new Run(line);
                if (isDifferent)
                {
                    run.Foreground = differenceBrush;
                    run.FontWeight = FontWeights.SemiBold;
                    run.TextDecorations = System.Windows.TextDecorations.Underline;
                    run.ToolTip = "This value is not present on every cluster node";
                }

                Inlines.Add(run);
                if (i < lines.Length - 1)
                    Inlines.Add(new LineBreak());
            }
        }
    }
}
