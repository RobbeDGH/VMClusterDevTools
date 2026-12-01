# Cluster DevKit

**Spend less time connecting to VMs and more time developing DataMiner.**

Cluster DevKit (`VMClusterDevTools`) is a Windows desktop app for working with DataMiner development and test clusters. Deploy your local builds, investigate logs, check node health, compare configuration, inspect upgrade timelines, and attach Visual Studio to remote processes from one place.

### Why it exists

**A full upgrade is too slow when you just want to test a small code change.** Creating a new upgrade package and installing it on your test cluster adds too much waiting to every edit, build, and test cycle.

Cluster DevKit shortens that cycle: build locally, copy the changed components directly to your test VMs, restart what needs restarting, and test or debug immediately. This is a shortcut for development iteration, not a replacement for validating a complete upgrade package.

Instead of repeating the same file copies, remote commands, and folder navigation on every machine, define your cluster once and reuse it across the app.

> **Screenshot placeholder: Overview**
> Put a full-window screenshot here showing the Deploy view with a small example cluster, a few selected actions, and readable per-agent output. Keep the sidebar visible to introduce the app.
> Suggested file: `overview.png` in the `screenshots` folder.

## What can I do?

| I want to... | Use | Why it helps |
|---|---|---|
| Put a local build on one or several VMs | **Deploy** | Reuse ordered actions instead of manually stopping services, copying files, and starting them again. |
| Find out why a node is misbehaving | **Logs** | Open common DataMiner and DxM logs, filter noise, and highlight the text that matters. |
| Check whether a cluster is ready for testing | **Health** | See process, service, connectivity, web endpoint, and recent crash information together. |
| Understand why an upgrade took so long | **Upgrades** | Compare phases and steps across nodes on a timeline. |
| Debug DataMiner processes on multiple VMs | **Attach** | Reuse saved agent details and keep multiple debugging sessions active without repeatedly opening Visual Studio's attach dialog. |
| Spot differences between nodes | **Config** | Compare versions and configuration side by side, with differences highlighted. |
| Adapt the tool to my environment | **Settings** | Manage clusters, deploy actions, source paths, filename mappings, and appearance without editing code. |

An **agent** is a Windows machine running DataMiner. A **cluster** is a named group of agents that you configure in this app.

> [!WARNING]
> This is a development tool with administrative access. Deploy actions can overwrite files, stop services, and terminate processes. Review the supplied actions and use a development or test environment first. Cancellation does not roll back completed work.

## Get started

### 1. Launch the app

