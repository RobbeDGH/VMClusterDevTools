using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;
using VMClusterDevTools.Views;

namespace VMClusterDevTools;

public partial class MainWindow : Window
{
    private AppConfig _appConfig = new();
    private Cluster? _selectedCluster;
    private Exception? _configLoadError;

    private static string ConfigPath => AppDataPaths.ConfigPath;
    private static string LastThemePath => Path.Combine(AppDataPaths.CacheDirectory, ".last-theme");

    private bool _isDarkTheme = true;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    public MainWindow()
    {
        InitializeComponent();
        DeployPage.ClusterChanged += OnClusterChanged;
        DeployPage.ConfigureActionRequested += ConfigureDeployAction;
        HealthPage.ClusterChanged += OnClusterChanged;
        LogsPage.ClusterChanged += OnClusterChanged;
        UpgradePage.ClusterChanged += OnClusterChanged;
        AttachPage.ClusterChanged += OnClusterChanged;
        ConfigPage.ClusterChanged += OnClusterChanged;
        var theme = ReadLastTheme() == "light" ? "light" : "dark";
        ApplyTheme(theme, updateDwm: false);
        if (LoadConfig())
            ShowStartupExperience();
        else
            ShowConfigRecovery();
    }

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
        var existing = appDicts.FirstOrDefault(d =>
            d.Source?.OriginalString.Contains("Dark") == true ||
            d.Source?.OriginalString.Contains("Light") == true);
        if (existing is not null)
            appDicts[appDicts.IndexOf(existing)] = dict;
        else
            appDicts.Add(dict);

        if (updateDwm)
            EnableDarkTitleBar(_isDarkTheme);

