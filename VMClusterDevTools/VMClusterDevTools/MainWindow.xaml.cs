using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;
using VMClusterDevTools.Views;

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

    // ── Sidebar navigation ────────────────────────────────────────────────────

    private void NavigateTo(string page)
    {
        // Guard: called during InitializeComponent before all controls exist
        if (NavLogs is null || NavSettings is null) return;

        // Update checked state (radio-button behavior)
        NavDeploy.IsChecked = page == "deploy";
        NavLogs.IsChecked = page == "logs";
        NavAttach.IsChecked = page == "attach";
        NavSettings.IsChecked = page == "settings";

        // Toggle page visibility
        DeployPage.Visibility = page == "deploy" ? Visibility.Visible : Visibility.Collapsed;
        LogsPage.Visibility = page == "logs" ? Visibility.Visible : Visibility.Collapsed;
        AttachPage.Visibility = page == "attach" ? Visibility.Visible : Visibility.Collapsed;
        SettingsHost.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;

        if (page == "settings")
            ShowSettingsView();

        if (page == "logs")
            SyncLogSelectors();

        if (page == "attach")
            SyncAttachSelectors();
    }

    private void NavDeploy_Checked(object sender, RoutedEventArgs e) => NavigateTo("deploy");
    private void NavLogs_Checked(object sender, RoutedEventArgs e) => NavigateTo("logs");
    private void NavAttach_Checked(object sender, RoutedEventArgs e) => NavigateTo("attach");
    private void NavSettings_Checked(object sender, RoutedEventArgs e) => NavigateTo("settings");

    private void ShowSettingsView()
    {
        var view = new SettingsView(_appConfig, ConfigPath, ApplyThemeFromSettings, _isDarkTheme);
        view.Saved += () =>
        {
            LoadConfig();
            NavigateTo("deploy");
        };
        view.Cancelled += () => NavigateTo("deploy");
        SettingsHost.Child = view;
    }

    private void ApplyThemeFromSettings(string theme) => ApplyTheme(theme);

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

    private void LogAttach(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => LogAttach(message));
            return;
        }

        AttachOutputLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        AttachOutputLog.ScrollToEnd();
    }

    private void BtnClearAttachLog_Click(object sender, RoutedEventArgs e)
    {
        AttachOutputLog.Clear();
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

    // ── Logs page ─────────────────────────────────────────────────────────────

    private static readonly (string Category, string FileName, string PathTemplate, bool IsSLLogFile)[] LogFiles =
    [
        ("Folders", "Logging",                      @"\\{agent}\Skyline DataMiner\Logging\",                                                            false),
        ("Folders", "DxMs (Data)",                  @"\\{agent}\DxMs (Data)\",                                                                          false),

        ("Native", "SLErrors.txt",                  @"\\{agent}\Skyline DataMiner\Logging\SLErrors.txt",                                                 true),
        ("Native", "SLWatchdog2.txt",               @"\\{agent}\Skyline DataMiner\Logging\SLWatchdog2.txt",                                              false),
        ("Native", "SLDataMiner.txt",               @"\\{agent}\Skyline DataMiner\Logging\SLDataMiner.txt",                                              true),
        ("Native", "SLDMS.txt",                     @"\\{agent}\Skyline DataMiner\Logging\SLDMS.txt",                                                    true),
        ("Native", "SLElement.txt",                 @"\\{agent}\Skyline DataMiner\Logging\SLElement.txt",                                                true),
        ("Native", "SLSwarming.txt",                @"\\{agent}\Skyline DataMiner\Logging\SLSwarming.txt",                                               true),

        ("Managed", "SLNet.txt",                    @"\\{agent}\Skyline DataMiner\Logging\SLNet.txt",                                                    false),
        ("Managed", "SLDBConnection.txt",           @"\\{agent}\Skyline DataMiner\Logging\SLDBConnection.txt",                                           false),
        ("Managed", "SLCloudStorage.txt",           @"\\{agent}\Skyline DataMiner\Logging\SLCloudStorage.txt",                                           false),

        ("DxMs",    "SLOrchestrator.txt",            @"\\{agent}\DxMs (Data)\DataMiner Orchestrator\Logs\SLOrchestrator.txt",                            false),
        ("DxMs",    "StorageModule.txt",             @"\\{agent}\DxMs (Data)\DataMiner StorageModule\Logs\DataMiner StorageModule.txt",                  false),
        ("DxMs",    "NodeRecovery.txt",              @"\\{agent}\DxMs (Data)\DataMiner NodeRecovery\Logs\DataMiner NodeRecovery.txt",                    false),
        ("DxMs",    "SLAPIGateway.txt",              @"\\{agent}\DxMs (Data)\DataMiner APIGateway\Logs\SLAPIGateway.txt",                                false),
    ];

    private void SyncLogSelectors()
    {
        LogClusterSelector.ItemsSource = _appConfig.Clusters;
        if (_selectedCluster is not null)
            LogClusterSelector.SelectedItem = _selectedCluster;
        else if (_appConfig.Clusters.Count > 0)
            LogClusterSelector.SelectedIndex = 0;
    }

    private void LogClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogClusterSelector.SelectedItem is Cluster cluster)
        {
            PopulateLogAgentButtons(cluster.Agents);
            if (cluster.Agents.Count > 0)
                SelectLogAgent(cluster.Agents[0]);
            else
                PopulateLogFiles(null);
        }
    }

    private void PopulateLogAgentButtons(List<Agent> agents)
    {
        LogAgentSelector.Items.Clear();
        foreach (var agent in agents)
        {
            var tb = new ToggleButton
            {
                Content = agent.Hostname,
                Tag = agent,
                Style = (Style)FindResource("ToggleChipStyle"),
            };
            tb.Checked += LogAgentToggle_Checked;
            LogAgentSelector.Items.Add(tb);
        }
    }

    private void SelectLogAgent(Agent agent)
    {
        foreach (var item in LogAgentSelector.Items)
        {
            if (item is ToggleButton tb)
                tb.IsChecked = ReferenceEquals(tb.Tag, agent);
        }
        PopulateLogFiles(agent);
    }

    private void LogAgentToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked) return;

        // Uncheck all others (radio behavior)
        foreach (var item in LogAgentSelector.Items)
        {
            if (item is ToggleButton tb && tb != clicked)
                tb.IsChecked = false;
        }

        PopulateLogFiles(clicked.Tag as Agent);
    }

    private void PopulateLogFiles(Agent? agent)
    {
        LogFilePanel.Children.Clear();

        if (agent is null)
            return;

        // Group by category
        var categories = LogFiles
            .GroupBy(l => l.Category)
            .ToList();

        // Build a wrapping grid: each category is a fixed-width column
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        for (int i = 0; i < categories.Count; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // header
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // files

        for (int col = 0; col < categories.Count; col++)
        {
            var group = categories[col];

            // Category header
            var header = new TextBlock
            {
                Text = group.Key,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 32, 6),
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            Grid.SetRow(header, 0);
            Grid.SetColumn(header, col);
            grid.Children.Add(header);

            // File buttons stacked vertically
            var stack = new StackPanel { Margin = new Thickness(0, 0, 32, 0) };

            bool isFolder = group.Key == "Folders";

            foreach (var (_, fileName, template, isSLLogFile) in group)
            {
                var resolvedPath = template.Replace("{agent}", agent.Hostname, StringComparison.OrdinalIgnoreCase);
                bool exists = false;
                try { exists = isFolder ? Directory.Exists(resolvedPath) : File.Exists(resolvedPath); } catch { }

                var logFileBtnStyle      = (Style)FindResource("LogFileButtonStyle");
                var logFileSecBtnStyle   = (Style)FindResource("LogFileSecondaryButtonStyle");

                var row = new StackPanel { Orientation = Orientation.Horizontal };

                var btn = new Button
                {
                    Style = logFileBtnStyle,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Tag = new LogFileButtonData(resolvedPath, isSLLogFile),
                    ToolTip = resolvedPath,
                };

                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                sp.Children.Add(new TextBlock
                {
                    Text = exists ? "\u2714" : "\u2718",
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = (Brush)FindResource(exists ? "GreenBrush" : "RedBrush"),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                sp.Children.Add(new TextBlock
                {
                    Text = fileName,
                    VerticalAlignment = VerticalAlignment.Center,
                });

                btn.Content = sp;
                btn.Click += isFolder ? LogFolderButton_Click : LogFileButton_Click;
                btn.IsEnabled = exists;
                row.Children.Add(btn);

                if (!isFolder)
                {
                    // Derive _BAK path: SLNet.txt -> SLNet_BAK.txt
                    var bakPath = System.IO.Path.Combine(
                        System.IO.Path.GetDirectoryName(resolvedPath) ?? "",
                        System.IO.Path.GetFileNameWithoutExtension(resolvedPath) + "_BAK" + System.IO.Path.GetExtension(resolvedPath));
                    bool bakExists = false;
                    try { bakExists = File.Exists(bakPath); } catch { }

                    if (bakExists)
                    {
                        var bakBtn = new Button
                        {
                            Content = "BAK",
                            Style = logFileSecBtnStyle,
                            Cursor = System.Windows.Input.Cursors.Hand,
                            Tag = new LogFileButtonData(bakPath, isSLLogFile),
                            ToolTip = bakPath,
                        };
                        bakBtn.Click += LogFileButton_Click;
                        row.Children.Add(bakBtn);
                    }

                    // Discover rollover files: SLNet0.txt, SLNet1.txt, SLAPIGateway_001.txt, etc.
                    var dir = System.IO.Path.GetDirectoryName(resolvedPath) ?? "";
                    var baseName = System.IO.Path.GetFileNameWithoutExtension(resolvedPath);
                    var ext = System.IO.Path.GetExtension(resolvedPath);
                    try
                    {
                        if (Directory.Exists(dir))
                        {
                            var rolloverFiles = Directory.GetFiles(dir, baseName + "*" + ext)
                                .Where(f =>
                                {
                                    var fn = System.IO.Path.GetFileNameWithoutExtension(f);
                                    if (fn == baseName || fn == baseName + "_BAK") return false;
                                    var suffix = fn[baseName.Length..];
                                    // Match patterns: "0", "1", "_001", "_002", etc.
                                    return suffix.TrimStart('_').All(char.IsDigit) && suffix.TrimStart('_').Length > 0;
                                })
                                .OrderBy(f => f)
                                .ToList();

                            foreach (var rollover in rolloverFiles)
                            {
                                var rolloverName = System.IO.Path.GetFileNameWithoutExtension(rollover);
                                var label = rolloverName[baseName.Length..].TrimStart('_'); // e.g. "0", "001"

                                var rollBtn = new Button
                                {
                                    Content = label,
                                    Style = logFileSecBtnStyle,
                                    Cursor = System.Windows.Input.Cursors.Hand,
                                    Tag = new LogFileButtonData(rollover, isSLLogFile),
                                    ToolTip = rollover,
                                };
                                rollBtn.Click += LogFileButton_Click;
                                row.Children.Add(rollBtn);
                            }
                        }
                    }
                    catch { /* UNC path may be unreachable */ }
                }

                stack.Children.Add(row);
            }

            Grid.SetRow(stack, 1);
            Grid.SetColumn(stack, col);
            grid.Children.Add(stack);
        }

        LogFilePanel.Children.Add(grid);
    }

    private const int LogPreviewLineCount = 10_000;

    private record LogFileButtonData(string Path, bool IsSLLogFile);

    private static readonly System.Text.RegularExpressions.Regex s_slLogStartPattern =
        new(@"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}\.\d{3}\|", System.Text.RegularExpressions.RegexOptions.Compiled);

    private record SLLogEntry(string Level, string[] Fields, string[] ContinuationLines);

    private List<SLLogEntry>? _parsedSLEntries;
    private List<string>?    _plainLogLines;
    private readonly HashSet<string> _activeFilters  = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int>    _visibleColumns = [];

    private void LogFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LogFileButtonData data }) return;

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            try
            {
                Process.Start(new ProcessStartInfo(data.Path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log($"Failed to open log file: {ex.Message}");
            }
            return;
        }

        ShowLogPreview(data.Path, data.IsSLLogFile);
    }

    private void ShowLogPreview(string path, bool isSLLogFile)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            var allLines = new List<string>();
            while (reader.ReadLine() is { } line)
                allLines.Add(line);

            var lines = allLines.Count > LogPreviewLineCount
                ? allLines.Skip(allLines.Count - LogPreviewLineCount).ToList()
                : allLines;

            LogPreviewTitle.Text = System.IO.Path.GetFileName(path);
            LogPreviewBorder.Visibility = Visibility.Visible;
            LogSearchBox.Visibility = Visibility.Visible;
            LogSearchBox.Text = "";
            _activeFilters.Clear();

            if (isSLLogFile)
            {
                _plainLogLines    = null;
                _parsedSLEntries  = ParseSLLogEntries(lines);
                BtnToggleFilters.Visibility = Visibility.Visible;
                LogFilterBar.Visibility = Visibility.Collapsed;
                SetAllFilterChips(true);
                InitDefaultColumns();
                RenderSLLogEntries();
            }
            else
            {
                _parsedSLEntries = null;
                _plainLogLines   = lines;
                BtnToggleFilters.Visibility = Visibility.Collapsed;
                LogFilterBar.Visibility = Visibility.Collapsed;
                RenderPlainLog();
            }
        }
        catch (Exception ex)
        {
            Log($"Failed to preview log file: {ex.Message}");
        }
    }

    private static List<SLLogEntry> ParseSLLogEntries(IEnumerable<string> lines)
    {
        var entries     = new List<SLLogEntry>();
        string[]? currentFields = null;
        string currentLevel     = "DBG";
        var continuations       = new List<string>();

        foreach (var line in lines)
        {
            if (s_slLogStartPattern.IsMatch(line))
            {
                if (currentFields != null)
                    entries.Add(new SLLogEntry(currentLevel, currentFields, [.. continuations]));

                var parts = line.Split('|', 8);
                currentFields = new string[8];
                for (int i = 0; i < 8; i++)
                    currentFields[i] = i < parts.Length ? parts[i] : "";
                currentLevel = parts.Length > 5 ? parts[5].Trim() : "DBG";
                continuations.Clear();
            }
            else if (currentFields != null)
            {
                continuations.Add(line);
            }
            else
            {
                // Pre-header line (e.g. BOM or empty lines at start)
                var fields = new string[8];
                fields[7] = line;
                entries.Add(new SLLogEntry("DBG", fields, []));
            }
        }

        if (currentFields != null)
            entries.Add(new SLLogEntry(currentLevel, currentFields, [.. continuations]));

        return entries;
    }

    private string BuildDisplayLine(SLLogEntry entry)
    {
        var parts = entry.Fields
            .Select((field, i) => (field, i))
            .Where(x => _visibleColumns.Contains(x.i))
            .Select(x => x.field);

        var sb = new System.Text.StringBuilder(string.Join("|", parts));

        // Continuation lines belong to the content column (7)
        if (_visibleColumns.Contains(7))
            foreach (var line in entry.ContinuationLines)
                sb.Append(Environment.NewLine).Append(line);

        return sb.ToString();
    }

    private void RenderSLLogEntries()
    {
        var doc = LogPreviewText.Document;
        doc.Blocks.Clear();
        doc.PageWidth = 100_000;

        if (_parsedSLEntries is null) return;

        var search = LogSearchBox.Text;

        foreach (var entry in _parsedSLEntries
            .Where(e => _activeFilters.Contains(e.Level))
            .Where(e => MatchesSearch(e, search)))
        {
            var text = BuildDisplayLine(entry);
            var brush = GetLogLevelBrush(entry.Level);
            doc.Blocks.Add(new System.Windows.Documents.Paragraph(
                new System.Windows.Documents.Run(text) { Foreground = brush })
            {
                Margin = new Thickness(0),
            });
        }

        LogPreviewText.ScrollToEnd();
    }

    private static bool MatchesSearch(SLLogEntry entry, string search)
    {
        if (string.IsNullOrEmpty(search)) return true;
        foreach (var field in entry.Fields)
            if (field.Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var line in entry.ContinuationLines)
            if (line.Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private Brush GetLogLevelBrush(string level) => level switch
    {
        "ERR" => (Brush)FindResource("RedBrush"),
        "WRN" => (Brush)FindResource("OrangeBrush"),
        "DBG" => (Brush)FindResource("SubtextBrush"),
        _     => (Brush)FindResource("TextBrush"),
    };

    // ── Level filter helpers ──────────────────────────────────────────────────

    private void SetAllFilterChips(bool isChecked)
    {
        FilterErr.IsChecked = isChecked;
        FilterInf.IsChecked = isChecked;
        FilterDbg.IsChecked = isChecked;
        if (isChecked)
        {
            _activeFilters.Add("ERR");
            _activeFilters.Add("INF");
            _activeFilters.Add("DBG");
        }
        else
        {
            _activeFilters.Clear();
        }
    }

    private void BtnFilterAll_Click(object sender, RoutedEventArgs e)
    {
        SetAllFilterChips(true);
        RenderSLLogEntries();
    }

    private void BtnFilterNone_Click(object sender, RoutedEventArgs e)
    {
        SetAllFilterChips(false);
        RenderSLLogEntries();
    }

    private void FilterButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton btn || _parsedSLEntries is null) return;

        var level = btn.Content?.ToString() ?? "";
        if (btn.IsChecked == true)
            _activeFilters.Add(level);
        else
            _activeFilters.Remove(level);

        RenderSLLogEntries();
    }

    // ── Column visibility helpers ─────────────────────────────────────────────

    // Default: show datetime(0), tid(3), location(4), type(5), level(6), content(7)
    private static readonly int[] s_defaultColumns = [0, 3, 4, 5, 6, 7];

    private void InitDefaultColumns()
    {
        _visibleColumns.Clear();
        foreach (var col in s_defaultColumns) _visibleColumns.Add(col);

        ColDatetime.IsChecked = _visibleColumns.Contains(0);
        ColProcess.IsChecked  = _visibleColumns.Contains(1);
        ColPid.IsChecked      = _visibleColumns.Contains(2);
        ColTid.IsChecked      = _visibleColumns.Contains(3);
        ColLocation.IsChecked = _visibleColumns.Contains(4);
        ColType.IsChecked     = _visibleColumns.Contains(5);
        ColLevel.IsChecked    = _visibleColumns.Contains(6);
        ColContent.IsChecked  = _visibleColumns.Contains(7);
    }

    private void SetAllColumnChips(bool isChecked)
    {
        ColDatetime.IsChecked = isChecked;
        ColProcess.IsChecked  = isChecked;
        ColPid.IsChecked      = isChecked;
        ColTid.IsChecked      = isChecked;
        ColLocation.IsChecked = isChecked;
        ColType.IsChecked     = isChecked;
        ColLevel.IsChecked    = isChecked;
        ColContent.IsChecked  = isChecked;
        if (isChecked)
            for (int i = 0; i <= 7; i++) _visibleColumns.Add(i);
        else
            _visibleColumns.Clear();
    }

    private void BtnColAll_Click(object sender, RoutedEventArgs e)
    {
        SetAllColumnChips(true);
        RenderSLLogEntries();
    }

    private void BtnColNone_Click(object sender, RoutedEventArgs e)
    {
        SetAllColumnChips(false);
        RenderSLLogEntries();
    }

    private void ColumnButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton btn || !int.TryParse(btn.Tag?.ToString(), out int col)) return;

        if (btn.IsChecked == true)
            _visibleColumns.Add(col);
        else
            _visibleColumns.Remove(col);

        RenderSLLogEntries();
    }

    private void BtnToggleFilters_Click(object sender, RoutedEventArgs e)
    {
        LogFilterBar.Visibility = LogFilterBar.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void LogSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_parsedSLEntries is not null)
            RenderSLLogEntries();
        else if (_plainLogLines is not null)
            RenderPlainLog();
    }

    private void RenderPlainLog()
    {
        var doc = LogPreviewText.Document;
        doc.Blocks.Clear();
        doc.PageWidth = 100_000;

        if (_plainLogLines is null) return;

        var search = LogSearchBox.Text;
        var lines  = string.IsNullOrEmpty(search)
            ? _plainLogLines
            : _plainLogLines.Where(l => l.Contains(search, StringComparison.OrdinalIgnoreCase));

        doc.Blocks.Add(new System.Windows.Documents.Paragraph(
            new System.Windows.Documents.Run(string.Join(Environment.NewLine, lines)))
        {
            Margin = new Thickness(0),
        });
        LogPreviewText.ScrollToEnd();
    }

    private void LogPreviewClose_Click(object sender, RoutedEventArgs e)
    {
        LogPreviewBorder.Visibility = Visibility.Collapsed;
        LogPreviewText.Document.Blocks.Clear();
        LogFilterBar.Visibility = Visibility.Collapsed;
        BtnToggleFilters.Visibility = Visibility.Collapsed;
        LogSearchBox.Visibility = Visibility.Collapsed;
        LogSearchBox.Text = "";
        _parsedSLEntries = null;
        _plainLogLines   = null;
        _activeFilters.Clear();
        _visibleColumns.Clear();
    }

    private void LogFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", path));
            }
            catch (Exception ex)
            {
                Log($"Failed to open folder: {ex.Message}");
            }
        }
    }

    // ── Attach page ───────────────────────────────────────────────────────────

    private static readonly (string Category, AttachProcessConfig Process)[] AttachProcesses =
    [
        ("Core", new AttachProcessConfig { DisplayName = "SLNet",         ProcessName = "SLNet",         SolutionName = "SLNet",         CodeType = CodeType.ManagedFramework }),
        ("Core", new AttachProcessConfig { DisplayName = "SLDataGateway", ProcessName = "SLDataGateway", SolutionName = "SLDataGateway", CodeType = CodeType.Native }),
        ("Core", new AttachProcessConfig { DisplayName = "SLDataMiner",   ProcessName = "SLDataMiner",   SolutionName = "SLDataMiner",   CodeType = CodeType.Native }),
        ("Core", new AttachProcessConfig { DisplayName = "SLDMS",         ProcessName = "SLDMS",         SolutionName = "SLDMS",         CodeType = CodeType.Native }),
        ("Core", new AttachProcessConfig { DisplayName = "SLElement",     ProcessName = "SLElement",     SolutionName = "SLElement",     CodeType = CodeType.Native }),

        ("DxMs", new AttachProcessConfig { DisplayName = "Orchestrator",  ProcessName = "DataMiner Orchestrator",  SolutionName = "SLOrchestrator",  CodeType = CodeType.ManagedCore }),
        ("DxMs", new AttachProcessConfig { DisplayName = "NodeRecovery",  ProcessName = "DataMiner NodeRecovery",  SolutionName = "NodeRecovery",  CodeType = CodeType.ManagedCore }),
        ("DxMs", new AttachProcessConfig { DisplayName = "StorageModule", ProcessName = "DataMiner StorageModule", SolutionName = "StorageModule", CodeType = CodeType.ManagedCore }),
    ];

    private void SyncAttachSelectors()
    {
        AttachClusterSelector.ItemsSource = _appConfig.Clusters;
        if (_selectedCluster is not null)
            AttachClusterSelector.SelectedItem = _selectedCluster;
        else if (_appConfig.Clusters.Count > 0)
            AttachClusterSelector.SelectedIndex = 0;
    }

    private void AttachClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AttachClusterSelector.SelectedItem is Cluster cluster)
        {
            PopulateAttachAgentButtons(cluster.Agents);
            if (cluster.Agents.Count > 0)
                SelectAttachAgent(cluster.Agents[0]);
            else
                PopulateAttachProcesses(null);
        }
    }

    private void PopulateAttachAgentButtons(List<Agent> agents)
    {
        AttachAgentSelector.Items.Clear();
        foreach (var agent in agents)
        {
            var tb = new ToggleButton
            {
                Content = agent.Hostname,
                Tag = agent,
                Style = (Style)FindResource("ToggleChipStyle"),
            };
            tb.Checked += AttachAgentToggle_Checked;
            AttachAgentSelector.Items.Add(tb);
        }
    }

    private void SelectAttachAgent(Agent agent)
    {
        foreach (var item in AttachAgentSelector.Items)
        {
            if (item is ToggleButton tb)
                tb.IsChecked = ReferenceEquals(tb.Tag, agent);
        }
        PopulateAttachProcesses(agent);
    }

    private void AttachAgentToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton clicked) return;
        foreach (var item in AttachAgentSelector.Items)
        {
            if (item is ToggleButton tb && tb != clicked)
                tb.IsChecked = false;
        }
        PopulateAttachProcesses(clicked.Tag as Agent);
    }

    private void PopulateAttachProcesses(Agent? agent)
    {
        AttachProcessPanel.Children.Clear();

        if (agent is null)
            return;

        var categories = AttachProcesses
            .GroupBy(p => p.Category)
            .ToList();

        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        for (int i = 0; i < categories.Count; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // header
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // buttons

        var logFileBtnStyle = (Style)FindResource("LogFileButtonStyle");

        // Collect (indicator TextBlock, process) pairs for async status refresh
        var indicators = new List<(TextBlock Indicator, AttachProcessConfig Process)>();

        for (int col = 0; col < categories.Count; col++)
        {
            var group = categories[col];

            var header = new TextBlock
            {
                Text = group.Key,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 32, 6),
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            Grid.SetRow(header, 0);
            Grid.SetColumn(header, col);
            grid.Children.Add(header);

            var stack = new StackPanel { Margin = new Thickness(0, 0, 32, 0) };

            foreach (var (_, process) in group)
            {
                var btn = new Button
                {
                    Style = logFileBtnStyle,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Tag = process,
                    ToolTip = $"{process.ProcessName} ({process.CodeType.ToDisplayString()})\nSolution: {process.SolutionName}",
                };

                var sp = new StackPanel { Orientation = Orientation.Horizontal };

                // Start with a neutral indicator while the check runs in the background
                var indicator = new TextBlock
                {
                    Text = "…",
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                indicator.SetResourceReference(TextBlock.ForegroundProperty, "SubtextBrush");

                sp.Children.Add(indicator);
                sp.Children.Add(new TextBlock
                {
                    Text = process.DisplayName,
                    VerticalAlignment = VerticalAlignment.Center,
                });

                btn.Content = sp;
                btn.Click += AttachProcessButton_Click;
                stack.Children.Add(btn);

                indicators.Add((indicator, process));
            }

            Grid.SetRow(stack, 1);
            Grid.SetColumn(stack, col);
            grid.Children.Add(stack);
        }

        AttachProcessPanel.Children.Add(grid);

        // Refresh indicators asynchronously so the UI is never blocked
        _ = RefreshAttachIndicatorsAsync(agent, indicators);
    }

    private async Task RefreshAttachIndicatorsAsync(
        Agent agent,
        List<(TextBlock Indicator, AttachProcessConfig Process)> indicators)
    {
        // Capture the panel's current content — if the user switched away, discard results
        var currentPanel = AttachProcessPanel.Children.Count > 0
            ? AttachProcessPanel.Children[0]
            : null;

        var hostname = agent.Hostname;

        foreach (var (indicator, process) in indicators)
        {
            // Check on a background thread
            bool canAttach = await Task.Run(() => Services.VisualStudioHelper.CanAttach(hostname, process));

            // Discard if the user navigated away or switched agent
            if (AttachProcessPanel.Children.Count == 0 || AttachProcessPanel.Children[0] != currentPanel)
                return;

            indicator.Text = canAttach ? "\u2714" : "\u2718";
            indicator.SetResourceReference(TextBlock.ForegroundProperty, canAttach ? "GreenBrush" : "RedBrush");
        }
    }

    private void AttachProcessButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AttachProcessConfig process })
        {
            // Find currently selected agent
            Agent? agent = null;
            foreach (var item in AttachAgentSelector.Items)
            {
                if (item is ToggleButton { IsChecked: true, Tag: Agent a })
                {
                    agent = a;
                    break;
                }
            }

            if (agent is null) return;

            AttachToProcess(agent, process);
        }
    }

    /// <summary>
    /// Attaches the running Visual Studio instance to the remote process via COM automation.
    /// </summary>
    private void AttachToProcess(Agent agent, AttachProcessConfig process)
    {
        try
        {
            VisualStudioHelper.AttachToRemoteProcess(
                agent.Hostname,
                process,
                log: msg => LogAttach(msg));
        }
        catch (Exception ex)
        {
            LogAttach($"Failed: {ex.Message}");
        }
    }
}