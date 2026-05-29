using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;
using VMClusterDevTools.Models;

namespace VMClusterDevTools;

public partial class SettingsWindow : Window
{
    private readonly AppConfig _config;
    private readonly string _configPath;

    // Deep-clone clusters so we only mutate on Save
    private readonly List<Cluster> _clusters;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    public SettingsWindow(AppConfig config, string configPath)
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            // Read whether the app is currently in dark mode from the main window's resource
            bool dark = Application.Current.Resources.MergedDictionaries
                .Any(d => d.Source?.OriginalString.Contains("Dark") == true);
            int value = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int));
        };
        _config = config;
        _configPath = configPath;

        // Clone clusters/agents so edits don't affect the live config until saved
        _clusters = config.Clusters
            .Select(c => new Cluster
            {
                Name = c.Name,
                Agents = c.Agents.Select(a => new Agent { Hostname = a.Hostname, Enabled = a.Enabled }).ToList()
            })
            .ToList();

        TxtPsExecPath.Text = config.PsExecPath;
        ClusterList.ItemsSource = _clusters;
        UpdateAgentPanel();
    }

    // ── Cluster ─────────────────────────────────────────────────────────────

    private Cluster? SelectedCluster => ClusterList.SelectedItem as Cluster;

    private void ClusterList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateAgentPanel();

    private void UpdateAgentPanel()
    {
        var cluster = SelectedCluster;
        bool hasCluster = cluster is not null;
        TxtClusterName.IsEnabled = hasCluster;
        AgentList.IsEnabled = hasCluster;

        if (hasCluster)
        {
            TxtClusterName.Text = cluster!.Name;
            AgentList.ItemsSource = cluster.Agents;
        }
        else
        {
            TxtClusterName.Text = "";
            AgentList.ItemsSource = null;
        }
    }

    private void TxtClusterName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SelectedCluster is not { } cluster) return;
        cluster.Name = TxtClusterName.Text;
        // Refresh the ListBox display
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

    // ── Agent ────────────────────────────────────────────────────────────────

    private void BtnAddAgent_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCluster is not { } cluster) return;
        var name = TxtAgentName.Text.Trim();
        if (string.IsNullOrEmpty(name)) name = "new-host";
        cluster.Agents.Add(new Agent { Hostname = name, Enabled = true });
        AgentList.Items.Refresh();
        TxtAgentName.Clear();
    }

    private void BtnRemoveAgent_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCluster is not { } cluster) return;
        if (AgentList.SelectedItem is not Agent agent) return;
        cluster.Agents.Remove(agent);
        AgentList.Items.Refresh();
    }

    private void TxtAgentName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) BtnAddAgent_Click(sender, e);
    }

    // ── PsExec browse ────────────────────────────────────────────────────────

    private void BtnBrowsePsExec_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select PsExec.exe",
            Filter = "Executable|*.exe|All files|*.*",
            FileName = TxtPsExecPath.Text
        };
        if (dlg.ShowDialog(this) == true)
            TxtPsExecPath.Text = dlg.FileName;
    }

    // ── Save / Cancel ─────────────────────────────────────────────────────────

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        _config.PsExecPath = TxtPsExecPath.Text.Trim();
        _config.Clusters = _clusters;
        _config.Save(_configPath);
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
