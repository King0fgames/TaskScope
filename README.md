# TaskScope

A faster, more informative replacement for Windows Task Manager, built to stop memory-hungry jobs from taking the whole PC down.

Windows can run out of **commit** (memory that programs have reserved, backed by RAM + the page file) long before RAM looks full. When it does, programs and drivers crash. Task Manager barely shows this, so TaskScope puts it front and center and gives you ways to act before it's too late.

![TaskScope main window: usage tiles with history, process list grouped by app, and the details pane for the selected app](docs/screenshot.png)

## Features

**Memory safety**
- **Commit tile**: committed memory vs. the commit limit, with history. It turns red, shows a banner listing the biggest processes, and sends a Windows notification when free commit drops below a threshold you choose (default 16 GB).
- **Pause (suspend) / Resume**: freeze a runaway process so it stops growing without losing its work, then resume it when there's room.
- **Memory watches**: rules like *"if `java.exe` goes over 20 GB, notify me / pause it / end it."* Create one from the right-click menu (**Watch memory…**) or in Settings.
- **Set affinity…** (right-click menu, or **Change…** in the details pane) picks which logical processors a process, or every process in a group, may run on. Checkboxes are grouped by physical core and marked P/E on hybrid CPUs, with shortcuts for P-cores only, E-cores only, and one thread per core. On PCs with more than 64 logical processors, affinity is set within the process's processor group.
- **Create dump file** (right-click menu): a *full dump* (all of the process's memory, like Windows Task Manager) or a *minidump* (threads, stacks, modules and handles: small, enough for a call stack). The process is cloned with a process snapshot first, so it's paused only for an instant, not while a large dump is written. Dumps go to `%LocalAppData%\TaskScope\Dumps`, and TaskScope shows the saved path and size.

**Detail panels and graphs** (click any tile)
- **CPU**: *Overall*, *Cores* (physical cores, marked **P**/**E** on hybrid Intel CPUs), or *Threads* (one graph per logical processor, titled with its core, e.g. "CPU 2 · C1", and P/E on hybrid CPUs, so hyper-threading siblings are easy to spot). If the selected process is limited to certain CPUs (affinity), those CPUs are outlined.
- **GPU**: *Overall*; *Engines*, one graph per engine type on each GPU (3D, Copy, Video Encode, Video Decode, plus Compute and others once they get busy), like Task Manager; *Per GPU* with each adapter's name, busiest engine, and dedicated and shared memory (used / total); and *Memory*, dedicated and shared GPU memory graphs per GPU. The tile shows the busiest engine type and dedicated memory in use.
- **Disks**: one card per physical disk with active time, read and write speed.
- **Network**: one card per network adapter with send and receive speed and link speed, plus an **Apps** view of which apps are using the network (needs Run as admin).
- **Memory / Commit**: a large graph plus the top apps right now.
- **Stacked graphs** toggle: every graph becomes a stacked, color-coded chart. Tile and large graphs are split by the top apps (with "Other" in gray), CPU core/thread graphs by user vs. kernel time, disk graphs by reads vs. writes, and per-GPU and per-engine graphs by app, with the same colors as the GPU legend.

**Better process list**
- Every process is read in a single `NtQuerySystemInformation` call, so updates are cheap even with hundreds of processes.
- Group by app, with expandable groups, or a flat list.
- **Cores** column: CPU use expressed in cores (2.5 = as busy as two and a half logical processors). The details pane adds how many of the process's threads are actually busy and which CPUs it may run on.
- Columns: CPU, committed memory, RAM (working set), disk I/O, GPU %, **GPU engine** (the engine the process uses most, e.g. 3D or Video Decode), dedicated and shared GPU memory, **Network** (sent + received; separate Sent and Received columns too), threads, handles, and a **Suspended** status (detected from thread wait states). The details pane breaks a process's GPU use down by engine.
- Search by name, PID, path, **or command line**, so you can tell your `python.exe` processes apart.
- A details pane with path, full command line, parent process, start time, priority, CPU affinity (with a **Change…** link), and 2-minute CPU and memory graphs.
- **Choose columns**: right-click any column header to show or hide columns (several at once), or reset them. Hidden columns and the order you drag columns into are remembered.
- Per-process network comes from the same kernel network events Resource Monitor uses (an ETW trace session), which Windows only allows for administrators: without admin the Network column stays empty, while the Network tile and adapter graphs still work.
- Heat shading on busy cells, and live tiles for CPU, RAM, commit, GPU, disk and network.

**Resource details** (what Resource Monitor shows; toolbar button, or right-click a process → **Resource details** to see just that process)
- **Network**: every TCP connection with its process, local and remote address and port, state and the remote host name; every listening TCP and UDP port with the service it is usually for. Run as admin and each connection also shows what it is sending and receiving right now, and in total.
- **Memory**: how physical memory splits into hardware reserved, in use, modified, standby and free, plus hard faults/sec, commit, working set, shareable and private memory per process.
- **Disk**: which files each process is reading and writing, averaged over the last minute, with the disk's response time (needs Run as admin).
- **Handles and modules**: search the named handles (files, folders, registry keys, mutexes, …) and loaded DLLs of every process, e.g. to find who has a file locked. Filter to one process and search with an empty box to list all its handles.
- **Analyze wait chain…** (right-click menu): for an app that isn't responding, shows what each of its threads is waiting on, across processes, and lets you end the process at the end of the chain.

**Actions**
- End task, End process tree, Pause/Resume, Set priority, **Set affinity…**, **Create dump file**, Open file location, and copy name/PID/path/command line. The path in the details pane is a link that opens the file's folder.
- Warns before you end or pause critical Windows processes.
- Protects against PID reuse: every action checks the process creation time first.
- **Run as admin** button for controlling elevated and system processes.
- Tray icon with a live summary tooltip; alerts appear as Windows notifications.

## Keyboard

| Key | Action |
| --- | --- |
| `Ctrl+F` | Search |
| `Esc` | Clear search |
| `Del` | End selected process(es) |
| `Space` | Freeze/unfreeze the list (graphs keep running) |
| `→` / `←` | Expand / collapse a group |

## Download

Get the latest version from [Releases](https://github.com/King0fgames/TaskScope/releases/latest). Both downloads include everything they need, so you don't have to install .NET.

| File | What it is |
| --- | --- |
| `TaskScope-<version>-setup.exe` | Installer. Installs for your user without an admin prompt (or for all users if you choose), adds a Start menu entry and an uninstaller. |
| `TaskScope-<version>-portable.exe` | Portable version. A single exe: put it anywhere and run it, nothing to install. |

Requires Windows 10 or 11, x64. The builds aren't code-signed yet, so Windows SmartScreen may warn the first time: choose **More info**, then **Run anyway**. Settings are kept in `%AppData%\TaskScope` either way, and the uninstaller leaves them in place.

**Updates.** TaskScope checks GitHub for a newer release once a day when it starts (turn this off under **About**). When one is out, an **Update to x.y.z** button appears in the toolbar. **Update now** downloads the new version, checks it against the release's `SHA256SUMS.txt`, and restarts TaskScope on it: the installed copy runs the new installer, the portable exe replaces itself. **About** also links to this page.

To make a release, push a tag like `v1.0.0`. The [Release workflow](.github/workflows/release.yml) builds both downloads with checksums and creates a draft release.

## Requirements to build

- Windows 10 or 11, x64
- .NET 10 SDK
- [Inno Setup 6](https://jrsoftware.org/isinfo.php), only to build the installer (`installer/TaskScope.iss`)

## Build and run

```bash
dotnet build -c Release
```

```bash
dotnet run -c Release
```

To produce a single `TaskScope.exe`:

```bash
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

## Settings

Settings (warning threshold, update speed, memory watches, window position) are stored in `%AppData%\TaskScope\settings.json`.

## How it works

| File | What it does |
| --- | --- |
| `Sampler.cs` | Process snapshot via `NtQuerySystemInformation(SystemProcessInformation)` (including per-thread CPU time for busy-thread counts), per-processor CPU (`SystemProcessorPerformanceInformation`), core topology and P/E cores (`GetLogicalProcessorInformationEx`), GPU usage per process, per adapter and per engine type, dedicated and shared GPU memory (PDH `GPU Engine` / `GPU Process Memory` / `GPU Adapter Memory`, names and memory sizes from DXGI), per-disk I/O (PDH `PhysicalDisk`) |
| `Network.cs` | Per-adapter throughput (PDH `Network Interface`) and per-process TCP/UDP bytes from a real-time ETW session on `Microsoft-Windows-Kernel-Network` |
| `ResourceWindow.xaml(.cs)` | *Resource details* window: connections, listening ports, memory, per-file disk activity, handle and DLL search |
| `Connections.cs` | TCP/UDP tables with owning processes (`GetExtendedTcpTable` / `GetExtendedUdpTable`), matching traced traffic to connections, reverse DNS |
| `DiskTrace.cs` | Per-file disk I/O and response time from a kernel ETW session (disk I/O, file names, threads), started while the window is open |
| `MemoryLists.cs` | Modified / standby / free page lists (PDH `Memory`) and hardware-reserved memory |
| `Handles.cs` | Named handles (`SystemExtendedHandleInformation`, `NtQueryObject`, with a timeout for handles that can block) and loaded modules |
| `WaitChain.cs`, `WaitChainWindow.cs` | *Analyze wait chain* via Wait Chain Traversal (`GetThreadWaitChain`) |
| `MainWindow.Columns.cs` | Column header menu to show/hide columns; saves hidden columns and column order |
| `Charts.cs` | Graph control (line or stacked), per-app stacked history, chart palette |
| `MainWindow.Panel.cs` | Detail panel: CPU cores/threads, per-GPU, per-disk, legends, affinity |
| `Models.cs` | Row view models (process and app group), formatting, heat shading |
| `Actions.cs` | End, suspend/resume (`NtSuspendProcess`), priority, and CPU affinity (processor-group aware), all guarded against PID reuse |
| `Dump.cs` | Full dumps and minidumps (`MiniDumpWriteDump` on a `PssCaptureSnapshot` clone, live fallback) |
| `AffinityWindow.xaml(.cs)` | *Set affinity* dialog: one checkbox per logical processor, grouped by physical core, with All / None / P-cores / E-cores / One per core shortcuts |
| `MainWindow.xaml(.cs)` | UI, list reconciliation (keeps selection and scroll position across updates), alerts, tray |
| `SettingsWindow.xaml(.cs)` | Threshold, update speed, memory watch rules |
| `Ui.cs` | Sparkline graph control and icon helpers |

The UI uses WPF's Fluent theme and follows the Windows light/dark setting.

## License

[MIT](LICENSE)
