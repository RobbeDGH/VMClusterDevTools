# VMClusterDevTools — Agent Reference

> Quick-start guide for AI agents working on this codebase.
> Read this instead of parsing every file. Update it when architecture changes.

---

## What is this app?

A WPF desktop tool for DataMiner cluster developers. It has four tabs:

| Tab | Purpose |
|-----|---------|
| **Deploy** | Run deploy actions (file copies, remote commands) against a cluster |
| **Logs** | Browse and preview DataMiner log files from a remote agent |
| **Attach** | Attach Visual Studio to a remote process via VS automation |
| **Settings** | Edit `appsettings.json` config inline |

---

## Project layout

```
VMClusterDevTools/
  VMClusterDevTools/
    MainWindow.xaml / .cs        ← Thin shell: sidebar nav, theme, config load, cluster sync
    App.xaml / .cs
    appsettings.json             ← First-run runtime-config template
    Models/
      ClusterConfig.cs           ← ALL model types (AppConfig, Cluster, Agent, DeployAction,
                                   ActionStep subclasses, AttachProcessConfig)
    Services/
      DeployService.cs           ← Runs deploy steps (file copy, remote commands)
      AppDataPaths.cs            ← LocalAppData persistence paths and legacy-file migration
      RemoteCommandRunner.cs     ← Remote command execution: WinRM first, PsExec fallback
      ProcessRunner.cs           ← Shared external-process helper (concurrent stdout/stderr drain)
      VisualStudioHelper.cs      ← VS DTE automation for attach
    Views/
      DeployView.xaml / .cs      ← Deploy tab (self-contained)
      LogsView.xaml  / .cs       ← Logs tab (self-contained)
      AttachView.xaml / .cs      ← Attach tab (self-contained)
      SettingsView.xaml / .cs    ← Settings (created fresh on each navigation)
    Themes/
      Dark.xaml                  ← Catppuccin Mocha palette + brush keys
      Light.xaml                 ← Catppuccin Latte palette + brush keys
      Shared.xaml                ← Shared non-color resources
```

---

## Build & run

```powershell
# From repo root — app MUST be closed first (exe lock)
cd C:\github\VMClusterDevTools\VMClusterDevTools
dotnet build VMClusterDevTools.slnx --configuration Debug
```

---

## Architecture rules

### MainWindow is a thin coordinator
- Holds `_appConfig` and `_selectedCluster`
- Calls `DeployPage.SetConfig(config)` after `LoadConfig()`
- Calls `LogsPage.Activate(config, cluster)` and `AttachPage.Activate(config, cluster)` on navigation
- Subscribes to `DeployPage.ClusterChanged` event to track `_selectedCluster`
- SettingsView is created fresh each time (`ShowSettingsView()`)

### UserControl instantiation
All views are instantiated via XAML (no constructor params). Use `Activate()` / `SetConfig()` methods to pass data.

### StaticResource vs DynamicResource — CRITICAL
Styles defined in `Window.Resources` (e.g., `ToggleChipStyle`, `LogFileButtonStyle`) are **not** visible to UserControls at XAML parse time.  
**Always use `DynamicResource`** in UserControl XAML for any resource defined in MainWindow.xaml.  
Resources in `App.xaml` or `Themes/*.xaml` are application-level and safe with either.

---

## Themes / brushes

Both `Dark.xaml` (Catppuccin Mocha) and `Light.xaml` (Catppuccin Latte) define the same keys:

| Key | Usage |
|-----|-------|
| `WindowBg` | Main window background |
| `SurfaceBrush` | Panel / card background |
| `Surface2Brush` | Slightly lighter surface |
| `Surface3Brush` | Hover / border |
| `TextBrush` | Primary text |
| `SubtextBrush` | Secondary / dimmed text |
| `AccentBrush` | Highlights, selected state |
| `AccentHoverBrush` | Accent hover |
| `AccentFgBrush` | Foreground on accent-bg buttons |
| `RedBrush` | ERR log entries, destructive actions |
| `OrangeBrush` | WRN log entries |
| `GreenBrush` | Success indicators |
| `LogBg` | RichTextBox background in log preview |
| `LogFg` | Default log text color (neutral, not green) |
| `ChipCheckedBg` | Toggle chip checked background |
| `ChipHoverBorder` | Toggle chip hover border |