You need a runnable Windows build. If you are starting from this repository, follow [Build from source](#build-from-source) below; you do not need to change any code.

Keep the complete build folder together, including `appsettings.json`, and launch `VMClusterDevTools.exe`. Windows will request administrator permission.

### 2. Add your cluster

**DataMiner as a Service (DaaS) agents are not supported.** These Azure-hosted agents are reached via public IP addresses and do not provide the remote file-copy or remote command execution access that Cluster DevKit requires.

Open **Settings > Clusters**:

1. Add a cluster and give it a recognizable name, such as `Development lab`.
2. Add each agent using its hostname.
3. Select **Validate setup** to check administrative file-share access and remote command execution on every node.
4. Resolve any failed checks, then **Save**.

If you use PsExec, set its executable path in **Settings > General**. See [Requirements and remote access](#requirements-and-remote-access) for the network and permission requirements.

> **Screenshot placeholder: First-time setup**
> Put a screenshot of Settings > Clusters here with an example cluster selected and the validation results visible. Include the C$, Remote command, Transport, and Details columns.
> Suggested file: `cluster-setup.png` in the `screenshots` folder.

### 3. Make the deploy actions yours

Open **Settings > Actions** and review the included examples.

**The sample source paths are not portable defaults.** Change them to the locations of your own build outputs, and check that destination paths and commands match your agents. Build the components you want to deploy before running an action: this app copies existing outputs; it does not compile them.

You can add actions, duplicate an existing action, remove steps you do not need, and reorder actions or steps. Start with one action on one test agent before selecting an entire cluster.

### 4. Try your first workflow

Select your cluster in **Health** to inspect its current state. Then use **Deploy** for a reviewed action, **Logs** to inspect the result, and **Attach** if you need to debug further.

You can also use the inspection views without running a deployment.

## Everyday workflows

### Deploy a build without repeating the manual steps

In **Deploy**, select a cluster, choose the agents to target, select **Debug** or **Release**, and enable the actions you want. Click **Execute** to run them and inspect the output for each agent.

Actions run in their configured order, with steps executed in sequence on each agent. Different agents run in parallel, so there is no cluster-wide barrier between actions.

For example, you can configure a workflow that stops a component, copies its binaries, and starts it again. The building blocks are:

| Step | Use it for |
|---|---|
| **Directory Copy** | Copy a directory and its subdirectories to an agent. |
| **File List Copy** | Deploy only a selected set of binaries or dependencies. |
| **Command** | Run a command on the target agent, such as stopping or starting a service. |

Copy steps support retry settings and **Skip existing files**. Leave that option off when you intend to replace existing binaries. Directory copies do not remove extra files already at the destination.

Use **Cancel** to request cancellation of the current deployment. Inspect the output afterward to see which steps completed. Always review command exit codes and file-copy messages: a completed action is not a substitute for checking that the component started correctly.

> **Screenshot placeholder: A reusable deploy action**
> Put a screenshot of Settings > Actions here showing a stop/copy/start action and the selected copy step's editable source and destination. Use fictional paths and hostnames.
> Suggested file: `deploy-action.png` in the `screenshots` folder.

### Find the useful part of a log

In **Logs**, select a cluster and agent, then choose a log file. Common native DataMiner, managed, and DxM logs are grouped for quick access, with backup or rollover files shown where available.

- Use **Filter text** to narrow the preview and **Highlight text** to mark matches without filtering them out.
- For supported native DataMiner logs, use the filter button to choose levels such as ERR, INF, and DBG, and show only the columns you need.
- Use **Open in default program** for the full file, or **All** to open that log from all agents in the selected cluster.
- Use **Open custom...** for a log that is not listed, entering its full path as it exists on each agent.

The preview shows the latest **10,000 lines**. Searching the preview searches those loaded lines, not the entire file. Open the full file when investigating older events.

> **Screenshot placeholder: Investigating logs**
> Put a screenshot of a native log preview here with the filter bar expanded, a search or highlight term entered, and a few readable entries. Remove sensitive log content.
> Suggested file: `logs.png` in the `screenshots` folder.

### Check a cluster before or after a test

Open **Health** and select a cluster to get a per-agent overview:

- SLDataMiner and SLNet process status, plus the DataMiner Orchestrator service.
- Ping and API Gateway web endpoint checks.
- Recent DataMiner and Windows Error Reporting crash dumps from the last hour.

Use **Refresh** to check again after a deploy or restart. Treat this as a quick diagnostic overview, not a complete application-level health guarantee; a blocked check can also indicate a network or permission problem.

> **Screenshot placeholder: Cluster health**
> Put a screenshot of several health cards here. Ideally show one healthy node and one node with a useful warning so readers can see what needs attention.
> Suggested file: `health.png` in the `screenshots` folder.

### See where an upgrade spent its time

Open **Upgrades**, select a cluster, and choose an available upgrade. Compare node timelines to see which phases took longest and whether one node lagged behind the others.

Use **Show steps** for more detail, **Show startup** to include startup information where available, and **Ctrl + mouse wheel** to zoom. **Reset zoom** returns to the initial scale. Hover over timeline items for timestamps and duration details.

Use **Custom...** to load logs from a local folder when investigating a captured upgrade without access to the original cluster. Both orchestrator progress logs and supported legacy upgrade logs can be visualized.

This view **reads upgrade logs**; it does not launch an upgrade.

> **Screenshot placeholder: Upgrade comparison**
> Put a screenshot of an upgrade timeline here with at least two nodes and Show steps enabled. Choose an example where phase durations differ visibly.
> Suggested file: `upgrades.png` in the `screenshots` folder.

### Debug processes on one or more VMs

Open the relevant solution in Visual Studio and make sure the remote debugger is running on the agent. In **Attach**, choose a cluster and agent, then click a supported process such as SLNet, SLDataMiner, or Orchestrator.

Cluster DevKit uses the saved agent hostname, so you don't have to re-enter the remote hostname, port, or connection details each time. It uses Visual Studio's own COM automation API (EnvDTE) to tell a running Visual Studio instance to attach with the appropriate native or managed debug engine. Visual Studio handles the debugging itself. For predictable selection, keep one instance of the relevant solution open.

To debug multiple VMs at the same time, attach to the first agent, then select another agent and click its process. Existing attachments stay active as you switch agents. The **Current attachments** list shows what's attached and lets you **Refresh** the list or **Detach** an individual process.

See [Remote debugging](#remote-debugging) for the debugger connection requirements.

> **Screenshot placeholder: Remote debugging**
> Put a screenshot of Attach here with the process buttons and the Current attachments list showing active attachments on two VMs.
> Suggested file: `attach.png` in the `screenshots` folder.

### Compare what is actually running

Open **Config** to inspect nodes side by side. It shows server and web versions, DataMiner and node IDs, IP addresses, swarming, database type, failover state, enabled soft-launch options, and installed DxMs.

Differences across the cluster are highlighted to help explain why two apparently similar nodes behave differently. You can copy values to the clipboard and use **Refresh** to reload them.

**Config is a read-only inspection view.** Use **Settings** to configure this tool, not to change the remote DataMiner configuration.

> **Screenshot placeholder: Configuration differences**
> Put a screenshot of Config here with multiple node columns and a highlighted version or feature difference. Redact real node IDs, IP addresses, and internal names.
> Suggested file: `config.png` in the `screenshots` folder.

## Requirements and remote access

### Your workstation

Use Windows with the **.NET 10 Desktop Runtime** for a framework-dependent build. A self-contained published build includes its runtime. Building from source requires the **.NET 10 SDK** instead.

The app requests local administrator privileges and uses your current Windows identity for remote access. Local elevation does not automatically grant permissions on another machine. There is no separate per-agent username/password form.

Install [Microsoft Sysinternals PsExec](https://learn.microsoft.com/sysinternals/downloads/psexec) if you need the PsExec transport or fallback. Set **Settings > General > PsExec path** to its location, and complete its first-run license acceptance before relying on unattended execution.

### Each remote agent

For the full workflow, your account needs **both access to administrative file shares and a working remote command transport**.

```mermaid
flowchart LR
    subgraph Workstation["Your workstation"]
        App["Cluster DevKit"]
        VS["Visual Studio"]
    end
    subgraph Agent["Each remote agent"]
        Files["C$ and DataMiner shares"]
        Commands["Commands, processes, and services"]
        Debugger["Remote Debugger"]
    end
    App -->|"SMB: TCP 445"| Files
    App -->|"Preferred: WinRM, TCP 5985"| Commands
    App -->|"Fallback: PsExec over SMB/RPC"| Commands
    App -->|"COM automation (EnvDTE)"| VS
    VS -->|"Remote debugging: TCP 4026"| Debugger
```

File access and command execution are separate connections. Visual Studio and the remote debugger are needed only when you use **Attach**.

| Requirement | What it is used for |
|---|---|
| Reachable, resolvable agent hostname | Connecting to the machines configured in Settings. |
| Access to `\\<agent>\c$` | Reading files and copying deployment outputs through the administrative share. Reads need read access; deployments need write access to their destinations. |
| Access to `\\<agent>\Skyline DataMiner` | Opening built-in log paths that use the DataMiner share. |
| **WinRM**, or **PsExec over SMB/RPC** | Running deploy commands and querying remote processes, services, and configuration. |
| Access to the agent's HTTPS endpoints | API Gateway checks in Health. |
| Visual Studio Remote Debugger access | Required only for Attach. |

**SMB file access alone is not remote command execution.** For the SMB-based route, the app uses PsExec, which must be allowed to create and communicate with its temporary remote service.

WinRM is preferred by default, using Windows PowerShell remoting on TCP **5985**. If the WinRM transport is unavailable, the app falls back to PsExec. A command failure is not itself a reason to rerun that command through another transport.

For PsExec, allow the required administrative shares, SMB traffic (typically TCP **445**), and Service Control Manager/RPC access according to your organization's policy. The **Remote Service Management** firewall rules are relevant: blocked RPC connections can make PsExec unexpectedly slow even when file shares work.

WinRM and SMB permissions, firewall rules, and authentication must be configured outside this app. Keep them restricted to trusted management machines and networks; do not expose administrative shares or remote management ports to the public internet.

Some inspection paths assume the standard DataMiner installation layout on `C:`. Deploy destinations can be customized in Settings.

### Remote debugging

Attach requires an installed, running Visual Studio instance with the relevant solution open, appropriate debugging components, and a compatible Visual Studio Remote Debugger (`msvsmon.exe`) on the agent.

The app currently connects to **`<agent>:4026`** using Visual Studio's default transport. Configure the remote debugger, authentication permissions, and firewall accordingly. This port and the supported process/solution mappings are built in rather than editable in Settings.

## Configuration and backups

Normal setup is done through **Settings**. Your saved configuration lives at:

```text
%LocalAppData%\VMClusterDevTools\appsettings.json
```

On first launch, the app copies the `appsettings.json` template from its executable folder if no user configuration exists. Subsequent launches preserve your saved configuration rather than replacing it with the bundled template.

Back up this file to preserve your clusters, actions, PsExec path, and Release filename mappings. To restore it, close the app, replace the user configuration file, and reopen the app. Review machine-specific paths before reusing a configuration on another workstation.

Selections and appearance state are stored separately under:

```text
%LocalAppData%\VMClusterDevTools\cache
```

### Reusable deploy paths

Use placeholders rather than creating a separate action for every agent or build configuration:

| Placeholder | Example | Meaning |
|---|---|---|
| `{agent}` | `\\{agent}\c$\Skyline DataMiner\Files` | The hostname of the agent currently being processed. |
| `{configuration}` | `C:\src\MyComponent\bin\{configuration}` | The Debug or Release selection in Deploy or from the CLI. |

For **File List Copy**, relative file entries are resolved against **Base path**. In **Settings > Release filenames**, map Debug filenames to Release equivalents when the filename itself differs, not just its containing directory. For example, `libcurl-d.dll` can map to `libcurl.dll`.

To force PsExec rather than trying WinRM first, close the app and set the top-level `"UseWinRm": false` property in your user `appsettings.json`. Omitting it uses the default, `true`.

## Troubleshooting

| Problem | What to check |
|---|---|
| No clusters appear | Add a cluster and agents in Settings, then Save. The bundled template starts with no clusters. |
| C$ validation fails | Try opening `\\<agent>\c$` in File Explorer under the same Windows identity. Check name resolution, share permissions, administrative access, and firewall rules. |
| File access works but remote commands fail | Check WinRM authentication and connectivity, or the configured PsExec executable and permission to manage remote services. |
| PsExec takes tens of seconds for a simple command | Check the agent's Remote Service Management firewall rules and RPC connectivity, or use WinRM. |
| A deploy source is missing | Replace the example paths, build the component locally, and check the Debug/Release selection and filename mappings. |
| A copy fails because a file is in use | Review the stop steps and verify that the process using the file has exited before copying. |
| A log is unavailable or older entries are missing | Check the relevant share and file path. The preview only loads the latest 10,000 lines; open the full file for older entries. |
| Attach cannot find Visual Studio or the process | Check the open solution, IDE elevation, running target process, remote debugger permissions, and port 4026. |
| No upgrade timeline appears | Check that the selected upgrade has supported progress logs, or use Custom... to select a local folder containing logs. |
| An update does not change my settings | This is intentional: the saved LocalAppData configuration takes precedence over the bundled template. |

Start with **Settings > Clusters > Validate setup** when diagnosing a new machine. It separates file-share failures from remote command failures and shows the transport used.

## Command-line deployment

For repeatable scripts, the same executable supports deployment and setup validation without opening the main window. Run it from an elevated PowerShell session in the build folder:

```powershell
.\VMClusterDevTools.exe --help | Out-Host
.\VMClusterDevTools.exe --validate --cluster "Development lab" --agents "dev-node-01" | Out-Host
.\VMClusterDevTools.exe --deploy --cluster "Development lab" --agents "dev-node-01" --actions "Deploy MyComponent" --configuration Release | Out-Host
```

Replace the example names with entries from your saved configuration. Piping to `Out-Host` makes PowerShell wait for this GUI executable to finish while displaying its console output.

| Option | Behavior |
|---|---|
| `--deploy` / `--validate` | Choose exactly one operation. |
| `--cluster` | Required cluster name. |
| `--agents` | Comma- or semicolon-separated hostnames. If omitted, targets **every agent** in the cluster. |
| `--actions` | Comma- or semicolon-separated action names for deployment. If omitted, runs **every configured action**, regardless of UI selections. |
| `--configuration` | `Debug` or `Release` for `--deploy`. Defaults to `Debug` and does not reuse the desktop app's selection. |
| `--config` | Optional path to another configuration file. Defaults to the LocalAppData configuration. |

The build configuration controls `{configuration}` substitution and [Release filename mappings](#reusable-deploy-paths). Actions still run in configuration order, not the order supplied on the command line.

> [!IMPORTANT]
> Always specify `--agents` and `--actions` for a narrowly scoped scripted deployment.
>
> Inspect the output, not just the exit code: validation reports failed checks in its output, and remote command exit codes do not automatically make a deployment fail.

## Build from source

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows. From the repository root:

```powershell
dotnet build .\VMClusterDevTools\VMClusterDevTools.slnx --configuration Release
```

Launch the resulting app:

```powershell
& .\VMClusterDevTools\VMClusterDevTools\bin\Release\net10.0-windows\VMClusterDevTools.exe
```

Close the app before rebuilding so its executable is not locked.

To produce a self-contained Windows x64 folder that does not require a separate .NET runtime installation:

```powershell
dotnet publish .\VMClusterDevTools\VMClusterDevTools\VMClusterDevTools.csproj --configuration Release --runtime win-x64 --self-contained true --output .\publish
```

Distribute the **entire** `publish` folder, not only the executable. PsExec and Visual Studio Remote Debugger remain separate prerequisites when those features are needed.

## Reporting problems

When opening an issue, describe the view or action you were using, what you expected, what happened, and the relevant output. For connection problems, include whether validation succeeded for C$ and remote commands and which transport was used.

Before sharing logs, configuration files, or screenshots publicly, remove credentials, internal hostnames, IP addresses, customer data, and other sensitive information.
