using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using VMClusterDevTools.Models;
using VMClusterDevTools.Services;

namespace VMClusterDevTools.Views;

public partial class SettingsView : UserControl
{
    private readonly AppConfig _config;
    private readonly string _configPath;
    private readonly Action<string> _applyTheme;

    private readonly List<Cluster> _clusters;
    private readonly List<DeployAction> _actions;
    private readonly ObservableCollection<ValidationResultRow> _validationResults = [];
    private bool _suppressStepEvents;
    private bool _suppressAgentNameEvents;
    private bool _isValidatingCluster;
    private Point? _clusterDragStart;
    private Point? _agentDragStart;
    private Point? _actionDragStart;
    private Point? _stepDragStart;
    private DropInsertionAdorner? _clusterDropAdorner;
    private DropInsertionAdorner? _agentDropAdorner;
    private DropInsertionAdorner? _actionDropAdorner;
    private DropInsertionAdorner? _stepDropAdorner;

    public ObservableCollection<ReleaseFileNameRow> ReleaseFileNames { get; } = [];

    public event Action? Saved;
    public event Action? Cancelled;

    public SettingsView(AppConfig config, string configPath, Action<string> applyTheme, bool isDarkTheme)
    {
        InitializeComponent();

        _config = config;
        _configPath = configPath;
        _applyTheme = applyTheme;

        _clusters = config.Clusters
            .Select(c => new Cluster
            {
                Name = c.Name,
                Agents = c.Agents.Select(a => new Agent { Hostname = a.Hostname, Enabled = a.Enabled }).ToList()
            })
            .ToList();

        _actions = CloneActions(config.Actions);

        foreach (var (debugFileName, releaseFileName) in config.BuildConfigurationReleaseFileNames)
            ReleaseFileNames.Add(new ReleaseFileNameRow { DebugFileName = debugFileName, ReleaseFileName = releaseFileName });

        TxtPsExecPath.Text = config.PsExecPath;
        ClusterList.ItemsSource = _clusters;
        ActionList.ItemsSource = _actions;
        ValidationResults.ItemsSource = _validationResults;
        if (_clusters.Count > 0)
            ClusterList.SelectedIndex = 0;
        UpdateAgentPanel();
        UpdateActionDetail();
        UpdateStepEditor();
        UpdatePsExecStatus();
        UpdateThemeButton(isDarkTheme);
    }

    public void SelectAction(int index)
    {
        if (index < 0 || index >= _actions.Count)
            return;

        SettingsTabControl.SelectedItem = ActionsTab;
        ActionList.SelectedIndex = index;
        ActionList.ScrollIntoView(_actions[index]);
    }

    private void UpdateThemeButton(bool isDark)
    {
        BtnThemeToggle.Content = isDark ? "☀ Switch to light mode" : "🌙 Switch to dark mode";
        BtnThemeToggle.Tag = isDark ? "dark" : "light";
    }

    public sealed class ReleaseFileNameRow
    {
        public string DebugFileName { get; set; } = "";
        public string ReleaseFileName { get; set; } = "";
    }

    private void BtnAddReleaseFileName_Click(object sender, RoutedEventArgs e)
    {
        ReleaseFileNames.Add(new ReleaseFileNameRow());
    }

