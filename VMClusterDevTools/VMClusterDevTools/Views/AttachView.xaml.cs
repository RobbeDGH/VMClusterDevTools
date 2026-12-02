using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools.Views;

public partial class AttachView : UserControl
{
    private static readonly (string Category, AttachProcessConfig Process)[] AttachProcesses =
    [
        ("Core", new AttachProcessConfig { DisplayName = "SLNet", ProcessName = "SLNet", SolutionName = "SLNet", CodeType = CodeType.ManagedFramework }),
        ("Core", new AttachProcessConfig { DisplayName = "SLDataGateway", ProcessName = "SLDataGateway", SolutionName = "SLDataGateway", CodeType = CodeType.Native }),
        ("Core", new AttachProcessConfig { DisplayName = "SLDataMiner", ProcessName = "SLDataMiner", SolutionName = "SLDataMiner", CodeType = CodeType.Native }),
        ("Core", new AttachProcessConfig { DisplayName = "SLDMS", ProcessName = "SLDMS", SolutionName = "SLDMS", CodeType = CodeType.Native }),
        ("Core", new AttachProcessConfig { DisplayName = "SLElement", ProcessName = "SLElement", SolutionName = "SLElement", CodeType = CodeType.Native }),

        ("DxMs", new AttachProcessConfig { DisplayName = "Orchestrator", ProcessName = "DataMiner Orchestrator", SolutionName = "SLOrchestrator", CodeType = CodeType.ManagedCore }),
        ("DxMs", new AttachProcessConfig { DisplayName = "NodeRecovery", ProcessName = "DataMiner NodeRecovery", SolutionName = "NodeRecovery", CodeType = CodeType.ManagedCore }),
        ("DxMs", new AttachProcessConfig { DisplayName = "StorageModule", ProcessName = "DataMiner StorageModule", SolutionName = "StorageModule", CodeType = CodeType.ManagedCore }),
        ("DxMs", new AttachProcessConfig { DisplayName = "APIGateway", ProcessName = "DataMiner APIGateway", SolutionName = "APIGateway", CodeType = CodeType.ManagedCore }),
        ("DxMs", new AttachProcessConfig { DisplayName = "ArtifactDeployer", ProcessName = "DataMiner ArtifactDeployer", SolutionName = "ArtifactDeployer", CodeType = CodeType.ManagedCore }),
    ];

    private static readonly TimeSpan VisualStudioOperationTimeout = TimeSpan.FromSeconds(5);

    private AppConfig _appConfig = new();
    private int _attachProcessLoadVersion;
    private int _attachmentRefreshVersion;
    private bool _isSelectingAttachAgent;
    private readonly SemaphoreSlim _visualStudioOperationGate = new(1, 1);
    private CancellationTokenSource? _indicatorRefreshCts;
    public event Action<Cluster?>? ClusterChanged;

    public AttachView()
    {
        InitializeComponent();
    }

    public void Activate(AppConfig config, Cluster? selectedCluster)
    {
        _appConfig = config;
        AttachClusterSelector.ItemsSource = _appConfig.Clusters;

        var toSelect = selectedCluster ?? _appConfig.Clusters.FirstOrDefault();
        if (toSelect is not null)
        {
            AttachClusterSelector.SelectedItem = null;
            AttachClusterSelector.SelectedItem = toSelect;
        }
        else
        {
            AttachClusterSelector.SelectedItem = null;
            AttachAgentSelector.Items.Clear();
            PopulateAttachProcesses(null);
        }

        _ = RefreshAttachedProcessesAsync();
    }