Theme is toggled at runtime via `ApplyTheme()` in MainWindow. Last theme is persisted under
`%LocalAppData%\VMClusterDevTools\cache\.last-theme`.

---

## UI patterns

### All / None button stack
Used in DeployView (agents, actions) and LogsView (filter chips, column chips).  
Pattern: a `StackPanel Width=38` with two small buttons (`Height=14`, `FontSize=10`) labeled "All" and "None".

### ToggleChip
Reusable `ToggleButton` style (`ToggleChipStyle`) defined in `MainWindow.xaml Window.Resources`.  
Always reference as `DynamicResource ToggleChipStyle` in UserControls.

### Sidebar nav
RadioButton-based nav buttons (`NavDeploy`, `NavLogs`, `NavAttach`, `NavSettings`) in MainWindow.  
Tab content is show/hide via `Visibility` (not page navigation).

---

## Data models (Models/ClusterConfig.cs)

```
AppConfig
  ├── PsExecPath: string
  ├── UseWinRm: bool (default true)
  ├── Clusters: List<Cluster>
  │     └── Cluster { Name, Agents: List<Agent { Hostname, Enabled } > }
  └── Actions: List<DeployAction>
        └── DeployAction { Name, Enabled, Steps: List<ActionStep> }
              ├── DirectoryCopyStep    { Source, Destination, MaxRetries, SkipExisting }
              ├── FileListCopyStep     { BasePath, Files, Destination, MaxRetries, SkipExisting }
              └── RemoteTerminalCommandStep { Command }
```

`ActionStep` is polymorphic via `ActionStepConverter`. Source/Destination/Command support `{agent}` placeholder resolved at runtime.

Config is loaded from and saved to `%LocalAppData%\VMClusterDevTools\appsettings.json`.
On first launch, `AppDataPaths` copies the executable-folder `appsettings.json` template and legacy
state files into LocalAppData without overwriting an existing user configuration.

---

## Remote command execution

`RemoteTerminalCommandStep` runs through `RemoteCommandRunner`, which prefers **WinRM** (port 5985)
and falls back to **PsExec** per agent when WinRM cannot be reached (e.g. non-domain machines).
Failed WinRM hosts are cached, so a multi-step deploy pays the failed attempt once, not per step.

Why WinRM is preferred: PsExec installs PSEXESVC through the Service Control Manager, and the SCM
client tries RPC over TCP before the named pipe. On agents where the **"Remote Service Management"**
firewall rule group is disabled, that TCP attempt is silently dropped and costs a full 21 second
timeout per SCM call, so a trivial command takes ~42s instead of <1s. Diagnose with
`Get-NetFirewallRule -CimSession <agent> | Where-Object DisplayGroup -eq 'Remote Service Management'`.

Set `UseWinRm: false` in the LocalAppData `appsettings.json` to always use PsExec.

---

## LogsView details

### Log file registry
`LogFiles` array (in LogsView.cs) — each entry is a tuple:
```
(Category, FileName, PathTemplate, IsSLLogFile)
```
PathTemplate uses `{agent}` placeholder (e.g., `\\{agent}\c$\Skyline DataMiner\Logging\SLDataMiner.txt`).
Built-in logs use the administrative `c$` share, not a separate `Skyline DataMiner` share.

`IsSLLogFile = true` for native DataMiner logs: **SLErrors.txt, SLDataMiner.txt, SLDMS.txt, SLElement.txt, SLSwarming.txt**

### SL log format (pipe-delimited, 8 fields)
```
2026/06/29 11:27:32.261|SLDataMiner|9276|9300|CDataMiner::Init|DBG|-1|** message text
```

