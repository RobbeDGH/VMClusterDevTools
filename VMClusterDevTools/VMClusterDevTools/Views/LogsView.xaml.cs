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
using VMClusterDevTools.Services;

namespace VMClusterDevTools.Views;

public partial class LogsView : UserControl
{
    private static readonly (string Category, string FileName, string PathTemplate, bool IsSLLogFile)[] LogFiles =
    [
        ("Folders", "Logging", @"\\{agent}\c$\Skyline DataMiner\Logging\", false),
        ("Folders", "DxMs (Data)", @"\\{agent}\c$\ProgramData\Skyline Communications\", false),
        ("Folders", "Upgrades", @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner Orchestrator\Logs\Upgrades", false),

        ("Native", "SLErrors", @"\\{agent}\c$\Skyline DataMiner\Logging\SLErrors.txt", true),
        ("Native", "SLWatchdog2", @"\\{agent}\c$\Skyline DataMiner\Logging\SLWatchdog2.txt", false),
        ("Native", "SLDataMiner", @"\\{agent}\c$\Skyline DataMiner\Logging\SLDataMiner.txt", true),
        ("Native", "SLDMS", @"\\{agent}\c$\Skyline DataMiner\Logging\SLDMS.txt", true),
        ("Native", "SLElement", @"\\{agent}\c$\Skyline DataMiner\Logging\SLElement.txt", true),
        ("Native", "SLSwarming", @"\\{agent}\c$\Skyline DataMiner\Logging\SLSwarming.txt", true),

        ("Managed", "SLNet", @"\\{agent}\c$\Skyline DataMiner\Logging\SLNet.txt", false),
        ("Managed", "SLDBConnection", @"\\{agent}\c$\Skyline DataMiner\Logging\SLDBConnection.txt", false),
        ("Managed", "SLCloudStorage", @"\\{agent}\c$\Skyline DataMiner\Logging\SLCloudStorage.txt", false),

        ("DxMs", "Orchestrator", @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner Orchestrator\Logs\SLOrchestrator.txt", false),
        ("DxMs", "StorageModule", @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner StorageModule\Logs\DataMiner StorageModule.txt", false),
        ("DxMs", "NodeRecovery", @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner NodeRecovery\Logs\DataMiner NodeRecovery.txt", false),
        ("DxMs", "APIGateway", @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner APIGateway\Logs\SLAPIGateway.txt", false),
        ("DxMs", "CloudGateway", @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner CloudGateway\Logs\SLCcaGateway.txt", false),
        ("DxMs", "DataAPI", @"\\{agent}\c$\ProgramData\Skyline Communications\DataMiner DataAPI\Logs\SLDataApi.txt", false),

        ("Others", "NATS Server", @"\\{agent}\c$\Program Files\Skyline Communications\DataMiner BrokerGateway\nats-server\nats-server.log", false),
    ];

    private const int LogPreviewLineCount = 10_000;
    private const int LogPreviewReadBufferSize = 64 * 1024;

    private record LogFileButtonData(string Path, bool IsSLLogFile);
    private record LogPreviewContent(List<string> Lines, bool IsTruncated);
    private record DiscoveredLogFile(
        string Category,
        string FileName,
        string Path,
        bool IsSLLogFile,
        bool IsFolder,
        bool IsSecondary,
        bool Exists,
        string GroupKey);
    private record SLLogEntry(string Level, string[] Fields, string[] ContinuationLines);

    private static readonly Regex s_slLogStartPattern =
        new(@"^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}\.\d{3}\|", RegexOptions.Compiled);

    private static readonly int[] s_defaultColumns = [0, 3, 4, 5, 6, 7];

    private AppConfig _appConfig = new();
    private Cluster? _selectedCluster;
    private Agent? _selectedLogAgent;
    private List<SLLogEntry>? _parsedSLEntries;
    private List<string>? _plainLogLines;
    private readonly HashSet<string> _activeFilters = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _visibleColumns = [];
    private readonly DispatcherTimer _searchDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private string _currentLogFileName = "";
    private string _currentLogFilePath = "";
    private string _currentLogFileAgentRelativePath = "";
    private bool _isLogPreviewTruncated;
    private int _logFileLoadVersion;
    private int _previewLoadVersion;
    public event Action<Cluster?>? ClusterChanged;

    public LogsView()
    {
        InitializeComponent();
        _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;
    }

    public void Activate(AppConfig config, Cluster? selectedCluster)
    {
        _appConfig = config;
        _selectedCluster = selectedCluster ?? _appConfig.Clusters.FirstOrDefault();
        LogClusterSelector.ItemsSource = _appConfig.Clusters;

        var toSelect = _selectedCluster;
        if (toSelect is not null)
        {
            LogClusterSelector.SelectedItem = null;
            LogClusterSelector.SelectedItem = toSelect;
        }
        else
        {
            _selectedCluster = null;
            _selectedLogAgent = null;
            LogClusterSelector.SelectedItem = null;
            LogAgentSelector.Items.Clear();
            _ = PopulateLogFilesAsync(null);
        }
    }

    private void LogClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogClusterSelector.SelectedItem is Cluster cluster)
        {
            _selectedCluster = cluster;
            ClusterChanged?.Invoke(cluster);
            PopulateLogAgentButtons(cluster.Agents);
            if (cluster.Agents.Count > 0)
                SelectLogAgent(cluster.Agents[0]);
            else
            {
                _selectedLogAgent = null;
                _ = PopulateLogFilesAsync(null);
            }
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
        _selectedLogAgent = agent;
        foreach (var item in LogAgentSelector.Items)
        {
            if (item is ToggleButton tb)
                tb.IsChecked = ReferenceEquals(tb.Tag, agent);
        }

        _ = PopulateLogFilesAsync(agent);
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

        _selectedLogAgent = clicked.Tag as Agent;
        _ = PopulateLogFilesAsync(_selectedLogAgent);
    }

    private async Task PopulateLogFilesAsync(Agent? agent)
    {
        var version = ++_logFileLoadVersion;
        LogFilePanel.Children.Clear();

        if (agent is null)
        {
            LogFilesLoadingOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        LogFilesLoadingOverlay.Visibility = Visibility.Visible;
        LogFilesLoadingProgress.Maximum = LogFiles.Length;
        LogFilesLoadingProgress.Value = 0;
        LogFilesLoadingText.Text = $"Loading log files (0/{LogFiles.Length})...";
        var progress = new Progress<int>(completed =>
        {
            if (version != _logFileLoadVersion)
                return;

            LogFilesLoadingProgress.Value = completed;
            LogFilesLoadingText.Text = $"Loading log files ({completed}/{LogFiles.Length})...";
        });
        var reachability = await AgentReachability.CheckAsync(agent.Hostname, CancellationToken.None);
        if (version != _logFileLoadVersion)
            return;

        if (!reachability.IsReachable)
        {
            LogFilesLoadingText.Text = $"Agent is unreachable: {reachability.Detail}";
            return;
        }

        var files = await Task.Run(() => DiscoverLogFiles(agent.Hostname, progress));
        if (version != _logFileLoadVersion)
            return;

        RenderLogFiles(files);
        LogFilesLoadingOverlay.Visibility = Visibility.Collapsed;
    }

    private static List<DiscoveredLogFile> DiscoverLogFiles(string agent, IProgress<int> progress)
    {
        var discovered = new List<DiscoveredLogFile>();
        for (var index = 0; index < LogFiles.Length; index++)
        {
            var (category, fileName, template, isSLLogFile) = LogFiles[index];
            var resolvedPath = template.Replace("{agent}", agent, StringComparison.OrdinalIgnoreCase);
            var isFolder = category == "Folders";
            bool exists;
            try
            {
                exists = isFolder ? Directory.Exists(resolvedPath) : File.Exists(resolvedPath);
            }
            catch (IOException)
            {
                exists = false;
            }
            catch (UnauthorizedAccessException)
            {
                exists = false;
            }

            discovered.Add(new DiscoveredLogFile(category, fileName, resolvedPath, isSLLogFile, isFolder, false, exists, resolvedPath));
            if (isFolder)
            {
                progress.Report(index + 1);
                continue;
            }

            var directory = Path.GetDirectoryName(resolvedPath) ?? "";
            var baseName = Path.GetFileNameWithoutExtension(resolvedPath);
            var extension = Path.GetExtension(resolvedPath);
            try
            {
                // Rollovers are looked up even when the base file is absent, because some DxMs only
                // ever write numbered files such as "SLOrchestrator_025.txt".
                if (!Directory.Exists(directory))
                {
                    progress.Report(index + 1);
                    continue;
                }

                var backupPath = Path.Combine(directory, baseName + "_BAK" + extension);
                if (File.Exists(backupPath))
                    discovered.Add(new DiscoveredLogFile(category, "BAK", backupPath, isSLLogFile, false, true, true, resolvedPath));

                foreach (var rollover in Directory.GetFiles(directory, baseName + "*" + extension)
                    .Where(path =>
                    {
                        var name = Path.GetFileNameWithoutExtension(path);
                        if (name == baseName || name == baseName + "_BAK")
                            return false;

                        var suffix = name[baseName.Length..].TrimStart('_');
                        return suffix.Length > 0 && suffix.All(char.IsDigit);
                    })
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    var rolloverName = Path.GetFileNameWithoutExtension(rollover);
                    discovered.Add(new DiscoveredLogFile(
                        category,
                        rolloverName[baseName.Length..].TrimStart('_'),
                        rollover,
                        isSLLogFile,
                        false,
                        true,
                        true,
                        resolvedPath));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            progress.Report(index + 1);
        }

        return discovered;
    }

    private void RenderLogFiles(List<DiscoveredLogFile> files)
    {
        LogFilePanel.Children.Clear();
        var categories = files.GroupBy(file => file.Category).ToList();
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
            foreach (var primaryFile in group.Where(file => !file.IsSecondary))
            {
                var logFileBtnStyle = (Style)FindResource("LogFileButtonStyle");
                var logFileSecBtnStyle = (Style)FindResource("LogFileSecondaryButtonStyle");

                var row = new StackPanel { Orientation = Orientation.Horizontal };
                var btn = new Button
                {
                    Style = logFileBtnStyle,
                    Cursor = Cursors.Hand,
                    Tag = new LogFileButtonData(primaryFile.Path, primaryFile.IsSLLogFile),
                    ToolTip = primaryFile.Path,
                };

                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                sp.Children.Add(new TextBlock
                {
                    Text = primaryFile.Exists ? "\u2714" : "\u2718",
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = (Brush)FindResource(primaryFile.Exists ? "GreenBrush" : "RedBrush"),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                sp.Children.Add(new TextBlock
                {
                    Text = primaryFile.FileName,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                btn.Content = sp;
                btn.Click += primaryFile.IsFolder ? LogFolderButton_Click : LogFileButton_Click;
                btn.IsEnabled = primaryFile.Exists;
                row.Children.Add(btn);

                foreach (var secondaryFile in group.Where(file =>
                    file.IsSecondary && file.GroupKey == primaryFile.GroupKey))
                {
                    var secondaryButton = new Button
                    {
                        Content = secondaryFile.FileName,
                        Style = logFileSecBtnStyle,
                        Cursor = Cursors.Hand,
                        Tag = new LogFileButtonData(secondaryFile.Path, secondaryFile.IsSLLogFile),
                        ToolTip = secondaryFile.Path,
                    };
                    secondaryButton.Click += LogFileButton_Click;
                    row.Children.Add(secondaryButton);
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

        _ = ShowLogPreviewAsync(data.Path, data.IsSLLogFile);
    }

    private async Task ShowLogPreviewAsync(string path, bool isSLLogFile)
    {
        var version = ++_previewLoadVersion;
        LogPreviewLoadingOverlay.Visibility = Visibility.Visible;
        LogPreviewBorder.Visibility = Visibility.Visible;
        LogPreviewTitle.Text = $"Loading {Path.GetFileName(path)}...";

        try
        {
            var preview = await Task.Run(() => ReadLogPreviewLines(path));
            if (version != _previewLoadVersion)
                return;

            var lines = preview.Lines;
            LogPreviewTitle.Text = Path.GetFileName(path);
            _currentLogFileName = Path.GetFileName(path);
            _currentLogFilePath = path;
            _currentLogFileAgentRelativePath = _selectedLogAgent is null
                ? ""
                : GetAgentRelativePath(path, _selectedLogAgent.Hostname) ?? "";
            _isLogPreviewTruncated = preview.IsTruncated;
            BtnOpenExternally.ToolTip = $"Open {_currentLogFileName} in the default program";
            LogPreviewBorder.Visibility = Visibility.Visible;
            LogSearchBox.Visibility = Visibility.Visible;
            LogSearchBox.Text = "";
            LogHighlightBox.Visibility = Visibility.Visible;
            LogHighlightBox.Text = "";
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
        finally
        {
            if (version == _previewLoadVersion)
                LogPreviewLoadingOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private static LogPreviewContent ReadLogPreviewLines(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var startPosition = FindPreviewStartPosition(fs, LogPreviewLineCount);
        fs.Seek(startPosition, SeekOrigin.Begin);
        using var reader = new StreamReader(fs);
        var lines = new List<string>(LogPreviewLineCount);
        while (reader.ReadLine() is { } line && lines.Count < LogPreviewLineCount)
            lines.Add(line);

        return new LogPreviewContent(lines, startPosition > 0);
    }

    private static long FindPreviewStartPosition(FileStream stream, int maxLines)
    {
        if (stream.Length == 0 || HasUtf16ByteOrderMark(stream))
            return 0;

        var buffer = new byte[LogPreviewReadBufferSize];
        var requiredLineFeeds = maxLines;
        stream.Seek(-1, SeekOrigin.End);
        if (stream.ReadByte() == '\n')
            requiredLineFeeds++;

        var position = stream.Length;
        while (position > 0)
        {
            var bytesToRead = (int)Math.Min(buffer.Length, position);
            position -= bytesToRead;
            stream.Seek(position, SeekOrigin.Begin);
            var bytesRead = stream.Read(buffer, 0, bytesToRead);

            for (var i = bytesRead - 1; i >= 0; i--)
            {
                if (buffer[i] != '\n' || --requiredLineFeeds > 0)
                    continue;

                return position + i + 1;
            }
        }

        return 0;
    }

    private static bool HasUtf16ByteOrderMark(FileStream stream)
    {
        if (stream.Length < 2)
            return false;

        stream.Seek(0, SeekOrigin.Begin);
        var firstByte = stream.ReadByte();
        var secondByte = stream.ReadByte();
        return (firstByte == 0xff && secondByte == 0xfe) ||
            (firstByte == 0xfe && secondByte == 0xff);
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

        var paragraph = new Paragraph
        {
            Margin = new Thickness(0),
        };
        foreach (var entry in visible)
        {
            AddHighlightedText(
                paragraph,
                $"{BuildDisplayLine(entry)}{Environment.NewLine}",
                GetLogLevelBrush(entry.Level));
        }
        doc.Blocks.Add(paragraph);

        UpdateLogPreviewTitle(_parsedSLEntries.Count, string.IsNullOrEmpty(search) ? null : visible.Count);
        LogPreviewText.ScrollToEnd();
    }

    /// <summary>Updates the preview title with the total line count, and — while searching — the number of matching lines.</summary>
    private void UpdateLogPreviewTitle(int totalCount, int? matchingCount)
    {
        var title = matchingCount is { } matched
            ? $"{_currentLogFileName} ({totalCount:N0} lines, {matched:N0} matching)"
            : $"{_currentLogFileName} ({totalCount:N0} lines)";
        LogPreviewTitle.Text = _isLogPreviewTruncated
            ? $"{title} - showing latest {LogPreviewLineCount:N0} lines"
            : title;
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

    private void AddHighlightedText(Paragraph paragraph, string text, Brush foreground)
    {
        var highlight = LogHighlightBox.Text.Trim();
        if (string.IsNullOrEmpty(highlight))
        {
            paragraph.Inlines.Add(new Run(text) { Foreground = foreground });
            return;
        }

        var startIndex = 0;
        while (startIndex < text.Length)
        {
            var matchIndex = text.IndexOf(highlight, startIndex, StringComparison.OrdinalIgnoreCase);
            if (matchIndex < 0)
            {
                paragraph.Inlines.Add(new Run(text[startIndex..]) { Foreground = foreground });
                break;
            }

            if (matchIndex > startIndex)
                paragraph.Inlines.Add(new Run(text[startIndex..matchIndex]) { Foreground = foreground });

            paragraph.Inlines.Add(new Run(text.Substring(matchIndex, highlight.Length))
            {
                Background = (Brush)FindResource("AccentBrush"),
                Foreground = (Brush)FindResource("AccentFgBrush"),
                FontWeight = FontWeights.SemiBold,
            });
            startIndex = matchIndex + highlight.Length;
        }
    }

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
        ScheduleLogPreviewRender();
    }

    private void LogHighlightBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ScheduleLogPreviewRender();
    }

    private void ScheduleLogPreviewRender()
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

        var paragraph = new Paragraph
        {
            Margin = new Thickness(0),
        };
        foreach (var (line, index) in lines.Select((line, index) => (line, index)))
        {
            AddHighlightedText(paragraph, line, (Brush)FindResource("TextBrush"));
            if (index < lines.Count - 1)
                paragraph.Inlines.Add(new LineBreak());
        }

        doc.Blocks.Add(paragraph);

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

    private async void BtnOpenOnAllAgents_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentLogFileAgentRelativePath))
        {
            MessageBox.Show("The selected logfile cannot be mapped to the other agents.",
                "Open on all agents", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await OpenLogFileOnAllAgentsAsync(_currentLogFileAgentRelativePath, _currentLogFileName);
    }

    private async void BtnOpenCustomLogFile_Click(object sender, RoutedEventArgs e)
    {
        var path = ShowCustomLogFileDialog();
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (!TryGetCustomAgentRelativePath(path, out var relativePath, out var error))
        {
            MessageBox.Show(error, "Open custom logfile", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await OpenLogFileOnAllAgentsAsync(relativePath, Path.GetFileName(path));
    }

    private async Task OpenLogFileOnAllAgentsAsync(string agentRelativePath, string fileName)
    {
        var cluster = _selectedCluster ?? LogClusterSelector.SelectedItem as Cluster;
        if (cluster is null || cluster.Agents.Count == 0)
        {
            MessageBox.Show("Select a cluster with at least one agent first.",
                "Open logfile", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var checks = await Task.WhenAll(cluster.Agents.Select(agent =>
            CheckLogFileTargetAsync(agent, agentRelativePath)));
        var failures = checks.Where(result => !result.Success).ToList();
        if (failures.Count > 0)
        {
            var details = string.Join(Environment.NewLine,
                failures.Select(result => $"• {result.Agent}: {result.Error}"));
            MessageBox.Show($"No files were opened because the preflight failed:{Environment.NewLine}{details}",
                "Open logfile", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var openFailures = new List<string>();
        foreach (var check in checks)
        {
            try
            {
                Process.Start(new ProcessStartInfo(check.Path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                openFailures.Add($"{check.Agent}: {ex.Message}");
            }
        }

        if (openFailures.Count > 0)
        {
            var details = string.Join(Environment.NewLine, openFailures.Select(failure => $"• {failure}"));
            MessageBox.Show($"Some copies of '{fileName}' could not be opened:{Environment.NewLine}{details}",
                "Open logfile", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static async Task<LogFileTargetCheck> CheckLogFileTargetAsync(Agent agent, string agentRelativePath)
    {
        var path = BuildAgentPath(agent.Hostname, agentRelativePath);
        var reachability = await AgentReachability.CheckAsync(agent.Hostname, CancellationToken.None);
        if (!reachability.IsReachable)
            return new LogFileTargetCheck(agent.Hostname, path, false, $"agent unreachable ({reachability.Detail})");

        try
        {
            if (!File.Exists(path))
                return new LogFileTargetCheck(agent.Hostname, path, false, "file not found");
        }
        catch (IOException ex)
        {
            return new LogFileTargetCheck(agent.Hostname, path, false, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new LogFileTargetCheck(agent.Hostname, path, false, ex.Message);
        }

        return new LogFileTargetCheck(agent.Hostname, path, true, "");
    }

    private string? ShowCustomLogFileDialog()
    {
        var dialog = new CustomLogFileWindow
        {
            Owner = Window.GetWindow(this),
        };
        return dialog.ShowDialog() == true ? dialog.FilePath : null;
    }

    private bool TryGetCustomAgentRelativePath(string path, out string relativePath, out string error)
    {
        relativePath = "";
        error = "";
        try
        {
            var pastedPath = path.Trim().Trim('"').Trim();
            var fullPath = Path.GetFullPath(pastedPath);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(fullPath) || !Path.IsPathRooted(fullPath))
            {
                error = "Enter a fully qualified Windows path, for example C:\\Skyline DataMiner\\Logging\\Custom.txt.";
                return false;
            }

            relativePath = $"{root.TrimEnd('\\').Replace(':', '$')}\\{fullPath[root.Length..].TrimStart('\\')}";
            return true;
        }
        catch (ArgumentException)
        {
            error = "The logfile path is not valid.";
            return false;
        }
    }

    private static string BuildAgentPath(string hostname, string agentRelativePath) =>
        $@"\\{hostname}\{agentRelativePath}";

    private static string? GetAgentRelativePath(string path, string hostname)
    {
        var prefix = $@"\\{hostname}\";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? path[prefix.Length..]
            : null;
    }

    private sealed record LogFileTargetCheck(string Agent, string Path, bool Success, string Error);

    private void LogPreviewClose_Click(object sender, RoutedEventArgs e)
    {
        _searchDebounceTimer.Stop();
        ++_previewLoadVersion;
        LogPreviewLoadingOverlay.Visibility = Visibility.Collapsed;
        LogPreviewBorder.Visibility = Visibility.Collapsed;
        LogPreviewText.Document.Blocks.Clear();
        LogFilterBar.Visibility = Visibility.Collapsed;
        BtnToggleFilters.Visibility = Visibility.Collapsed;
        LogSearchBox.Visibility = Visibility.Collapsed;
        LogSearchBox.Text = "";
        LogHighlightBox.Visibility = Visibility.Collapsed;
        LogHighlightBox.Text = "";
        _parsedSLEntries = null;
        _plainLogLines = null;
        _currentLogFilePath = "";
        _currentLogFileAgentRelativePath = "";
        _isLogPreviewTruncated = false;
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