        SaveLastTheme(theme);
    }

    private void NavigateTo(string page)
    {
        if (NavLogs is null || NavSettings is null)
            return;

        NavHealth.IsChecked = page == "health";
        NavDeploy.IsChecked = page == "deploy";
        NavLogs.IsChecked = page == "logs";
        NavUpgrade.IsChecked = page == "upgrade";
        NavAttach.IsChecked = page == "attach";
        NavConfig.IsChecked = page == "config";
        NavSettings.IsChecked = page == "settings";

        HealthPage.Visibility = page == "health" ? Visibility.Visible : Visibility.Collapsed;
        DeployPage.Visibility = page == "deploy" ? Visibility.Visible : Visibility.Collapsed;
        LogsPage.Visibility = page == "logs" ? Visibility.Visible : Visibility.Collapsed;
        UpgradePage.Visibility = page == "upgrade" ? Visibility.Visible : Visibility.Collapsed;
        AttachPage.Visibility = page == "attach" ? Visibility.Visible : Visibility.Collapsed;
        ConfigPage.Visibility = page == "config" ? Visibility.Visible : Visibility.Collapsed;
        SettingsHost.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;

        if (page == "settings")
            ShowSettingsView();

        if (page == "health")
            HealthPage.Activate(_appConfig, _selectedCluster);

        if (page == "logs")
            LogsPage.Activate(_appConfig, _selectedCluster);

        if (page == "upgrade")
            UpgradePage.Activate(_appConfig, _selectedCluster);

        if (page == "attach")
            AttachPage.Activate(_appConfig, _selectedCluster);

        if (page == "config")
            ConfigPage.Activate(_appConfig, _selectedCluster);
    }

    private void NavHealth_Checked(object sender, RoutedEventArgs e) => NavigateTo("health");
    private void NavDeploy_Checked(object sender, RoutedEventArgs e) => NavigateTo("deploy");
    private void NavLogs_Checked(object sender, RoutedEventArgs e) => NavigateTo("logs");
    private void NavUpgrade_Checked(object sender, RoutedEventArgs e) => NavigateTo("upgrade");
    private void NavAttach_Checked(object sender, RoutedEventArgs e) => NavigateTo("attach");
    private void NavConfig_Checked(object sender, RoutedEventArgs e) => NavigateTo("config");
    private void NavSettings_Checked(object sender, RoutedEventArgs e) => NavigateTo("settings");

    private void ShowSettingsView()
    {
        var view = new SettingsView(_appConfig, ConfigPath, ApplyThemeFromSettings, _isDarkTheme);
        view.Saved += () =>
        {
            if (LoadConfig())
            {
                ShowStartupExperience();
                if (_appConfig.Clusters.Count > 0)
                    NavigateTo("deploy");
            }
            else
            {
                ShowConfigRecovery();
            }
        };
        view.Cancelled += () => NavigateTo("deploy");
        SettingsHost.Child = view;
    }

    private void ApplyThemeFromSettings(string theme) => ApplyTheme(theme);

    private void ConfigureDeployAction(DeployAction action)
    {
        var actionIndex = _appConfig.Actions.IndexOf(action);
        if (actionIndex < 0)
            return;

        NavigateTo("settings");
        if (SettingsHost.Child is SettingsView settingsView)
            settingsView.SelectAction(actionIndex);
    }

    private void OnClusterChanged(Cluster? cluster)
    {
        _selectedCluster = cluster;
        if (cluster is not null)
        {
            try { File.WriteAllText(DeployView.LastClusterPath, cluster.Name); }
            catch { }
        }
    }

    private void ShowStartupExperience()
    {
        if (_appConfig.Clusters.Count == 0)
        {
            AppShell.IsEnabled = false;
            FirstRunOverlay.Visibility = Visibility.Visible;
            FirstRunPanel.Visibility = Visibility.Visible;
            ConfigRecoveryPanel.Visibility = Visibility.Collapsed;
            FirstRunClusterName.Clear();
            FirstRunAgentHostnames.Clear();
            FirstRunStatus.Text = "";
            return;
        }

        FirstRunOverlay.Visibility = Visibility.Collapsed;
        AppShell.IsEnabled = true;
    }

    private void ShowConfigRecovery()
    {
        AppShell.IsEnabled = false;
        FirstRunOverlay.Visibility = Visibility.Visible;
        FirstRunPanel.Visibility = Visibility.Collapsed;
        ConfigRecoveryPanel.Visibility = Visibility.Visible;
        ConfigRecoveryDetails.Text = $"{ConfigPath}{Environment.NewLine}{_configLoadError?.Message}";
    }

    private void BtnRetryConfigLoad_Click(object sender, RoutedEventArgs e)
    {
        if (!LoadConfig())
        {
            ShowConfigRecovery();
            return;
        }

        ShowStartupExperience();
        if (_appConfig.Clusters.Count > 0)
            NavigateTo("deploy");
    }

    private void BtnSaveFirstRunCluster_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildFirstRunCluster(out var cluster))
            return;

        _appConfig.Clusters.Add(cluster!);
        try
        {
            _appConfig.Save(ConfigPath);
        }
        catch (Exception ex)
        {
            _appConfig.Clusters.Remove(cluster!);
            SetFirstRunStatus($"Could not save configuration: {ex.Message}", isError: true);
            return;
        }

        if (!LoadConfig())
        {
            ShowConfigRecovery();
            return;
        }

        ShowStartupExperience();
        NavigateTo("deploy");
    }

    private async void BtnCheckFirstRunConnectivity_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildFirstRunCluster(out var cluster))
            return;

        BtnCheckFirstRunConnectivity.IsEnabled = false;
        BtnSaveFirstRunCluster.IsEnabled = false;
        SetFirstRunStatus("Checking cluster connectivity...");

        try
        {
            var results = new ConcurrentBag<AgentSetupValidationResult>();
            var service = new DeployService(_appConfig, _ => _ => { });
            await service.ValidateClusterSetupAsync(cluster!, results.Add);

            var orderedResults = results.OrderBy(result => result.AgentName, StringComparer.OrdinalIgnoreCase).ToList();
            var allSuccessful = orderedResults.Count == cluster!.Agents.Count &&
                orderedResults.All(result => result.IsAdminShareAccessible && result.IsRemoteCommandSuccessful);
            var summary = string.Join(
                Environment.NewLine,
                orderedResults.Select(result =>
                    $"{result.AgentName}: C$ {(result.IsAdminShareAccessible ? "accessible" : "unavailable")}; remote command {(result.IsRemoteCommandSuccessful ? "OK" : "failed")}"));
            SetFirstRunStatus(summary, isError: !allSuccessful, isSuccess: allSuccessful);
        }
        catch (Exception ex)
        {
            SetFirstRunStatus($"Connectivity check failed: {ex.Message}", isError: true);
        }
        finally
        {
            BtnCheckFirstRunConnectivity.IsEnabled = true;
            BtnSaveFirstRunCluster.IsEnabled = true;
        }
    }

    private bool TryBuildFirstRunCluster(out Cluster? cluster)
    {
        cluster = null;
        var clusterName = FirstRunClusterName.Text.Trim();
        if (clusterName.Length == 0)
        {
            SetFirstRunStatus("Enter a cluster name.", isError: true);
            FirstRunClusterName.Focus();
            return false;
        }

        var hostnames = FirstRunAgentHostnames.Text
            .Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (hostnames.Count == 0)
        {
            SetFirstRunStatus("Enter at least one agent hostname.", isError: true);
            FirstRunAgentHostnames.Focus();
            return false;
        }

        cluster = new Cluster
        {
            Name = clusterName,
            Agents = hostnames.Select(hostname => new Agent { Hostname = hostname, Enabled = true }).ToList()
        };
        return true;
    }

    private void SetFirstRunStatus(string message, bool isError = false, bool isSuccess = false)
    {
        FirstRunStatus.Text = message;
        var brushKey = isError ? "RedBrush" : isSuccess ? "GreenBrush" : "SubtextBrush";
        if (TryFindResource(brushKey) is System.Windows.Media.Brush brush)
            FirstRunStatus.Foreground = brush;
    }

    private static string? ReadLastTheme()
    {
        try { return File.Exists(LastThemePath) ? File.ReadAllText(LastThemePath).Trim() : null; }
        catch { return null; }
    }

    private static void SaveLastTheme(string theme)
    {
        try { File.WriteAllText(LastThemePath, theme); }
        catch { }
    }

    private bool LoadConfig()
    {
        AppConfig config;
        try
        {
            config = AppConfig.Load(ConfigPath);
        }
        catch (Exception ex)
        {
            _configLoadError = ex;
            return false;
        }

        _appConfig = config;
        _configLoadError = null;
        DeployPage.SetConfig(_appConfig);
        return true;
    }
}
