using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VMClusterDevTools.Models;

namespace VMClusterDevTools.Views;

public partial class LogsView : UserControl
{
    private static readonly (string Category, string FileName, string PathTemplate, bool IsSLLogFile)[] LogFiles =
    [
        ("Folders", "Logging", @"\\{agent}\Skyline DataMiner\Logging\", false),
        ("Folders", "DxMs (Data)", @"\\{agent}\DxMs (Data)\", false),
        ("Folders", "Upgrades", @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner Orchestrator\Logs\Upgrades", false),

        ("Native", "SLErrors", @"\\{agent}\Skyline DataMiner\Logging\SLErrors.txt", true),
        ("Native", "SLWatchdog2", @"\\{agent}\Skyline DataMiner\Logging\SLWatchdog2.txt", false),
        ("Native", "SLDataMiner", @"\\{agent}\Skyline DataMiner\Logging\SLDataMiner.txt", true),
        ("Native", "SLDMS", @"\\{agent}\Skyline DataMiner\Logging\SLDMS.txt", true),
        ("Native", "SLElement", @"\\{agent}\Skyline DataMiner\Logging\SLElement.txt", true),
        ("Native", "SLSwarming", @"\\{agent}\Skyline DataMiner\Logging\SLSwarming.txt", true),

        ("Managed", "SLNet", @"\\{agent}\Skyline DataMiner\Logging\SLNet.txt", false),
        ("Managed", "SLDBConnection", @"\\{agent}\Skyline DataMiner\Logging\SLDBConnection.txt", false),
        ("Managed", "SLCloudStorage", @"\\{agent}\Skyline DataMiner\Logging\SLCloudStorage.txt", false),

        ("DxMs", "Orchestrator", @"\\{agent}\DxMs (Data)\DataMiner Orchestrator\Logs\SLOrchestrator.txt", false),
        ("DxMs", "StorageModule", @"\\{agent}\DxMs (Data)\DataMiner StorageModule\Logs\DataMiner StorageModule.txt", false),
        ("DxMs", "NodeRecovery", @"\\{agent}\DxMs (Data)\DataMiner NodeRecovery\Logs\DataMiner NodeRecovery.txt", false),
        ("DxMs", "APIGateway", @"\\{agent}\DxMs (Data)\DataMiner APIGateway\Logs\SLAPIGateway.txt", false),
        ("DxMs", "CloudGateway", @"\\{agent}\DxMs (Data)\DataMiner CloudGateway\Logs\SLCcaGateway.txt", false),
        ("DxMs", "DataAPI", @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner DataAPI\Logs\SLDataApi.txt", false),
    ];

    private const int LogPreviewLineCount = 10_000;

    private record LogFileButtonData(string Path, bool IsSLLogFile);
    private record SLLogEntry(string Level, string[] Fields, string[] ContinuationLines);

    private static readonly Regex s_slLogStartPattern =
        new(@"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}\.\d{3}\|", RegexOptions.Compiled);

    private static readonly int[] s_defaultColumns = [0, 3, 4, 5, 6, 7];

    private AppConfig _appConfig = new();
    private List<SLLogEntry>? _parsedSLEntries;
    private List<string>? _plainLogLines;
    private readonly HashSet<string> _activeFilters = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _visibleColumns = [];
    private readonly DispatcherTimer _searchDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private string _currentLogFileName = "";
    private string _currentLogFilePath = "";

    public LogsView()
    {
        InitializeComponent();
        _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;
    }

    public void Activate(AppConfig config, Cluster? selectedCluster)
    {
        _appConfig = config;
        LogClusterSelector.ItemsSource = _appConfig.Clusters;

        var toSelect = selectedCluster ?? _appConfig.Clusters.FirstOrDefault();
        if (toSelect is not null)
        {
            LogClusterSelector.SelectedItem = null;
            LogClusterSelector.SelectedItem = toSelect;
        }
        else
        {
            LogClusterSelector.SelectedItem = null;
            LogAgentSelector.Items.Clear();
            PopulateLogFiles(null);
        }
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
        if (sender is not ToggleButton clicked)
            return;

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

        var categories = LogFiles.GroupBy(l => l.Category).ToList();
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        for (int i = 0; i < categories.Count; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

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
            bool isFolder = group.Key == "Folders";

            foreach (var (_, fileName, template, isSLLogFile) in group)
            {
                var resolvedPath = template.Replace("{agent}", agent.Hostname, StringComparison.OrdinalIgnoreCase);
                bool exists = false;
                try { exists = isFolder ? Directory.Exists(resolvedPath) : File.Exists(resolvedPath); } catch { }

                var logFileBtnStyle = (Style)FindResource("LogFileButtonStyle");
                var logFileSecBtnStyle = (Style)FindResource("LogFileSecondaryButtonStyle");

                var row = new StackPanel { Orientation = Orientation.Horizontal };
                var btn = new Button
                {
                    Style = logFileBtnStyle,
                    Cursor = Cursors.Hand,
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
                    var bakPath = Path.Combine(
                        Path.GetDirectoryName(resolvedPath) ?? "",
                        Path.GetFileNameWithoutExtension(resolvedPath) + "_BAK" + Path.GetExtension(resolvedPath));
                    bool bakExists = false;
                    try { bakExists = File.Exists(bakPath); } catch { }

                    if (bakExists)
                    {
                        var bakBtn = new Button
                        {
                            Content = "BAK",
                            Style = logFileSecBtnStyle,
                            Cursor = Cursors.Hand,
                            Tag = new LogFileButtonData(bakPath, isSLLogFile),
                            ToolTip = bakPath,
                        };
                        bakBtn.Click += LogFileButton_Click;
                        row.Children.Add(bakBtn);
                    }

                    var dir = Path.GetDirectoryName(resolvedPath) ?? "";
                    var baseName = Path.GetFileNameWithoutExtension(resolvedPath);
                    var ext = Path.GetExtension(resolvedPath);
                    try
                    {
                        if (Directory.Exists(dir))
                        {
                            var rolloverFiles = Directory.GetFiles(dir, baseName + "*" + ext)
                                .Where(f =>
                                {
                                    var fn = Path.GetFileNameWithoutExtension(f);
                                    if (fn == baseName || fn == baseName + "_BAK") return false;
                                    var suffix = fn[baseName.Length..];
                                    return suffix.TrimStart('_').All(char.IsDigit) && suffix.TrimStart('_').Length > 0;
                                })
                                .OrderBy(f => f)
                                .ToList();

                            foreach (var rollover in rolloverFiles)
                            {
                                var rolloverName = Path.GetFileNameWithoutExtension(rollover);
                                var label = rolloverName[baseName.Length..].TrimStart('_');

                                var rollBtn = new Button
                                {
                                    Content = label,
                                    Style = logFileSecBtnStyle,
                                    Cursor = Cursors.Hand,
                                    Tag = new LogFileButtonData(rollover, isSLLogFile),
                                    ToolTip = rollover,
                                };
                                rollBtn.Click += LogFileButton_Click;
                                row.Children.Add(rollBtn);
                            }
                        }
                    }
                    catch { }
                }

                stack.Children.Add(row);
            }

            Grid.SetRow(stack, 1);
            Grid.SetColumn(stack, col);
            grid.Children.Add(stack);
        }

        LogFilePanel.Children.Add(grid);
    }

    private void LogFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LogFileButtonData data })
            return;

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            try
            {
                Process.Start(new ProcessStartInfo(data.Path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to open log file: {ex.Message}");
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

            LogPreviewTitle.Text = Path.GetFileName(path);
            _currentLogFileName = Path.GetFileName(path);
            _currentLogFilePath = path;
            BtnOpenExternally.ToolTip = $"Open {_currentLogFileName} in the default program";
            LogPreviewBorder.Visibility = Visibility.Visible;
            LogSearchBox.Visibility = Visibility.Visible;
            LogSearchBox.Text = "";
            _activeFilters.Clear();

            if (isSLLogFile)
            {
                _plainLogLines = null;
                _parsedSLEntries = ParseSLLogEntries(lines);
                BtnToggleFilters.Visibility = Visibility.Visible;
                LogFilterBar.Visibility = Visibility.Collapsed;
                SetAllFilterChips(true);
                InitDefaultColumns();
                RenderSLLogEntries();
            }
            else
            {
                _parsedSLEntries = null;
                _plainLogLines = lines;
                BtnToggleFilters.Visibility = Visibility.Collapsed;
                LogFilterBar.Visibility = Visibility.Collapsed;
                RenderPlainLog();
            }

            ScrollPreviewToEndAfterRender();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to preview log file: {ex.Message}");
        }
    }

    private void ScrollPreviewToEndAfterRender()
    {
        void ScrollToEnd()
        {
            LogPreviewText.UpdateLayout();
            LogPreviewText.ScrollToEnd();
        }

        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(ScrollToEnd));

        var timer = new DispatcherTimer(DispatcherPriority.ContextIdle)
        {
            Interval = TimeSpan.FromMilliseconds(150),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ScrollToEnd();
        };
        timer.Start();
    }

    private static List<SLLogEntry> ParseSLLogEntries(IEnumerable<string> lines)
    {
        var entries = new List<SLLogEntry>();
        string[]? currentFields = null;
        string currentLevel = "DBG";
        var continuations = new List<string>();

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

        var sb = new StringBuilder(string.Join("|", parts));

        if (_visibleColumns.Contains(7))
        {
            foreach (var line in entry.ContinuationLines)
                sb.Append(Environment.NewLine).Append(line);
        }

        return sb.ToString();
    }

    private void RenderSLLogEntries()
    {
        var doc = LogPreviewText.Document;
        doc.Blocks.Clear();
        doc.PageWidth = 100_000;

        if (_parsedSLEntries is null)
            return;

        var search = LogSearchBox.Text;

        var visible = _parsedSLEntries
            .Where(e => _activeFilters.Contains(e.Level))
            .Where(e => MatchesSearch(e, search))
            .ToList();

        foreach (var entry in visible)
        {
            var text = BuildDisplayLine(entry);
            var brush = GetLogLevelBrush(entry.Level);
            doc.Blocks.Add(new Paragraph(new Run(text) { Foreground = brush })
            {
                Margin = new Thickness(0),
            });
        }

        UpdateLogPreviewTitle(_parsedSLEntries.Count, string.IsNullOrEmpty(search) ? null : visible.Count);
        LogPreviewText.ScrollToEnd();
    }

    /// <summary>Updates the preview title with the total line count, and — while searching — the number of matching lines.</summary>
    private void UpdateLogPreviewTitle(int totalCount, int? matchingCount)
    {
        LogPreviewTitle.Text = matchingCount is { } matched
            ? $"{_currentLogFileName} ({totalCount:N0} lines, {matched:N0} matching)"
            : $"{_currentLogFileName} ({totalCount:N0} lines)";
    }

    private static bool MatchesSearch(SLLogEntry entry, string search)
    {
        if (string.IsNullOrEmpty(search))
            return true;

        foreach (var field in entry.Fields)
            if (field.Contains(search, StringComparison.OrdinalIgnoreCase))
                return true;

        foreach (var line in entry.ContinuationLines)
            if (line.Contains(search, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    private Brush GetLogLevelBrush(string level) => level switch
    {
        "ERR" => (Brush)FindResource("RedBrush"),
        "WRN" => (Brush)FindResource("OrangeBrush"),
        "DBG" => (Brush)FindResource("SubtextBrush"),
        _ => (Brush)FindResource("TextBrush"),
    };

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
        if (sender is not ToggleButton btn || _parsedSLEntries is null)
            return;

        var level = btn.Content?.ToString() ?? "";
        if (btn.IsChecked == true)
            _activeFilters.Add(level);
        else
            _activeFilters.Remove(level);

        RenderSLLogEntries();
    }

    private void InitDefaultColumns()
    {
        _visibleColumns.Clear();
        foreach (var col in s_defaultColumns)
            _visibleColumns.Add(col);

        ColDatetime.IsChecked = _visibleColumns.Contains(0);
        ColProcess.IsChecked = _visibleColumns.Contains(1);
        ColPid.IsChecked = _visibleColumns.Contains(2);
        ColTid.IsChecked = _visibleColumns.Contains(3);
        ColLocation.IsChecked = _visibleColumns.Contains(4);
        ColType.IsChecked = _visibleColumns.Contains(5);
        ColLevel.IsChecked = _visibleColumns.Contains(6);
        ColContent.IsChecked = _visibleColumns.Contains(7);
    }

    private void SetAllColumnChips(bool isChecked)
    {
        ColDatetime.IsChecked = isChecked;
        ColProcess.IsChecked = isChecked;
        ColPid.IsChecked = isChecked;
        ColTid.IsChecked = isChecked;
        ColLocation.IsChecked = isChecked;
        ColType.IsChecked = isChecked;
        ColLevel.IsChecked = isChecked;
        ColContent.IsChecked = isChecked;
        if (isChecked)
        {
            for (int i = 0; i <= 7; i++)
                _visibleColumns.Add(i);
        }
        else
        {
            _visibleColumns.Clear();
        }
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
        if (sender is not ToggleButton btn || !int.TryParse(btn.Tag?.ToString(), out int col))
            return;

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
        // Debounce: restart the timer on every keystroke so the actual search only runs
        // once typing pauses, avoiding a re-search on every single character for large logs.
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void SearchDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _searchDebounceTimer.Stop();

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

        if (_plainLogLines is null)
            return;

        var search = LogSearchBox.Text;
        var lines = string.IsNullOrEmpty(search)
            ? _plainLogLines
            : _plainLogLines.Where(l => l.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();

        doc.Blocks.Add(new Paragraph(new Run(string.Join(Environment.NewLine, lines)))
        {
            Margin = new Thickness(0),
        });

        UpdateLogPreviewTitle(_plainLogLines.Count, string.IsNullOrEmpty(search) ? null : lines.Count);
        LogPreviewText.ScrollToEnd();
    }

    private void BtnOpenExternally_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentLogFilePath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(_currentLogFilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to open log file:\n{ex.Message}", "Open file", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LogPreviewClose_Click(object sender, RoutedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        LogPreviewBorder.Visibility = Visibility.Collapsed;
        LogPreviewText.Document.Blocks.Clear();
        LogFilterBar.Visibility = Visibility.Collapsed;
        BtnToggleFilters.Visibility = Visibility.Collapsed;
        LogSearchBox.Visibility = Visibility.Collapsed;
        LogSearchBox.Text = "";
        _parsedSLEntries = null;
        _plainLogLines = null;
        _currentLogFilePath = "";
        _activeFilters.Clear();
        _visibleColumns.Clear();
    }

    private void LogFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LogFileButtonData data })
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", data.Path));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to open folder: {ex.Message}");
            }
        }
    }
}
