using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools.Views;

public partial class DeployView : UserControl
{
    private AppConfig _appConfig = new();
    private Cluster? _selectedCluster;
    private CancellationTokenSource? _cts;
    private string _buildConfiguration = "Debug";

    // Maps agent hostname → its tab TextBox
    private readonly Dictionary<string, TextBox> _agentLogBoxes = new();
    // Maps agent hostname → its TabItem
    private readonly Dictionary<string, TabItem> _agentTabs = new();

    public static string LastClusterPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-cluster");
    public static string LastActionsPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-actions");
    public static string LastAgentsPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-agents");
    public static string LastBuildConfigPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-build-config");

    public event Action<Cluster?>? ClusterChanged;

    public DeployView()
    {
        InitializeComponent();
    }

    public void SetConfig(AppConfig config)
    {
        _appConfig = config;
        ClusterSelector.ItemsSource = _appConfig.Clusters;

        var lastActions = ReadLastActions();
        if (lastActions.Count > 0)
        {
            foreach (var action in _appConfig.Actions)
                action.Enabled = lastActions.Contains(action.Name);
        }

        ActionList.ItemsSource = _appConfig.Actions;

        _buildConfiguration = ReadLastBuildConfiguration();
        ConfigReleaseToggle.IsChecked = _buildConfiguration == "Release";
        ConfigDebugToggle.IsChecked = _buildConfiguration != "Release";

        var lastCluster = ReadLastCluster();
        var toSelect = _appConfig.Clusters.FirstOrDefault(c => c.Name == lastCluster)
                       ?? _appConfig.Clusters.FirstOrDefault();

        if (toSelect is not null)
        {
            ClusterSelector.SelectedItem = null;
            ClusterSelector.SelectedItem = toSelect;
        }
        else
        {
            _selectedCluster = null;
            AgentList.ItemsSource = null;
            ClusterChanged?.Invoke(null);
        }
    }

