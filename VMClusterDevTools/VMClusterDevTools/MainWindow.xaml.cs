using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools;

public partial class MainWindow : Window
{
    private AppConfig _appConfig = new();
    private Cluster? _selectedCluster;
    private CancellationTokenSource? _cts;

    private static string ConfigPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
    private static string LastClusterPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-cluster");
    private static string LastActionsPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-actions");
    private static string LastAgentsPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-agents");
    private static string LastThemePath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-theme");

    private bool _isDarkTheme = true;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    public MainWindow()
    {
        InitializeComponent();
        var theme = ReadLastTheme() == "light" ? "light" : "dark";
        ApplyTheme(theme, updateDwm: false);
        LoadConfig();
    }

    // SourceInitialized fires after WindowChrome has set up the native frame.
    // We read _isDarkTheme which was already set by ApplyTheme in the constructor.
    private void Window_SourceInitialized(object sender, EventArgs e)
    {
        EnableDarkTitleBar(_isDarkTheme);
    }

    private void EnableDarkTitleBar(bool dark)
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        int value = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int));
    }

    private void ApplyTheme(string theme, bool updateDwm = true)
    {
        _isDarkTheme = theme == "dark";
        var uri = new Uri($"Themes/{(theme == "dark" ? "Dark" : "Light")}.xaml", UriKind.Relative);
        var dict = new ResourceDictionary { Source = uri };

        var appDicts = Application.Current.Resources.MergedDictionaries;
        // Replace whichever dictionary is currently a theme (Dark/Light), leaving Shared.xaml untouched
        var existing = appDicts.FirstOrDefault(d =>
            d.Source?.OriginalString.Contains("Dark") == true ||
            d.Source?.OriginalString.Contains("Light") == true);
        if (existing is not null)
            appDicts[appDicts.IndexOf(existing)] = dict;
        else
            appDicts.Add(dict);

        BtnTheme.Content = _isDarkTheme ? "☀" : "🌙";
        BtnTheme.ToolTip = _isDarkTheme ? "Switch to light mode" : "Switch to dark mode";

        if (updateDwm)
            EnableDarkTitleBar(_isDarkTheme);

        SaveLastTheme(theme);
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow(_appConfig, ConfigPath) { Owner = this };
        if (dlg.ShowDialog() == true)
            LoadConfig();
    }

    private void BtnTheme_Click(object sender, RoutedEventArgs e)
        => ApplyTheme(_isDarkTheme ? "light" : "dark");

    private void CaptionBar_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton == System.Windows.Input.MouseButton.Left)
            DragMove();
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void BtnMaxRestore_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        // Compensate for Windows pushing the window 8px beyond screen edges when maximized
        RootGrid.Margin = maximized ? new Thickness(8, 8, 8, 0) : new Thickness(0);
        BtnMaxRestore.Content = maximized ? "❐" : "□";
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
        => Close();

    private static string? ReadLastTheme()
    {
        try { return File.Exists(LastThemePath) ? File.ReadAllText(LastThemePath).Trim() : null; }
        catch { return null; }
    }

    private static void SaveLastTheme(string theme)
    {
        try { File.WriteAllText(LastThemePath, theme); }
        catch { /* best effort */ }
    }

    private void LoadConfig()
    {
        try
        {
            _appConfig = AppConfig.Load(ConfigPath);
        }
        catch (Exception ex)
        {
            Log($"Failed to load config: {ex.Message}");
            _appConfig = new AppConfig();
        }

        ClusterSelector.ItemsSource = _appConfig.Clusters;

        // Restore previously selected actions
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
            ClusterSelector.SelectedItem = toSelect;
    }

    private void ClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClusterSelector.SelectedItem is Cluster selected)
        {
            _selectedCluster = selected;
            // Restore persisted enabled state for this cluster's agents
            var lastAgents = ReadLastAgents(_selectedCluster.Name);
            foreach (var agent in _selectedCluster.Agents)
                agent.Enabled = lastAgents.Count == 0 || lastAgents.Contains(agent.Hostname);
            AgentList.ItemsSource = _selectedCluster.Agents;
            SaveLastCluster(_selectedCluster.Name);
        }
    }

    private static string? ReadLastCluster()
    {
        try { return File.Exists(LastClusterPath) ? File.ReadAllText(LastClusterPath).Trim() : null; }
        catch { return null; }
    }

    private static void SaveLastCluster(string name)
    {
        try { File.WriteAllText(LastClusterPath, name); }
        catch { /* best effort */ }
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
        catch { /* best effort */ }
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
        catch { /* best effort */ }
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
        var service = new DeployService(_appConfig, Log, SetStatus);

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

    private void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        OutputLog.Clear();
        SetStatus("");
    }
}