| Index | Field | Default visible |
|-------|-------|----------------|
| 0 | DateTime | ✓ |
| 1 | ProcessName | |
| 2 | PID | |
| 3 | TID | ✓ |
| 4 | Location | ✓ |
| 5 | Type (DBG/ERR/INF) | ✓ |
| 6 | Level (-1) | ✓ |
| 7 | Content | ✓ |

Multiline: continuation lines (no timestamp prefix) are grouped into `SLLogEntry.ContinuationLines[]`.  
New entry detected by: `^\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}\.\d{3}\|`

### SLLogEntry record
```csharp
record SLLogEntry(string Level, string[] Fields, string[] ContinuationLines)
```

### Coloring
- `ERR` → `RedBrush`
- `INF` → `TextBrush`
- `DBG` → `SubtextBrush`

### Filter state
- `_activeFilters: HashSet<string>` — active log levels (ERR/INF/DBG). Empty = show nothing.
- `_visibleColumns: HashSet<int>` — column indices to display. Default: `[0, 3, 4, 5, 6, 7]`
- Opening a file calls `SetAllFilterChips(true)` → all levels shown
- Filter bar hidden by default, toggled via funnel button (`&#xE71C;` Segoe MDL2 Assets)

### Search
- `LogSearchBox` visible for ALL log files (SL and plain)
- Case-insensitive, filters in real time via `LogSearchBox_TextChanged`
- For SL files: searches all 8 fields + continuation lines
- For plain files: stored in `_plainLogLines: List<string>?`

### Rendering
- Preview uses `RichTextBox` (not TextBox), `doc.PageWidth = 100_000` to prevent word-wrap
- Max lines: `LogPreviewLineCount = 10_000`
- `RenderSLLogEntries()` for SL files, `RenderPlainLog()` for others
- Auto-scrolls to bottom after render

---

## DeployView details

- Cluster selector → populates agent list (with checkboxes)
- Action list (checkboxes) → each `DeployAction` with `Enabled` flag
- Execute button → `DeployService.RunAsync()` with cancellation support
- Fires `ClusterChanged` event when cluster selection changes
- Persists last selections to `%LocalAppData%\VMClusterDevTools\cache`

---

## AttachView details

- Lists processes from `AppConfig` (via `AttachProcessConfig` entries — note: stored where in config? check `appsettings.json`)
- Uses `VisualStudioHelper` to attach VS to a remote process via DTE automation
- `Activate(config, cluster)` called on navigation

---

## UpgradeView details

- Displays upgrade timelines from cluster progress logs or a custom local folder
- Supports orchestrator progress logs and legacy pipe-delimited upgrade logs
- Legacy timelines include prerequisites, offline upgrade, and startup; startup begins at offline completion when available and is controlled by **Show startup**

---

## SettingsView details

- Created fresh on each navigation: `new SettingsView(_appConfig, ConfigPath, ApplyThemeFromSettings, _isDarkTheme)`
- Fires `Saved` (reloads config + nav to deploy) or `Cancelled` (nav to deploy)
- Edits `appsettings.json` directly
- The **Release filenames** tab edits Debug-to-Release filename mappings used by file-list deploy steps
- The selected cluster's **Validate setup** button verifies each node's `\\<agent>\c$` access and runs a remote command through WinRM with PsExec fallback, showing C$, command, transport, and detail columns in a per-node results grid
- Actions can be reordered by drag and drop or deep-copied with **Duplicate**

---

## Known gotchas

1. **App must be closed before building** — the exe is locked while running (MSB3021 error)
2. **DynamicResource in UserControls** — always for styles from `Window.Resources`
3. **Stray empty MainWindow.xaml** — a 0-byte `VMClusterDevTools\VMClusterDevTools\VMClusterDevTools\VMClusterDevTools\MainWindow.xaml` can appear from VS scaffolding and causes "Root element is missing". Delete it if build breaks mysteriously.
4. **Filter model**: empty `_activeFilters` means show nothing, not show all. `SetAllFilterChips(true)` must be called when opening a file.
5. **`IsSLLogFile` note**: `SLWatchdog2.txt` is currently `false` (plain text format, not pipe-delimited).