    private void ClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClusterSelector.SelectedItem is Cluster selected)
        {
            _selectedCluster = selected;
            var lastAgents = ReadLastAgents(_selectedCluster.Name);
            foreach (var agent in _selectedCluster.Agents)
                agent.Enabled = lastAgents.Count == 0 || lastAgents.Contains(agent.Hostname);
            AgentList.ItemsSource = _selectedCluster.Agents;
            SaveLastCluster(_selectedCluster.Name);
        }
        else
        {
            _selectedCluster = null;
            AgentList.ItemsSource = null;
        }

        ClusterChanged?.Invoke(_selectedCluster);
    }

    private void AgentToggle_Changed(object sender, RoutedEventArgs e) => SaveLastAgents();
    private void BtnAgentSelectAll_Click(object sender, RoutedEventArgs e) => SetAllAgents(true);
    private void BtnAgentSelectNone_Click(object sender, RoutedEventArgs e) => SetAllAgents(false);

    private void SetAllAgents(bool enabled)
    {
        if (_selectedCluster is null) return;
        foreach (var agent in _selectedCluster.Agents)
            agent.Enabled = enabled;
        AgentList.ItemsSource = null;
        AgentList.ItemsSource = _selectedCluster.Agents;
        SaveLastAgents();
    }

    private void ActionToggle_Changed(object sender, RoutedEventArgs e) => SaveLastActions();
    private void BtnActionSelectAll_Click(object sender, RoutedEventArgs e) => SetAllActions(true);
    private void BtnActionSelectNone_Click(object sender, RoutedEventArgs e) => SetAllActions(false);

    private void SetAllActions(bool enabled)
    {
        foreach (var action in _appConfig.Actions)
            action.Enabled = enabled;
        ActionList.ItemsSource = null;
        ActionList.ItemsSource = _appConfig.Actions;
        SaveLastActions();
    }

    // ── Tab management ──────────────────────────────────────────────

    private void PrepareAgentTabs(IEnumerable<Agent> agents)
    {
        AgentTabs.Items.Clear();
        _agentLogBoxes.Clear();
        _agentTabs.Clear();

        foreach (var agent in agents)
        {
            var textBox = new TextBox
            {
                IsReadOnly = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Cascadia Mono,Consolas"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                Background = TryFindResource("LogBg") as Brush ?? Brushes.Black,
                Foreground = TryFindResource("LogFg") as Brush ?? Brushes.White,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6),
            };

            var tab = new TabItem
            {
                Header = agent.Hostname,
                Content = textBox,
                Style = TryFindResource("ChromeTabItemStyle") as Style,
            };

            AgentTabs.Items.Add(tab);
            _agentLogBoxes[agent.Hostname] = textBox;
            _agentTabs[agent.Hostname] = tab;
        }

        if (AgentTabs.Items.Count > 0)
            AgentTabs.SelectedIndex = 0;
    }

    private Action<string> GetAgentLogger(Agent agent)
    {
        return message =>
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => GetAgentLogger(agent)(message));
                return;
            }

            if (!_agentLogBoxes.TryGetValue(agent.Hostname, out var box)) return;
            box.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
            box.ScrollToEnd();
        };
    }

    private void UpdateAgentTabHeader(Agent agent, int stepsDone, int totalSteps)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => UpdateAgentTabHeader(agent, stepsDone, totalSteps));
            return;
        }

        if (_agentTabs.TryGetValue(agent.Hostname, out var tab))
            tab.Header = $"{agent.Hostname} {stepsDone}/{totalSteps}";
    }

    private void SetAgentTabComplete(Agent agent, bool success)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetAgentTabComplete(agent, success));
            return;
        }

        if (_agentTabs.TryGetValue(agent.Hostname, out var tab))
            tab.Header = success ? $"{agent.Hostname} ✔" : $"{agent.Hostname} ✘";
    }

    // ── Progress bar ────────────────────────────────────────────────

    private void SetProgress(int current, int total)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetProgress(current, total));
            return;
        }

        DeployProgressBar.Maximum = total > 0 ? total : 1;
        DeployProgressBar.Value = current;
    }

    private void SetBusy(bool busy)
    {
        BtnExecute.IsEnabled = !busy;
        BtnValidate.IsEnabled = !busy;
        BtnCancel.IsEnabled = busy;
        ClusterSelector.IsEnabled = !busy;
        DeployProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!busy) DeployProgressBar.Value = 0;
    }

    // ── Button handlers ─────────────────────────────────────────────

    private async void BtnValidate_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCluster is null) return;

        var enabledAgents = _selectedCluster.Agents.Where(a => a.Enabled).ToList();
        if (enabledAgents.Count == 0) return;

        PrepareAgentTabs(enabledAgents);
        SetBusy(true);
        _cts = new CancellationTokenSource();
        var service = new DeployService(_appConfig, GetAgentLogger, buildConfiguration: _buildConfiguration);

        try
        {
            await Task.Run(() => service.ValidateAsync(_selectedCluster, _cts.Token));
        }
        catch (OperationCanceledException)
        {
            GetAgentLogger(enabledAgents[0])("Validation cancelled.");
        }
        catch (Exception ex)
        {
            GetAgentLogger(enabledAgents[0])($"Validation error: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void BtnExecute_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCluster is null) return;

        var enabledAgents = _selectedCluster.Agents.Where(a => a.Enabled).ToList();
        if (enabledAgents.Count == 0) return;

        PrepareAgentTabs(enabledAgents);
        SetBusy(true);
        _cts = new CancellationTokenSource();

        var service = new DeployService(_appConfig, GetAgentLogger, UpdateAgentTabHeader, SetProgress, SetAgentTabComplete, _buildConfiguration);

        try
        {
            await service.ExecuteAsync(_appConfig.Actions, _selectedCluster.Agents, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            // individual agent tabs already marked ✘ via onAgentComplete callback
        }
        catch (Exception ex)
        {
            foreach (var agent in enabledAgents)
                GetAgentLogger(agent)($"Execution error: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        foreach (var box in _agentLogBoxes.Values)
            box.Clear();
        DeployProgressBar.Value = 0;
    }

    private void BuildConfigurationToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true } radio) return;

        _buildConfiguration = ReferenceEquals(radio, ConfigReleaseToggle) ? "Release" : "Debug";
        SaveLastBuildConfiguration(_buildConfiguration);
    }

    // ── Persistence helpers ──────────────────────────────────────────

    private static string? ReadLastCluster()
    {
        try { return File.Exists(LastClusterPath) ? File.ReadAllText(LastClusterPath).Trim() : null; }
        catch { return null; }
    }

    private static void SaveLastCluster(string name)
    {
        try { File.WriteAllText(LastClusterPath, name); }
        catch { }
    }

    private static HashSet<string> ReadLastAgents(string clusterName)
    {
        var path = LastAgentsPath + "." + clusterName;
        try
        {
            if (!File.Exists(path)) return [];
            return File.ReadAllLines(path).Where(l => !string.IsNullOrWhiteSpace(l)).ToHashSet();
        }
        catch { return []; }
    }

    private void SaveLastAgents()
    {
        if (_selectedCluster is null) return;
        try
        {
            var path = LastAgentsPath + "." + _selectedCluster.Name;
            var enabled = _selectedCluster.Agents.Where(a => a.Enabled).Select(a => a.Hostname);
            File.WriteAllLines(path, enabled);
        }
        catch { }
    }

    private static HashSet<string> ReadLastActions()
    {
        try
        {
            if (!File.Exists(LastActionsPath)) return [];
            return File.ReadAllLines(LastActionsPath).Where(l => !string.IsNullOrWhiteSpace(l)).ToHashSet();
        }
        catch { return []; }
    }

    private void SaveLastActions()
    {
        try
        {
            var enabled = _appConfig.Actions.Where(a => a.Enabled).Select(a => a.Name);
            File.WriteAllLines(LastActionsPath, enabled);
        }
        catch { }
    }

    private static string ReadLastBuildConfiguration()
    {
        try
        {
            var value = File.Exists(LastBuildConfigPath) ? File.ReadAllText(LastBuildConfigPath).Trim() : "Debug";
            return string.Equals(value, "Release", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        }
        catch { return "Debug"; }
    }

    private static void SaveLastBuildConfiguration(string buildConfiguration)
    {
        try { File.WriteAllText(LastBuildConfigPath, buildConfiguration); }
        catch { }
    }
}