    private void AttachClusterSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AttachClusterSelector.SelectedItem is Cluster cluster)
        {
            ClusterChanged?.Invoke(cluster);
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
        _isSelectingAttachAgent = true;
        try
        {
            foreach (var item in AttachAgentSelector.Items)
            {
                if (item is ToggleButton tb)
                    tb.IsChecked = ReferenceEquals(tb.Tag, agent);
            }
        }
        finally
        {
            _isSelectingAttachAgent = false;
        }

        PopulateAttachProcesses(agent);
    }

    private void AttachAgentToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (_isSelectingAttachAgent || sender is not ToggleButton clicked)
            return;

        foreach (var item in AttachAgentSelector.Items)
        {
            if (item is ToggleButton tb && tb != clicked)
                tb.IsChecked = false;
        }

        PopulateAttachProcesses(clicked.Tag as Agent);
    }

    private void PopulateAttachProcesses(Agent? agent)
    {
        CancelIndicatorRefresh();
        var version = ++_attachProcessLoadVersion;
        AttachProcessPanel.Children.Clear();

        if (agent is null)
            return;

        var categories = AttachProcesses.GroupBy(p => p.Category).ToList();
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        for (int i = 0; i < categories.Count; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var logFileBtnStyle = (Style)FindResource("LogFileButtonStyle");
        var indicators = new List<(Button Button, TextBlock Indicator, AttachProcessConfig Process)>();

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
                    IsEnabled = false,
                    ToolTip = "Checking attach availability...",
                };
                ToolTipService.SetShowOnDisabled(btn, true);

                var sp = new StackPanel { Orientation = Orientation.Horizontal };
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

                indicators.Add((btn, indicator, process));
            }

            Grid.SetRow(stack, 1);
            Grid.SetColumn(stack, col);
            grid.Children.Add(stack);
        }

        AttachProcessPanel.Children.Add(grid);
        var cts = new CancellationTokenSource();
        _indicatorRefreshCts = cts;
        _ = RefreshAttachIndicatorsAsync(agent, indicators, version, cts.Token);
    }

    private async Task RefreshAttachIndicatorsAsync(
        Agent agent,
        List<(Button Button, TextBlock Indicator, AttachProcessConfig Process)> indicators,
        int version,
        CancellationToken ct)
    {
        var hostname = agent.Hostname;
        AgentReachabilityResult reachability;
        try
        {
            reachability = await AgentReachability.CheckAsync(hostname, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }

        if (ct.IsCancellationRequested || version != _attachProcessLoadVersion)
            return;

        if (!reachability.IsReachable)
        {
            foreach (var (button, indicator, process) in indicators)
            {
                SetAttachAvailability(button, indicator, process,
                    new(false, $"Agent '{hostname}' is unreachable: {reachability.Detail}"));
            }

            return;
        }

        foreach (var (button, indicator, process) in indicators)
        {
            try
            {
                await _visualStudioOperationGate.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            AttachAvailability availability;
            try
            {
                availability = await Task.Run(() => VisualStudioHelper.GetAttachAvailability(hostname, process), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                _visualStudioOperationGate.Release();
            }

            if (ct.IsCancellationRequested || version != _attachProcessLoadVersion)
                return;

            SetAttachAvailability(button, indicator, process, availability);
        }
    }

    private static void SetAttachAvailability(
        Button button, TextBlock indicator, AttachProcessConfig process, AttachAvailability availability)
    {
        button.IsEnabled = availability.CanAttach;
        button.ToolTip = $"{process.ProcessName} ({process.CodeType.ToDisplayString()})\nSolution: {process.SolutionName}" +
            (availability.CanAttach ? "" : $"\n\n{availability.Reason}\nClick Refresh to check again.");
        indicator.Text = availability.CanAttach ? "\u2714" : "\u2718";
        indicator.SetResourceReference(TextBlock.ForegroundProperty, availability.CanAttach ? "GreenBrush" : "RedBrush");
    }

    private void RefreshSelectedAgentAvailability()
    {
        var agent = AttachAgentSelector.Items.OfType<ToggleButton>()
            .FirstOrDefault(button => button.IsChecked == true)?.Tag as Agent;
        PopulateAttachProcesses(agent);
    }

    private async void AttachProcessButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AttachProcessConfig process } button)
            return;

        Agent? agent = null;
        foreach (var item in AttachAgentSelector.Items)
        {
            if (item is ToggleButton { IsChecked: true, Tag: Agent a })
            {
                agent = a;
                break;
            }
        }

        if (agent is null)
            return;

        button.IsEnabled = false;
        button.ToolTip = "Attaching debugger...";
        CancelIndicatorRefresh();
        try
        {
            await AttachToProcessAsync(agent, process);
            await RefreshAttachedProcessesAsync();
        }
        finally
        {
            RefreshSelectedAgentAvailability();
        }
    }

    private async Task AttachToProcessAsync(Agent agent, AttachProcessConfig process)
    {
        try
        {
            var reachability = await AgentReachability.CheckAsync(agent.Hostname, CancellationToken.None);
            if (!reachability.IsReachable)
            {
                LogAttach($"{agent.Hostname} is unreachable: {reachability.Detail}");
                return;
            }

            await _visualStudioOperationGate.WaitAsync();
            try
            {
                await Task.Run(() => VisualStudioHelper.AttachToRemoteProcess(agent.Hostname, process, LogAttach));
            }
            finally
            {
                _visualStudioOperationGate.Release();
            }
        }
        catch (Exception ex)
        {
            LogAttach($"Failed: {ex.Message}");
        }
    }

    private void LogAttach(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => LogAttach(message));
            return;
        }

        AttachOutputLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        AttachOutputLog.ScrollToEnd();
    }

    private async void BtnRefreshAttachments_Click(object sender, RoutedEventArgs e)
    {
        RefreshSelectedAgentAvailability();
        await RefreshAttachedProcessesAsync();
    }

    private async void DetachAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DebugAttachmentInfo attachment } button)
            return;

        button.IsEnabled = false;
        try
        {
            await WaitForVisualStudioOperationGateAsync();
            var detachTask = Task.Run(() => VisualStudioHelper.DetachProcess(attachment));
            try
            {
                if (await Task.WhenAny(detachTask, Task.Delay(VisualStudioOperationTimeout)) != detachTask)
                {
                    _ = CompleteTimedOutDetachAsync(detachTask, attachment);
                    RemoveAttachmentRow(attachment);
                    LogAttach($"Detach request for {attachment.ProcessFileName} is still completing in Visual Studio.");
                    return;
                }

                await detachTask;
                LogAttach($"Detached {attachment.ProcessFileName} from {attachment.Hostname}.");
            }
            finally
            {
                _visualStudioOperationGate.Release();
            }

            await RefreshAttachedProcessesAsync();
        }
        catch (Exception ex)
        {
            LogAttach($"Failed to detach {attachment.ProcessFileName}: {ex.Message}");
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void RemoveAttachmentRow(DebugAttachmentInfo attachment)
    {
        if (AttachedProcessesGrid.ItemsSource is not IEnumerable<DebugAttachmentInfo> attachments)
            return;

        RenderAttachedProcesses(attachments
            .Where(candidate => candidate.VisualStudioProcessId != attachment.VisualStudioProcessId
                                || candidate.ProcessId != attachment.ProcessId
                                || !string.Equals(candidate.ProcessName, attachment.ProcessName, StringComparison.OrdinalIgnoreCase)
                                || !string.Equals(candidate.TransportQualifier, attachment.TransportQualifier, StringComparison.OrdinalIgnoreCase))
            .ToList());
    }

    private async Task CompleteTimedOutDetachAsync(Task detachTask, DebugAttachmentInfo attachment)
    {
        try
        {
            await detachTask;
            LogAttach($"Detached {attachment.ProcessFileName} from {attachment.Hostname}.");
            await RefreshAttachedProcessesAsync();
        }
        catch (Exception ex)
        {
            LogAttach($"Failed to detach {attachment.ProcessFileName}: {ex.Message}");
        }
    }

    private async Task RefreshAttachedProcessesAsync()
    {
        var version = ++_attachmentRefreshVersion;
        BtnRefreshAttachments.IsEnabled = false;

        try
        {
            await WaitForVisualStudioOperationGateAsync();
            IReadOnlyList<DebugAttachmentInfo> attachments;
            try
            {
                var processNames = AttachProcesses.Select(entry => entry.Process.ProcessName).ToArray();
                var getAttachmentsTask = Task.Run(() => VisualStudioHelper.GetAttachedProcesses(processNames));
                if (await Task.WhenAny(getAttachmentsTask, Task.Delay(VisualStudioOperationTimeout)) != getAttachmentsTask)
                {
                    _ = CompleteTimedOutRefreshAsync(getAttachmentsTask, version);
                    throw new TimeoutException("Visual Studio did not respond while refreshing current attachments.");
                }

                attachments = await getAttachmentsTask;
            }
            finally
            {
                _visualStudioOperationGate.Release();
            }

            if (version != _attachmentRefreshVersion)
                return;

            RenderAttachedProcesses(attachments);
        }
        catch (Exception ex)
        {
            if (version == _attachmentRefreshVersion)
            {
                LogAttach($"Could not refresh current attachments: {ex.Message}");
                if (AttachedProcessesGrid.ItemsSource is not null)
                {
                    LogAttach("Showing the last successful attachment list. Refresh to retry.");
                    return;
                }

                AttachedProcessesGrid.Visibility = Visibility.Collapsed;
                AttachmentStatusText.Text = $"Could not read current attachments: {ex.Message}";
                AttachmentStatusText.SetResourceReference(TextBlock.ForegroundProperty, "RedBrush");
                AttachmentStatusText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (version == _attachmentRefreshVersion)
                BtnRefreshAttachments.IsEnabled = true;
        }
    }

    private async Task CompleteTimedOutRefreshAsync(
        Task<IReadOnlyList<DebugAttachmentInfo>> getAttachmentsTask,
        int version)
    {
        try
        {
            var attachments = await getAttachmentsTask;
            if (version != _attachmentRefreshVersion)
                return;

            RenderAttachedProcesses(attachments);
        }
        catch (Exception ex)
        {
            LogAttach($"Failed to refresh current attachments: {ex.Message}");
        }
    }

    private async Task WaitForVisualStudioOperationGateAsync()
    {
        using var timeoutCts = new CancellationTokenSource(VisualStudioOperationTimeout);
        try
        {
            await _visualStudioOperationGate.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("Visual Studio is still completing another automation operation.");
        }
    }

    private void RenderAttachedProcesses(IReadOnlyList<DebugAttachmentInfo> attachments)
    {
        if (attachments.Count == 0)
        {
            AttachedProcessesGrid.ItemsSource = null;
            AttachedProcessesGrid.Visibility = Visibility.Collapsed;
            AttachmentStatusText.Text = "No active debugger attachments.";
            AttachmentStatusText.SetResourceReference(TextBlock.ForegroundProperty, "SubtextBrush");
            AttachmentStatusText.Visibility = Visibility.Visible;
            return;
        }

        AttachedProcessesGrid.ItemsSource = attachments
            .OrderBy(attachment => attachment.VisualStudioProcessId)
            .ThenBy(attachment => attachment.Hostname)
            .ThenBy(attachment => attachment.ProcessName)
            .ToList();
        AttachedProcessesGrid.Visibility = Visibility.Visible;
        AttachmentStatusText.Visibility = Visibility.Collapsed;
    }

    private void CancelIndicatorRefresh()
    {
        _indicatorRefreshCts?.Cancel();
        _indicatorRefreshCts?.Dispose();
        _indicatorRefreshCts = null;
    }

    private void BtnClearAttachLog_Click(object sender, RoutedEventArgs e)
    {
        AttachOutputLog.Clear();
    }
}
