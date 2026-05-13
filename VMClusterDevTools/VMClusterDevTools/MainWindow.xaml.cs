using System.IO;
using System.Windows;
using System.Windows.Controls;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools;

public partial class MainWindow : Window
{
    private AppConfig _appConfig = new();
    private ClusterConfig _config = new();
    private CancellationTokenSource? _cts;

    private static string ConfigPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
    private static string LastClusterPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".last-cluster");

    public MainWindow()
    {
        InitializeComponent();
        LoadConfig();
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

        // Select last used cluster, or the only one, or the first
        var lastCluster = ReadLastCluster();
        var toSelect = _appConfig.Clusters.FirstOrDefault(c => c.Name == lastCluster)
                       ?? _appConfig.Clusters.FirstOrDefault();
        if (toSelect is not null)
            ClusterSelector.SelectedItem = toSelect;
    }

    private void ClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClusterSelector.SelectedItem is ClusterConfig selected)
        {
            _config = selected;
            AgentList.ItemsSource = _config.Agents;
            ActionList.ItemsSource = _config.Actions;
            SaveLastCluster(_config.Name);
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

    private void SetBusy(bool busy)
    {
        BtnExecute.IsEnabled = !busy;
        BtnValidate.IsEnabled = !busy;
        BtnCancel.IsEnabled = busy;
        ClusterSelector.IsEnabled = !busy;
    }

    private async void BtnValidate_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        _cts = new CancellationTokenSource();
        var service = new DeployService(_config, Log);

        try
        {
            await Task.Run(() => service.ValidateAsync(_cts.Token));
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
        SetBusy(true);
        _cts = new CancellationTokenSource();
        var service = new DeployService(_config, Log);

        try
        {
            await Task.Run(() => service.ExecuteAsync(_config.Actions, _config.Agents, _cts.Token));
        }
        catch (OperationCanceledException)
        {
            Log("Execution cancelled.");
        }
        catch (Exception ex)
        {
            Log($"Execution error: {ex.Message}");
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
}