    private void BtnRemoveReleaseFileName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ReleaseFileNameRow row })
            ReleaseFileNames.Remove(row);
    }

    private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        var currentlyDark = (string)BtnThemeToggle.Tag == "dark";
        var newTheme = currentlyDark ? "light" : "dark";
        _applyTheme(newTheme);
        UpdateThemeButton(!currentlyDark);
    }

    // ── Action clone helper ───────────────────────────────────────────────────

    private static List<DeployAction> CloneActions(List<DeployAction> source)
    {
        var opts = new JsonSerializerOptions
        {
            WriteIndented = false,
            Converters = { new JsonStringEnumConverter(), new ActionStepConverter() },
            PropertyNameCaseInsensitive = true,
        };
        var json = JsonSerializer.Serialize(source, opts);
        return JsonSerializer.Deserialize<List<DeployAction>>(json, opts) ?? [];
    }

    // ── Cluster ───────────────────────────────────────────────────────────────

    private Cluster? SelectedCluster => ClusterList.SelectedItem as Cluster;

    private void ClusterList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isValidatingCluster)
            HideValidationResults();

        UpdateAgentPanel();
    }

    private void UpdateAgentPanel()
    {
        var cluster = SelectedCluster;
        bool hasCluster = cluster is not null;
        TxtClusterName.IsEnabled = hasCluster;
        AgentList.IsEnabled = hasCluster;
        UpdateValidateClusterButton();

        if (hasCluster)
        {
            TxtClusterName.Text = cluster!.Name;
            AgentList.ItemsSource = cluster.Agents;
            AgentList.SelectedIndex = cluster.Agents.Count > 0 ? 0 : -1;
        }
        else
        {
            TxtClusterName.Text = "";
            AgentList.ItemsSource = null;
        }

        UpdateAgentNameEditor();
        UpdateDuplicateAgentWarning();
    }

    private void UpdateValidateClusterButton() =>
        BtnValidateCluster.IsEnabled = !_isValidatingCluster && SelectedCluster is { Agents.Count: > 0 };

    private async void BtnValidateCluster_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCluster is not { } cluster || _isValidatingCluster)
            return;

        _isValidatingCluster = true;
        BtnValidateCluster.IsEnabled = false;
        ValidationResultsSplitterRow.Height = new GridLength(6);
        ValidationResultsRow.Height = new GridLength(1, GridUnitType.Star);
        ValidationResultsSplitter.Visibility = Visibility.Visible;
        ValidationResults.Visibility = Visibility.Visible;
        _validationResults.Clear();
        foreach (var agent in cluster.Agents)
            _validationResults.Add(new ValidationResultRow(agent.Hostname, "Checking...", null, "Checking...", null, "", ""));

        var validationConfig = new AppConfig
        {
            PsExecPath = TxtPsExecPath.Text.Trim(),
            UseWinRm = _config.UseWinRm,
        };
        var service = new DeployService(validationConfig, _ => _ => { });

        try
        {
            await Task.Run(() => service.ValidateClusterSetupAsync(cluster, UpdateValidationResult));
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Validation failed: {ex.Message}",
                "Validate setup",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _isValidatingCluster = false;
            UpdateAgentPanel();
        }
    }

    private void UpdateValidationResult(AgentSetupValidationResult result)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => UpdateValidationResult(result));
            return;
        }

        var index = _validationResults
            .Select((row, index) => (row, index))
            .FirstOrDefault(item => string.Equals(item.row.AgentName, result.AgentName, StringComparison.OrdinalIgnoreCase))
            .index;
        var details = string.Join(
            " ",
            new[] { result.AdminShareMessage, result.RemoteCommandMessage }
                .Where(message => !string.IsNullOrWhiteSpace(message)));
        _validationResults[index] = new ValidationResultRow(
            result.AgentName,
            result.IsAdminShareAccessible ? "Accessible" : "Unavailable",
            result.IsAdminShareAccessible,
            result.IsRemoteCommandSuccessful ? "OK" : "Failed",
            result.IsRemoteCommandSuccessful,
            result.RemoteTransport switch
            {
                RemoteTransport.WinRm => "WinRM",
                RemoteTransport.PsExec => "PsExec",
                _ => "",
            },
            details);
    }

    private void HideValidationResults()
    {
        ValidationResultsSplitterRow.Height = new GridLength(0);
        ValidationResultsRow.Height = new GridLength(0);
        ValidationResultsSplitter.Visibility = Visibility.Collapsed;
        ValidationResults.Visibility = Visibility.Collapsed;
        _validationResults.Clear();
    }

    private sealed record ValidationResultRow(
        string AgentName,
        string AdminShareStatus,
        bool? IsAdminShareAccessible,
        string RemoteCommandStatus,
        bool? IsRemoteCommandSuccessful,
        string Transport,
        string Details);

    private void TxtClusterName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SelectedCluster is not { } cluster) return;
        cluster.Name = TxtClusterName.Text;
        var idx = ClusterList.SelectedIndex;
        ClusterList.Items.Refresh();
        ClusterList.SelectedIndex = idx;
    }

    private void BtnAddCluster_Click(object sender, RoutedEventArgs e)
    {
        var cluster = new Cluster { Name = "New Cluster" };
        _clusters.Add(cluster);
        ClusterList.Items.Refresh();
        ClusterList.SelectedItem = cluster;
        TxtClusterName.Focus();
        TxtClusterName.SelectAll();
    }

    private void BtnRemoveCluster_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCluster is not { } cluster) return;
        _clusters.Remove(cluster);
        ClusterList.Items.Refresh();
        ClusterList.SelectedIndex = _clusters.Count > 0 ? 0 : -1;
    }

    private void ClusterList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _clusterDragStart = e.GetPosition(ClusterList);

    private void ClusterList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_clusterDragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
            return;

        var position = e.GetPosition(ClusterList);
        if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _clusterDragStart = null;
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is Cluster cluster)
            DragDrop.DoDragDrop(ClusterList, new DataObject(cluster), DragDropEffects.Move);
    }

    private void ClusterList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(Cluster))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        if (e.Effects == DragDropEffects.Move)
        {
            var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
            _clusterDropAdorner = ShowDropInsertionMarker(
                ClusterList,
                targetItem,
                targetItem is not null && e.GetPosition(targetItem).Y > targetItem.ActualHeight / 2,
                _clusterDropAdorner);
        }

        e.Handled = true;
    }

    private void ClusterList_DragLeave(object sender, DragEventArgs e) =>
        RemoveDropInsertionMarker(ref _clusterDropAdorner);

    private void ClusterList_Drop(object sender, DragEventArgs e)
    {
        RemoveDropInsertionMarker(ref _clusterDropAdorner);
        if (e.Data.GetData(typeof(Cluster)) is not Cluster cluster)
            return;

        var sourceIndex = _clusters.IndexOf(cluster);
        if (sourceIndex < 0)
            return;

        var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        var targetIndex = targetItem?.DataContext is Cluster targetCluster
            ? _clusters.IndexOf(targetCluster)
            : _clusters.Count;
        if (targetItem is not null && e.GetPosition(targetItem).Y > targetItem.ActualHeight / 2)
            targetIndex++;

        if (sourceIndex < targetIndex)
            targetIndex--;
        if (sourceIndex == targetIndex)
            return;

        _clusters.RemoveAt(sourceIndex);
        _clusters.Insert(targetIndex, cluster);
        ClusterList.Items.Refresh();
        ClusterList.SelectedItem = cluster;
    }

    // ── Agent ──────────────────────────────────────────────────────────────────

    private void BtnAddAgent_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCluster is not { } cluster) return;
        var agent = new Agent { Hostname = "new-host", Enabled = true };
        cluster.Agents.Add(agent);
        AgentList.Items.Refresh();
        AgentList.SelectedItem = agent;
        TxtAgentName.Focus();
        TxtAgentName.SelectAll();
        UpdateValidateClusterButton();
        UpdateDuplicateAgentWarning();
    }

    private void BtnRemoveAgent_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCluster is not { } cluster) return;
        if (AgentList.SelectedItem is not Agent agent) return;
        cluster.Agents.Remove(agent);
        AgentList.Items.Refresh();
        AgentList.SelectedIndex = cluster.Agents.Count > 0 ? 0 : -1;
        UpdateValidateClusterButton();
        UpdateDuplicateAgentWarning();
    }

    private void BtnDuplicateAgent_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCluster is not { } cluster || AgentList.SelectedItem is not Agent agent)
            return;

        var index = cluster.Agents.IndexOf(agent);
        var duplicate = new Agent { Hostname = agent.Hostname, Enabled = agent.Enabled };
        cluster.Agents.Insert(index + 1, duplicate);
        AgentList.Items.Refresh();
        AgentList.SelectedItem = duplicate;
        TxtAgentName.Focus();
        TxtAgentName.SelectAll();
        UpdateDuplicateAgentWarning();
    }

    private void AgentList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateAgentNameEditor();

    private void UpdateAgentNameEditor()
    {
        _suppressAgentNameEvents = true;
        try
        {
            TxtAgentName.Text = AgentList.SelectedItem is Agent agent ? agent.Hostname : "";
            TxtAgentName.IsEnabled = AgentList.SelectedItem is Agent;
        }
        finally
        {
            _suppressAgentNameEvents = false;
        }
    }

    private void TxtAgentName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressAgentNameEvents || AgentList.SelectedItem is not Agent agent)
            return;

        agent.Hostname = TxtAgentName.Text;
        var index = AgentList.SelectedIndex;
        AgentList.Items.Refresh();
        AgentList.SelectedIndex = index;
        UpdateDuplicateAgentWarning();
    }

    private void TxtAgentName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            AgentList.Focus();
    }

    private void AgentList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _agentDragStart = e.GetPosition(AgentList);

    private void AgentList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_agentDragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
            return;

        var position = e.GetPosition(AgentList);
        if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _agentDragStart = null;
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is Agent agent)
            DragDrop.DoDragDrop(AgentList, new DataObject(agent), DragDropEffects.Move);
    }

    private void AgentList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(Agent))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        if (e.Effects == DragDropEffects.Move)
        {
            var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
            _agentDropAdorner = ShowDropInsertionMarker(
                AgentList,
                targetItem,
                targetItem is not null && e.GetPosition(targetItem).Y > targetItem.ActualHeight / 2,
                _agentDropAdorner);
        }

        e.Handled = true;
    }

    private void AgentList_DragLeave(object sender, DragEventArgs e) =>
        RemoveDropInsertionMarker(ref _agentDropAdorner);

    private void AgentList_Drop(object sender, DragEventArgs e)
    {
        RemoveDropInsertionMarker(ref _agentDropAdorner);
        if (SelectedCluster is not { } cluster || e.Data.GetData(typeof(Agent)) is not Agent agent)
            return;

        var sourceIndex = cluster.Agents.IndexOf(agent);
        if (sourceIndex < 0)
            return;

        var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        var targetIndex = targetItem?.DataContext is Agent targetAgent
            ? cluster.Agents.IndexOf(targetAgent)
            : cluster.Agents.Count;
        if (targetItem is not null && e.GetPosition(targetItem).Y > targetItem.ActualHeight / 2)
            targetIndex++;

        if (sourceIndex < targetIndex)
            targetIndex--;
        if (sourceIndex == targetIndex)
            return;

        cluster.Agents.RemoveAt(sourceIndex);
        cluster.Agents.Insert(targetIndex, agent);
        AgentList.Items.Refresh();
        AgentList.SelectedItem = agent;
    }

    private void UpdateDuplicateAgentWarning()
    {
        if (SelectedCluster is not { } cluster)
        {
            DuplicateAgentWarning.Visibility = Visibility.Collapsed;
            return;
        }

        var duplicateNames = GetDuplicateAgentNames(cluster);
        DuplicateAgentWarning.Text = duplicateNames.Count == 0
            ? ""
            : $"Duplicate agent hostname{(duplicateNames.Count == 1 ? "" : "s")}: {string.Join(", ", duplicateNames)}. Resolve before saving.";
        DuplicateAgentWarning.Visibility = duplicateNames.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── Action ────────────────────────────────────────────────────────────────

    private DeployAction? SelectedAction => ActionList.SelectedItem as DeployAction;
    private ActionStep? SelectedStep => StepList.SelectedItem as ActionStep;

    private void ActionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateActionDetail();
        UpdateStepEditor();
    }

    private void UpdateActionDetail()
    {
        var action = SelectedAction;
        bool has = action is not null;
        TxtActionName.IsEnabled = has;

        if (has)
        {
            TxtActionName.Text = action!.Name;
            StepList.ItemsSource = action.Steps;
            if (action.Steps.Count > 0)
                StepList.SelectedIndex = 0;
        }
        else
        {
            TxtActionName.Text = "";
            StepList.ItemsSource = null;
        }
    }

    private void TxtActionName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SelectedAction is not { } action) return;
        action.Name = TxtActionName.Text;
        var idx = ActionList.SelectedIndex;
        ActionList.Items.Refresh();
        ActionList.SelectedIndex = idx;
    }

    private void BtnAddAction_Click(object sender, RoutedEventArgs e)
    {
        var action = new DeployAction { Name = "New Action" };
        _actions.Add(action);
        ActionList.Items.Refresh();
        ActionList.SelectedItem = action;
        TxtActionName.Focus();
        TxtActionName.SelectAll();
    }

    private void BtnRemoveAction_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedAction is not { } action) return;
        _actions.Remove(action);
        ActionList.Items.Refresh();
        ActionList.SelectedIndex = _actions.Count > 0 ? 0 : -1;
        UpdateStepEditor();
    }

    private void BtnDuplicateAction_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedAction is not { } action)
            return;

        var duplicate = CloneActions([action]).Single();
        duplicate.Name = $"Copy of {action.Name}";
        _actions.Add(duplicate);
        ActionList.Items.Refresh();
        ActionList.SelectedItem = duplicate;
        TxtActionName.Focus();
        TxtActionName.SelectAll();
    }

    private void ActionList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _actionDragStart = e.GetPosition(ActionList);

    private void ActionList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_actionDragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
            return;

        var position = e.GetPosition(ActionList);
        if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _actionDragStart = null;
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is DeployAction action)
            DragDrop.DoDragDrop(ActionList, new DataObject(action), DragDropEffects.Move);
    }

    private void ActionList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(DeployAction))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        if (e.Effects == DragDropEffects.Move)
        {
            var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
            _actionDropAdorner = ShowDropInsertionMarker(
                ActionList,
                targetItem,
                targetItem is not null && e.GetPosition(targetItem).Y > targetItem.ActualHeight / 2,
                _actionDropAdorner);
        }

        e.Handled = true;
    }

    private void ActionList_DragLeave(object sender, DragEventArgs e) =>
        RemoveDropInsertionMarker(ref _actionDropAdorner);

    private void ActionList_Drop(object sender, DragEventArgs e)
    {
        RemoveDropInsertionMarker(ref _actionDropAdorner);
        if (e.Data.GetData(typeof(DeployAction)) is not DeployAction action)
            return;

        var sourceIndex = _actions.IndexOf(action);
        if (sourceIndex < 0)
            return;

        var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        var targetIndex = targetItem?.DataContext is DeployAction targetAction
            ? _actions.IndexOf(targetAction)
            : _actions.Count;
        if (targetItem is not null && e.GetPosition(targetItem).Y > targetItem.ActualHeight / 2)
            targetIndex++;

        if (sourceIndex < targetIndex)
            targetIndex--;
        if (sourceIndex == targetIndex)
            return;

        _actions.RemoveAt(sourceIndex);
        _actions.Insert(targetIndex, action);
        ActionList.Items.Refresh();
        ActionList.SelectedItem = action;
    }

    private DropInsertionAdorner? ShowDropInsertionMarker(
        ListBox listBox,
        ListBoxItem? targetItem,
        bool insertAfter,
        DropInsertionAdorner? currentAdorner)
    {
        RemoveDropInsertionMarker(ref currentAdorner);
        var adornerLayer = AdornerLayer.GetAdornerLayer(listBox);
        if (adornerLayer is null)
            return null;

        var brush = TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue;
        currentAdorner = new DropInsertionAdorner(listBox, targetItem, insertAfter, brush);
        adornerLayer.Add(currentAdorner);
        return currentAdorner;
    }

    private static void RemoveDropInsertionMarker(ref DropInsertionAdorner? adorner)
    {
        if (adorner is null)
            return;

        AdornerLayer.GetAdornerLayer(adorner.AdornedElement)?.Remove(adorner);
        adorner = null;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match)
                return match;

            child = child is Visual ? VisualTreeHelper.GetParent(child) : null;
        }

        return null;
    }

    private sealed class DropInsertionAdorner : Adorner
    {
        private readonly ListBoxItem? _targetItem;
        private readonly bool _insertAfter;
        private readonly Pen _pen;

        public DropInsertionAdorner(ListBox listBox, ListBoxItem? targetItem, bool insertAfter, Brush brush)
            : base(listBox)
        {
            _targetItem = targetItem;
            _insertAfter = insertAfter;
            _pen = new Pen(brush, 2);
            _pen.Freeze();
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var listBox = (ListBox)AdornedElement;
            var y = 2d;
            if (_targetItem is not null)
            {
                var targetPosition = _targetItem.TransformToAncestor(listBox).Transform(new Point());
                y = targetPosition.Y + (_insertAfter ? _targetItem.ActualHeight : 0);
            }
            else if (listBox.Items.Count > 0 &&
                     listBox.ItemContainerGenerator.ContainerFromIndex(listBox.Items.Count - 1) is ListBoxItem lastItem)
            {
                var lastPosition = lastItem.TransformToAncestor(listBox).Transform(new Point());
                y = lastPosition.Y + lastItem.ActualHeight;
            }

            drawingContext.DrawLine(_pen, new Point(4, y), new Point(Math.Max(4, listBox.ActualWidth - 4), y));
        }
    }

    // ── Step ──────────────────────────────────────────────────────────────────

    private void StepList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateStepEditor();

    private void StepList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _stepDragStart = e.GetPosition(StepList);

    private void StepList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_stepDragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
            return;

        var position = e.GetPosition(StepList);
        if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _stepDragStart = null;
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ActionStep step)
            DragDrop.DoDragDrop(StepList, new DataObject(typeof(ActionStep), step), DragDropEffects.Move);
    }

    private void StepList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(ActionStep))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        if (e.Effects == DragDropEffects.Move)
        {
            var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
            _stepDropAdorner = ShowDropInsertionMarker(
                StepList,
                targetItem,
                targetItem is not null && e.GetPosition(targetItem).Y > targetItem.ActualHeight / 2,
                _stepDropAdorner);
        }

        e.Handled = true;
    }

    private void StepList_DragLeave(object sender, DragEventArgs e) =>
        RemoveDropInsertionMarker(ref _stepDropAdorner);

    private void StepList_Drop(object sender, DragEventArgs e)
    {
        RemoveDropInsertionMarker(ref _stepDropAdorner);
        if (SelectedAction is not { } action || e.Data.GetData(typeof(ActionStep)) is not ActionStep step)
            return;

        var sourceIndex = action.Steps.IndexOf(step);
        if (sourceIndex < 0)
            return;

        var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        var targetIndex = targetItem?.DataContext is ActionStep targetStep
            ? action.Steps.IndexOf(targetStep)
            : action.Steps.Count;
        if (targetItem is not null && e.GetPosition(targetItem).Y > targetItem.ActualHeight / 2)
            targetIndex++;

        if (sourceIndex < targetIndex)
            targetIndex--;
        if (sourceIndex == targetIndex)
            return;

        action.Steps.RemoveAt(sourceIndex);
        action.Steps.Insert(targetIndex, step);
        StepList.Items.Refresh();
        StepList.SelectedItem = step;
    }

    private void UpdateStepEditor()
    {
        _suppressStepEvents = true;
        try
        {
            PanelDirCopy.Visibility = Visibility.Collapsed;
            PanelFileList.Visibility = Visibility.Collapsed;
            PanelCommand.Visibility = Visibility.Collapsed;
            TxtNoStep.Visibility = Visibility.Collapsed;
            TxtStepName.IsEnabled = false;
            TxtStepType.Text = "";

            var step = SelectedStep;
            if (step is null)
            {
                TxtStepName.Text = "";
                TxtNoStep.Visibility = Visibility.Visible;
                return;
            }

            TxtStepName.Text = step.Name;
            TxtStepType.Text = GetStepTypeDisplayName(step);
            TxtStepName.IsEnabled = true;

            switch (step)
            {
                case DirectoryCopyStep d:
                    TxtDirSource.Text = d.Source;
                    TxtDirDest.Text = d.Destination;
                    TxtDirRetries.Text = d.MaxRetries.ToString();
                    TxtDirDelay.Text = d.RetryDelayMs.ToString();
                    ChkDirSkip.IsChecked = d.SkipExisting;
                    PanelDirCopy.Visibility = Visibility.Visible;
                    break;
                case FileListCopyStep f:
                    TxtFlBasePath.Text = f.BasePath;
                    TxtFlDest.Text = f.Destination;
                    TxtFlFiles.Text = string.Join(Environment.NewLine, f.Files);
                    TxtFlRetries.Text = f.MaxRetries.ToString();
                    TxtFlDelay.Text = f.RetryDelayMs.ToString();
                    ChkFlSkip.IsChecked = f.SkipExisting;
                    PanelFileList.Visibility = Visibility.Visible;
                    break;
                case RemoteTerminalCommandStep t:
                    TxtCommand.Text = t.Command;
                    PanelCommand.Visibility = Visibility.Visible;
                    break;
            }
        }
        finally
        {
            _suppressStepEvents = false;
        }
    }

    private static string GetStepTypeDisplayName(ActionStep step) => step switch
    {
        DirectoryCopyStep => "Directory Copy",
        FileListCopyStep => "File List Copy",
        RemoteTerminalCommandStep => "Remote Command",
        _ => step.Type,
    };

    private void TxtStepName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressStepEvents || SelectedStep is not { } step) return;
        step.Name = TxtStepName.Text;
        var idx = StepList.SelectedIndex;
        StepList.Items.Refresh();
        StepList.SelectedIndex = idx;
    }

    // DirectoryCopyStep field events
    private void TxtDirSource_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is DirectoryCopyStep d) d.Source = TxtDirSource.Text; }

    private void TxtDirDest_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is DirectoryCopyStep d) d.Destination = TxtDirDest.Text; }

    private void TxtDirRetries_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is DirectoryCopyStep d && int.TryParse(TxtDirRetries.Text, out var v)) d.MaxRetries = v; }

    private void TxtDirDelay_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is DirectoryCopyStep d && int.TryParse(TxtDirDelay.Text, out var v)) d.RetryDelayMs = v; }

    private void ChkDirSkip_Changed(object sender, RoutedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is DirectoryCopyStep d) d.SkipExisting = ChkDirSkip.IsChecked == true; }

    // FileListCopyStep field events
    private void TxtFlBasePath_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is FileListCopyStep f) f.BasePath = TxtFlBasePath.Text; }

    private void TxtFlDest_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is FileListCopyStep f) f.Destination = TxtFlDest.Text; }

    private void TxtFlFiles_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressStepEvents || SelectedStep is not FileListCopyStep f) return;
        f.Files = TxtFlFiles.Text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
    }

    private void TxtFlRetries_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is FileListCopyStep f && int.TryParse(TxtFlRetries.Text, out var v)) f.MaxRetries = v; }

    private void TxtFlDelay_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is FileListCopyStep f && int.TryParse(TxtFlDelay.Text, out var v)) f.RetryDelayMs = v; }

    private void ChkFlSkip_Changed(object sender, RoutedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is FileListCopyStep f) f.SkipExisting = ChkFlSkip.IsChecked == true; }

    // RemoteTerminalCommandStep
    private void TxtCommand_TextChanged(object sender, TextChangedEventArgs e)
    { if (!_suppressStepEvents && SelectedStep is RemoteTerminalCommandStep t) t.Command = TxtCommand.Text; }

    // Add step buttons
    private void BtnAddDirCopy_Click(object sender, RoutedEventArgs e)
        => AddStep(new DirectoryCopyStep { Name = "Directory Copy" });

    private void BtnAddFileListCopy_Click(object sender, RoutedEventArgs e)
        => AddStep(new FileListCopyStep { Name = "File List Copy" });

    private void BtnAddCommand_Click(object sender, RoutedEventArgs e)
        => AddStep(new RemoteTerminalCommandStep { Name = "Command" });

    private void AddStep(ActionStep step)
    {
        if (SelectedAction is not { } action) return;
        action.Steps.Add(step);
        StepList.Items.Refresh();
        StepList.SelectedItem = step;
    }

    private void BtnRemoveStep_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedAction is not { } action || SelectedStep is not { } step) return;
        action.Steps.Remove(step);
        StepList.Items.Refresh();
        UpdateStepEditor();
    }

    private void BtnMoveStepUp_Click(object sender, RoutedEventArgs e)
        => MoveStep(-1);

    private void BtnMoveStepDown_Click(object sender, RoutedEventArgs e)
        => MoveStep(1);

    private void MoveStep(int delta)
    {
        if (SelectedAction is not { } action || SelectedStep is not { } step) return;
        var idx = action.Steps.IndexOf(step);
        var newIdx = idx + delta;
        if (newIdx < 0 || newIdx >= action.Steps.Count) return;
        action.Steps.RemoveAt(idx);
        action.Steps.Insert(newIdx, step);
        StepList.Items.Refresh();
        StepList.SelectedItem = step;
    }

    // ── PsExec browse ─────────────────────────────────────────────────────────

    private void BtnBrowsePsExec_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select PsExec.exe",
            Filter = "Executable|*.exe|All files|*.*",
            FileName = TxtPsExecPath.Text
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            TxtPsExecPath.Text = dlg.FileName;
    }

    private void TxtPsExecPath_TextChanged(object sender, TextChangedEventArgs e) => UpdatePsExecStatus();

    private void UpdatePsExecStatus()
    {
        if (PsExecStatus is null) return;

        var path = TxtPsExecPath.Text.Trim();
        bool exists = false;
        try
        {
            exists = File.Exists(path) ||
                     (!path.Contains(Path.DirectorySeparatorChar) &&
                      !path.Contains(Path.AltDirectorySeparatorChar) &&
                      (Environment.GetEnvironmentVariable("PATH") ?? "")
                          .Split(Path.PathSeparator)
                          .Any(dir => File.Exists(Path.Combine(dir, path)) ||
                                      File.Exists(Path.Combine(dir, path + ".exe"))));
        }
        catch { exists = false; }

        PsExecStatus.Text = exists ? "\u2714" : "\u2718";
        PsExecStatus.ToolTip = exists ? "File found" : "File not found";
        if (TryFindResource(exists ? "GreenBrush" : "RedBrush") is System.Windows.Media.Brush brush)
            PsExecStatus.Foreground = brush;
    }

    // ── Save / Cancel ──────────────────────────────────────────────────────────

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var releaseFileNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in ReleaseFileNames)
        {
            var debugFileName = row.DebugFileName.Trim();
            var releaseFileName = row.ReleaseFileName.Trim();
            if (debugFileName.Length == 0 || releaseFileName.Length == 0)
            {
                MessageBox.Show(
                    "Each Release filename mapping must have both a Debug filename and a Release filename.",
                    "Release filenames",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (!releaseFileNames.TryAdd(debugFileName, releaseFileName))
            {
                MessageBox.Show(
                    $"The Debug filename '{debugFileName}' is listed more than once.",
                    "Release filenames",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }

        var duplicateAgents = _clusters
            .Select(cluster => new DuplicateAgentNames(cluster.Name, GetDuplicateAgentNames(cluster)))
            .Where(cluster => cluster.AgentNames.Count > 0)
            .ToList();

        if (duplicateAgents.Count > 0)
        {
            var details = string.Join(
                Environment.NewLine,
                duplicateAgents.Select(cluster =>
                    $"{cluster.ClusterName}: {string.Join(", ", cluster.AgentNames)}"));
            MessageBox.Show(
                $"Duplicate agent hostnames must be resolved before saving:{Environment.NewLine}{Environment.NewLine}{details}",
                "Duplicate agent hostnames",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _config.PsExecPath = TxtPsExecPath.Text.Trim();
        _config.Clusters = _clusters;
        _config.Actions = _actions;
        _config.BuildConfigurationReleaseFileNames = releaseFileNames;
        _config.Save(_configPath);
        Saved?.Invoke();
    }

    private static List<string> GetDuplicateAgentNames(Cluster cluster)
    {
        return cluster.Agents
            .Select(agent => agent.Hostname.Trim())
            .Where(hostname => hostname.Length > 0)
            .GroupBy(hostname => hostname, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
    }

    private sealed record DuplicateAgentNames(string ClusterName, List<string> AgentNames);

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        Cancelled?.Invoke();
    }
}
