using System.IO;
using System.Windows;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools;

public partial class MainWindow : Window
{
    private ClusterConfig _config = new();
    private CancellationTokenSource? _cts;

    private static string ConfigPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");

    public MainWindow()
    {
        InitializeComponent();
        LoadConfig();
    }

    private void LoadConfig()
    {
        try
        {
            _config = ClusterConfig.Load(ConfigPath);
        }
        catch (Exception ex)
        {
            Log($"Failed to load config: {ex.Message}");
            _config = new ClusterConfig();
        }

        AgentList.ItemsSource = _config.Agents;
        ActionList.ItemsSource = _config.Actions;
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
        BtnDeploy.IsEnabled = !busy;
        BtnValidate.IsEnabled = !busy;
        BtnCancel.IsEnabled = busy;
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

    private async void BtnDeploy_Click(object sender, RoutedEventArgs e)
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
            Log("Deploy cancelled.");
        }
        catch (Exception ex)
        {
            Log($"Deploy error: {ex.Message}");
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