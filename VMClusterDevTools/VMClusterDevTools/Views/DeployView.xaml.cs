using System.IO;
using System.Windows;
using System.Windows.Controls;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools.Views;

public partial class DeployView : UserControl
{
    private AppConfig _appConfig = new();
    private Cluster? _selectedCluster;
    private CancellationTokenSource? _cts;

    public static string LastClusterPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-cluster");
    public static string LastActionsPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-actions");
    public static string LastAgentsPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-agents");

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
        if (_selectedCluster is null)
            return;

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

    private void Log(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => Log(message));
            return;
        }

        OutputLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        OutputLog.ScrollToEnd();
    }

    private void SetStatus(string text, string brushKey = "SubtextBrush")
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetStatus(text, brushKey));
            return;
        }

        StatusText.Text = text;
        if (TryFindResource(brushKey) is System.Windows.Media.Brush brush)
            StatusText.Foreground = brush;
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

    private async void BtnValidate_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCluster is null) { Log("No cluster selected."); return; }

        SetBusy(true);
        _cts = new CancellationTokenSource();
        var service = new DeployService(_appConfig, Log);

        try
        {
            await Task.Run(() => service.ValidateAsync(_selectedCluster, _cts.Token));
        }
        catch (OperationCanceledException)
        {
            Log("Validation cancelled.");
        }
        catch (Exception ex)
        {
            Log($"Validation error: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void BtnExecute_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCluster is null) { Log("No cluster selected."); return; }

        SetBusy(true);
        SetStatus("Starting...");
        _cts = new CancellationTokenSource();
        var service = new DeployService(_appConfig, Log, SetStatus, SetProgress);

        try
        {
            await Task.Run(() => service.ExecuteAsync(_appConfig.Actions, _selectedCluster.Agents, _cts.Token));
            SetStatus("✔ Completed successfully", "GreenBrush");
        }
        catch (OperationCanceledException)
        {
            Log("Execution cancelled.");
            SetStatus("Cancelled", "OrangeBrush");
        }
        catch (Exception ex)
        {
            Log($"Execution error: {ex.Message}");
            SetStatus($"✘ Failed: {ex.Message}", "RedBrush");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        Log("Cancellation requested...");
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        OutputLog.Clear();
        SetStatus("");
    }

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
        if (_selectedCluster is null)
            return;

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
}
