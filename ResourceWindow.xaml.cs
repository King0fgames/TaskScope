using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace TaskScope;

/// <summary>
/// Resource Monitor's details in one window: network connections and listening ports, memory per process,
/// disk activity per file, and a handle / DLL search. It follows the main window's samples while open.
/// </summary>
public partial class ResourceWindow : Window
{
    readonly bool _elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    readonly Dictionary<int, string> _names = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly RowSet<ConnRow> _conns = new();
    readonly RowSet<ListenRow> _listen = new();
    readonly RowSet<MemRow> _mem = new();
    readonly RowSet<DiskRow> _disk = new();
    readonly ObservableCollection<HandleRow> _handles = new();
    readonly FlowResolver _resolver = new();
    readonly MemoryLists _memLists = new();
    DiskTrace? _diskTrace;
    double _lastNetAt, _lastDiskAt;
    bool _busy;
    string _filter = "";
    CancellationTokenSource? _searchCts;

    public ResourceWindow()
    {
        InitializeComponent();
        Icon = IconCache.AppIcon(32);
        if (_elevated) Title += " (Administrator)";

        SetupGrid(ConnGrid, _conns.View, ("Process", nameof(ConnRow.Process), 150, null, false, null),
            ("PID", nameof(ConnRow.PidText), 60, nameof(ConnRow.Pid), true, null),
            ("Protocol", nameof(ConnRow.Proto), 70, null, false, null),
            ("Local address", nameof(ConnRow.LocalAddr), 150, null, false, null),
            ("Local port", nameof(ConnRow.LocalPortText), 76, nameof(ConnRow.LocalPort), true, null),
            ("Remote address", nameof(ConnRow.RemoteAddr), 150, null, false, null),
            ("Remote port", nameof(ConnRow.RemotePortText), 84, nameof(ConnRow.RemotePort), true, null),
            ("Host name", nameof(ConnRow.Host), -1, null, false, "Reverse DNS name of the remote address"),
            ("State", nameof(ConnRow.State), 96, null, false, null),
            ("Sent", nameof(ConnRow.SendText), 84, nameof(ConnRow.Send), true, "Upload right now"),
            ("Received", nameof(ConnRow.RecvText), 84, nameof(ConnRow.Recv), true, "Download right now"),
            ("Total", nameof(ConnRow.TotalText), 84, nameof(ConnRow.Total), true, "Sent + received since this window opened"));
        SetupGrid(ListenGrid, _listen.View, ("Process", nameof(ListenRow.Process), 180, null, false, null),
            ("PID", nameof(ListenRow.PidText), 60, nameof(ListenRow.Pid), true, null),
            ("Protocol", nameof(ListenRow.Proto), 76, null, false, null),
            ("Address", nameof(ListenRow.Address), 220, null, false, "Unspecified = listening on every network interface"),
            ("Port", nameof(ListenRow.PortText), 70, nameof(ListenRow.Port), true, null),
            ("Service", nameof(ListenRow.Service), -1, null, false, "Well-known use of the port"));
        SetupGrid(MemGrid, _mem.View, ("Process", nameof(MemRow.Process), -1, null, false, null),
            ("PID", nameof(MemRow.PidText), 64, nameof(MemRow.Pid), true, null),
            ("Hard faults/sec", nameof(MemRow.HardFaultsText), 110, nameof(MemRow.HardFaults), true,
                "Pages read back from disk per second because they were not in RAM. Many of them make a PC feel slow."),
            ("Commit", nameof(MemRow.CommitText), 96, nameof(MemRow.Commit), true,
                "Memory the process has reserved from RAM + page file (what counts against the commit limit)"),
            ("Working set", nameof(MemRow.WorkingSetText), 100, nameof(MemRow.WorkingSet), true, "Physical RAM in use right now"),
            ("Shareable", nameof(MemRow.ShareableText), 96, nameof(MemRow.Shareable), true,
                "Part of the working set other processes may share (DLLs, mapped files)"),
            ("Private", nameof(MemRow.PrivateText), 96, nameof(MemRow.Private), true,
                "Part of the working set only this process can use"));
        SetupGrid(DiskGrid, _disk.View, ("Process", nameof(DiskRow.Process), 160, null, false, null),
            ("PID", nameof(DiskRow.PidText), 60, nameof(DiskRow.Pid), true, null),
            ("File", nameof(DiskRow.File), -1, null, false, null),
            ("Read", nameof(DiskRow.ReadText), 90, nameof(DiskRow.Read), true, "Bytes read per second, averaged over the last minute"),
            ("Write", nameof(DiskRow.WriteText), 90, nameof(DiskRow.Write), true, "Bytes written per second, averaged over the last minute"),
            ("Total", nameof(DiskRow.TotalText), 90, nameof(DiskRow.Total), true, null),
            ("Response time", nameof(DiskRow.ResponseText), 110, nameof(DiskRow.Response), true,
                "Average time the disk took to complete this file's reads and writes over the last minute"));
        var hv = (ListCollectionView)CollectionViewSource.GetDefaultView(_handles);
        hv.Filter = o => Wanted(((HandleRow)o).Pid);
        SetupGrid(HandleGrid, hv, ("Process", nameof(HandleRow.Process), 160, null, false, null),
            ("PID", nameof(HandleRow.PidText), 60, nameof(HandleRow.Pid), true, null),
            ("Type", nameof(HandleRow.Type), 110, null, false, null),
            ("Name", nameof(HandleRow.Name), -1, null, false, null),
            ("Details", nameof(HandleRow.Detail), 220, null, false, "Handle value, or version, load address and size of a DLL"));

        Sort(ConnGrid, nameof(ConnRow.Process), ListSortDirection.Ascending);
        Sort(ListenGrid, nameof(ListenRow.Port), ListSortDirection.Ascending);
        Sort(MemGrid, nameof(MemRow.HardFaults), ListSortDirection.Descending, nameof(MemRow.Commit));
        Sort(DiskGrid, nameof(DiskRow.Total), ListSortDirection.Descending);

        if (NetTrace.Current != null) NetTrace.Current.CollectFlows = true;
        Loaded += (_, _) => StartDiskTrace();
        Closed += (_, _) =>
        {
            if (NetTrace.Current != null) NetTrace.Current.CollectFlows = false;
            _searchCts?.Cancel();
            _diskTrace?.Dispose();
            _memLists.Dispose();
        };
        UpdateAdminNote();
    }

    void StartDiskTrace()
    {
        // Starting a kernel trace takes a moment and only works as administrator.
        if (!_elevated) return;
        Task.Run(() => new DiskTrace()).ContinueWith(t =>
        {
            if (!IsLoaded) { t.Result.Dispose(); return; }
            _diskTrace = t.Result;
            UpdateAdminNote();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Shows only processes matching <paramref name="text"/> (an image name or PID).</summary>
    public void SetFilter(string text)
    {
        FilterBox.Text = text;
        FilterBox.SelectAll();
    }

    public void ShowTab(int index) => Tabs.SelectedIndex = index;

    // ───────────────────────── sampling ─────────────────────────

    /// <summary>Called by the main window after every sample.</summary>
    public async void OnSnapshot(Snapshot snap)
    {
        foreach (var p in snap.Procs) _names[p.Key.Pid] = p.Raw.Name;
        if (_names.Count > snap.Procs.Count + 256)
        {
            var alive = snap.Procs.Select(p => p.Key.Pid).ToHashSet();
            foreach (var pid in _names.Keys.Where(k => !alive.Contains(k)).ToList()) _names.Remove(pid);
        }
        ApplyMemory(snap);
        if (_busy) return;
        _busy = true;
        try
        {
            var trace = NetTrace.Current;
            var disk = _diskTrace;
            var (sockets, flows, io, ioNames, lists) = await Task.Run(() =>
            {
                var s = SocketTables.Read();
                var f = trace != null && trace.CollectFlows ? trace.TakeFlows() : null;
                Dictionary<ulong, string>? names = null;
                var d = disk != null && disk.Available ? disk.Take(out names) : null;
                return (s, f, d, names, _memLists.Sample());
            });
            double now = _clock.Elapsed.TotalSeconds;
            ApplyNetwork(sockets, flows, now);
            ApplyDisk(io, ioNames, now);
            ApplyMemoryBar(lists);
        }
        catch (Exception ex) { Status.Text = "Error: " + ex.Message; }
        finally { _busy = false; }
    }

    string Name(int pid) => pid == 0 ? "System Idle Process" : pid == 4 ? "System" : _names.TryGetValue(pid, out var n) ? n : $"PID {pid}";

    void ApplyNetwork(List<SocketEntry> sockets, Dictionary<NetFlowKey, (long send, long recv)>? flows, double now)
    {
        double dt = _lastNetAt > 0 ? Math.Max(0.1, now - _lastNetAt) : 1;
        _lastNetAt = now;
        foreach (var r in _conns.Rows) { r.SendNow = r.RecvNow = 0; r.InTable = false; }

        foreach (var s in sockets)
        {
            if (s.Listening)
            {
                string addr = s.LocalAddr.Equals(IPAddress.Any) ? "IPv4 unspecified" : s.LocalAddr.Equals(IPAddress.IPv6Any) ? "IPv6 unspecified" : s.LocalAddr.ToString();
                var l = _listen.Get($"{(s.Udp ? "U" : "T")}|{s.Pid}|{s.LocalAddr}|{s.LocalPort}", () => new ListenRow
                {
                    Pid = s.Pid, Proto = s.Udp ? "UDP" : "TCP", Address = addr, Port = s.LocalPort, Service = Services.Name(s.LocalPort, s.Udp),
                });
                l.Process = Name(s.Pid);
                l.Seen = now;
                continue;
            }
            var c = _conns.Get(ConnKey(false, s.Pid, s.LocalAddr, s.LocalPort, s.RemoteAddr!, s.RemotePort),
                               () => NewConn(s.Pid, false, s.V6, s.LocalAddr, s.LocalPort, s.RemoteAddr!, s.RemotePort));
            c.InTable = true;
            c.State = SocketEntry.StateName(s.State);
            c.Seen = now;
        }

        if (flows != null)
        {
            var localPorts = sockets.Select(s => (s.Pid, s.Udp, s.LocalPort)).ToHashSet();
            foreach (var (k, (send, recv)) in flows)
            {
                var r = _resolver.Resolve(k, localPorts);
                var c = _conns.Get(ConnKey(k.Udp, k.Pid, r.Local, r.LocalPort, r.Remote, r.RemotePort),
                                   () => NewConn(k.Pid, k.Udp, k.V6, r.Local, r.LocalPort, r.Remote, r.RemotePort));
                c.SendNow += send / dt; c.RecvNow += recv / dt;
                c.TotalNow += send + recv;
                c.Active = now;
                if (!c.InTable) c.State = k.Udp ? "" : "Closed";
            }
        }

        // TCP connections leave with the table (after a few seconds if they had traffic); UDP flows after a quiet minute.
        _conns.Sweep(c => c.InTable || now - c.Active < (c.Proto.StartsWith("UDP") ? 60 : 5));
        _listen.Sweep(l => l.Seen == now);
        foreach (var c in _conns.Rows)
        {
            c.Process = c.Pid != 0 ? Name(c.Pid) : "None (closing)";
            c.Host = HostNames.Get(c.Remote);
            c.Publish(flows != null);
        }

        int tcp = _conns.Rows.Count(c => c.InTable), shown = _conns.View.Count;
        ConnTitle.Text = $"Connections · {tcp} TCP" + (flows != null ? $", {_conns.Rows.Count(c => c.Proto.StartsWith("UDP"))} UDP flows with recent traffic" : "") +
                         (shown != _conns.Rows.Count ? $" · {shown} shown" : "");
        ListenTitle.Text = $"Listening ports · {_listen.Rows.Count}" + (_listen.View.Count != _listen.Rows.Count ? $" · {_listen.View.Count} shown" : "");
    }

    static string ConnKey(bool udp, int pid, IPAddress la, int lp, IPAddress ra, int rp) => $"{(udp ? "U" : "T")}|{pid}|{la}|{lp}|{ra}|{rp}";

    static ConnRow NewConn(int pid, bool udp, bool v6, IPAddress la, int lp, IPAddress ra, int rp) => new()
    {
        Pid = pid, Proto = (udp ? "UDP" : "TCP") + (v6 ? "v6" : ""), LocalAddr = la.ToString(), LocalPort = lp,
        Remote = ra, RemoteAddr = ra.ToString(), RemotePort = rp,
    };

    void ApplyMemory(Snapshot snap)
    {
        double now = _clock.Elapsed.TotalSeconds;
        foreach (var p in snap.Procs)
        {
            var r = _mem.Get(p.Key, () => new MemRow { Pid = p.Key.Pid, Process = p.Raw.Name });
            r.HardFaults = p.HardFaults;
            r.Commit = p.Raw.PrivateBytes;
            r.WorkingSet = p.Raw.WorkingSet;
            r.Private = Math.Min(p.Raw.WorkingSetPrivate, p.Raw.WorkingSet);
            r.Shareable = p.Raw.WorkingSet - r.Private;
            r.Seen = now;
            r.Publish();
        }
        _mem.Sweep(r => r.Seen == now);
        double hf = snap.Procs.Sum(p => p.HardFaults);
        MemTitle.Text = $"Processes · {hf:N0} hard faults/sec in total" + (_mem.View.Count != _mem.Rows.Count ? $" · {_mem.View.Count} shown" : "");
    }

    void ApplyMemoryBar(MemoryLists.Result m)
    {
        if (m.Total <= 0) return;
        double inUse = Math.Max(0, m.Total - m.Modified - m.Standby - m.Free);
        double[] parts = { m.Reserved, inUse, m.Modified, m.Standby, m.Free };
        for (int i = 0; i < parts.Length; i++)
            MemBar.ColumnDefinitions[i].Width = new GridLength(Math.Max(0, parts[i]), GridUnitType.Star);
        string[] labels = { "Hardware reserved", "In use", "Modified", "Standby", "Free" };
        string[] colors = { "#8A8F98", "#3FB37F", "#E8A33D", "#3B8EEA", "#2A3B8EEA" };
        if (MemLegend.Children.Count == 0)
            for (int i = 0; i < labels.Length; i++)
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 0) };
                sp.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 10, Height = 10, RadiusX = 2, RadiusY = 2, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                    Fill = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(colors[i])!,
                });
                sp.Children.Add(new TextBlock());
                MemLegend.Children.Add(sp);
            }
        for (int i = 0; i < labels.Length; i++)
            ((TextBlock)((StackPanel)MemLegend.Children[i]).Children[1]).Text = $"{labels[i]} {Fmt.Bytes(parts[i])}";
        MemSummary.Text = $"Available {Fmt.Bytes(m.Standby + m.Free)} · Cached {Fmt.Bytes(m.Standby + m.Modified)} · " +
                          $"Total {Fmt.Bytes(m.Total)}" + (m.Installed > 0 ? $" · Installed {Fmt.Bytes(m.Installed)}" : "");
    }

    void ApplyDisk(Dictionary<(int pid, ulong file), FileIo>? io, Dictionary<ulong, string>? names, double now)
    {
        if (io == null)
        {
            DiskTitle.Text = _elevated
                ? (_diskTrace == null ? "Starting the disk trace…" : $"Per-file disk activity isn't available ({_diskTrace.Error}).")
                : "Per-file disk activity needs administrator rights.";
            return;
        }
        double dt = _lastDiskAt > 0 ? now - _lastDiskAt : 1;
        _lastDiskAt = now;
        var drives = _drives ??= HandleSearch.DriveMap();
        foreach (var ((pid, file), x) in io)
        {
            string name = names != null && names.TryGetValue(file, out var n) ? HandleSearch.Friendly("File", n, drives) : "(file name not known yet)";
            var r = _disk.Get($"{pid}|{name}", () => new DiskRow { Pid = pid, File = name });
            r.Add(now, x);
        }
        foreach (var r in _disk.Rows) { r.Process = Name(r.Pid); r.Publish(now); }
        _disk.Sweep(r => r.HasRecent(now));
        DiskTitle.Text = $"Files with disk activity in the last minute · {_disk.Rows.Count}" +
                         (_disk.View.Count != _disk.Rows.Count ? $" · {_disk.View.Count} shown" : "") +
                         ". Reads served from the file cache don't reach the disk and aren't listed.";
    }

    List<(string device, string drive)>? _drives;

    // ───────────────────────── handles and modules ─────────────────────────

    void HandleSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { HandleGo_Click(sender, e); e.Handled = true; }
    }

    void HandleSearch_TextChanged(object sender, TextChangedEventArgs e) =>
        HandleHint.Visibility = HandleQuery.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    async void HandleGo_Click(object sender, RoutedEventArgs e)
    {
        string text = HandleQuery.Text.Trim();
        var pids = _names.Keys.Where(Wanted).ToList();
        if (text.Length == 0 && pids.Count > 3)
        {
            HandleStatus.Text = "Type a name to search for, or filter to one process (top left) to list all its handles and DLLs.";
            return;
        }
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        int kind = HandleKind.SelectedIndex;
        var wanted = pids.ToHashSet();
        var names = new Dictionary<int, string>(_names);
        string ProcName(int pid) => names.TryGetValue(pid, out var n) ? n : $"PID {pid}";
        _handles.Clear();
        HandleGo.IsEnabled = false;
        HandleStatus.Text = "Searching…";
        var progress = new Progress<string>(s => { if (!cts.IsCancellationRequested) HandleStatus.Text = s; });
        try
        {
            var (hits, deniedH, deniedM) = await Task.Run(() =>
            {
                var all = new List<HandleHit>();
                int dh = 0, dm = 0;
                if (kind != 2) all.AddRange(HandleSearch.Handles(text, wanted.Contains, ProcName, ((IProgress<string>)progress).Report, cts.Token, out dh));
                if (kind != 1) all.AddRange(HandleSearch.Modules(text, wanted, cts.Token, out dm));
                return (all, dh, dm);
            }, cts.Token);
            foreach (var h in hits.OrderBy(h => ProcName(h.Pid), StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Pid).ThenBy(h => h.Type).ThenBy(h => h.Name))
                _handles.Add(new HandleRow { Pid = h.Pid, Process = ProcName(h.Pid), Type = h.Type, Name = h.Name, Detail = h.Detail });
            int denied = Math.Max(deniedH, deniedM);
            HandleStatus.Text = $"{hits.Count:N0} found" + (hits.Count > 0 && text.Length > 0 ? $" for “{text}”" : "") +
                (denied > 0 ? $" · {denied} process{(denied == 1 ? "" : "es")} could not be opened" + (_elevated ? "" : " (run as admin to include them)") : "");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HandleStatus.Text = "Search failed: " + ex.Message; }
        finally { if (ReferenceEquals(_searchCts, cts)) HandleGo.IsEnabled = true; }
    }

    // ───────────────────────── filter, tabs, admin ─────────────────────────

    bool Wanted(int pid)
    {
        if (_filter.Length == 0) return true;
        if (int.TryParse(_filter, out int want)) return pid == want;
        return Name(pid).Contains(_filter, StringComparison.OrdinalIgnoreCase);
    }

    void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _filter = FilterBox.Text.Trim();
        FilterHint.Visibility = FilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearFilter.Visibility = _filter.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var v in new ICollectionView[] { _conns.View, _listen.View, _mem.View, _disk.View, CollectionViewSource.GetDefaultView(_handles) })
            v.Refresh();
    }

    void ClearFilter_Click(object sender, RoutedEventArgs e) => FilterBox.Clear();

    void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == Tabs) UpdateAdminNote();
    }

    void UpdateAdminNote()
    {
        string? note = Tabs.SelectedIndex switch
        {
            0 when NetTrace.Current == null => _elevated ? "Traffic per connection isn't available." : "Traffic per connection needs administrator rights.",
            2 when _diskTrace is not { Available: true } => _elevated ? null : "Disk activity per file needs administrator rights.",
            3 when !_elevated => "Handles and DLLs of elevated and system processes need administrator rights.",
            _ => null,
        };
        AdminNote.Visibility = note == null ? Visibility.Collapsed : Visibility.Visible;
        AdminNoteText.Text = note ?? "";
        if (AdminNote.Child is TextBlock tb && tb.Inlines.LastInline is System.Windows.Documents.Hyperlink link)
            link.IsEnabled = !_elevated;
    }

    void RunAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Application.Current.MainWindow?.Close();
        }
        catch (Win32Exception) { /* the UAC prompt was declined */ }
    }

    // ───────────────────────── grid helpers ─────────────────────────

    void SetupGrid(DataGrid g, ICollectionView view, params (string header, string path, double width, string? sort, bool right, string? tip)[] cols)
    {
        g.AutoGenerateColumns = false;
        g.IsReadOnly = true;
        g.HeadersVisibility = DataGridHeadersVisibility.Column;
        g.GridLinesVisibility = DataGridGridLinesVisibility.None;
        g.SelectionMode = DataGridSelectionMode.Extended;
        g.CanUserAddRows = false;
        g.CanUserResizeRows = false;
        g.RowHeight = 26;
        g.BorderThickness = new Thickness(0);
        g.Background = System.Windows.Media.Brushes.Transparent;
        g.RowBackground = System.Windows.Media.Brushes.Transparent;
        g.AlternatingRowBackground = System.Windows.Media.Brushes.Transparent;
        g.EnableRowVirtualization = true;
        VirtualizingPanel.SetVirtualizationMode(g, VirtualizationMode.Recycling);
        g.ClipboardCopyMode = DataGridClipboardCopyMode.IncludeHeader;
        if (view is ListCollectionView lv && !ReferenceEquals(view, CollectionViewSource.GetDefaultView(_handles))) lv.IsLiveSorting = true;
        g.ItemsSource = view;

        var rightStyle = new Style(typeof(TextBlock));
        rightStyle.Setters.Add(new Setter(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Right));
        rightStyle.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(6, 0, 8, 0)));
        rightStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
        var leftStyle = new Style(typeof(TextBlock));
        leftStyle.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(6, 0, 6, 0)));
        leftStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
        leftStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        leftStyle.Setters.Add(new Setter(ToolTipProperty, new Binding("Text") { RelativeSource = RelativeSource.Self }));

        foreach (var (header, path, width, sort, right, tip) in cols)
        {
            g.Columns.Add(new DataGridTextColumn
            {
                Header = tip == null ? header : new TextBlock { Text = header, ToolTip = tip },
                Binding = new Binding(path),
                SortMemberPath = sort ?? path,
                Width = width < 0 ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width),
                MinWidth = width < 0 ? 160 : 40,
                ElementStyle = right ? rightStyle : leftStyle,
            });
        }

        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "Copy", InputGestureText = "Ctrl+C", Command = ApplicationCommands.Copy, CommandTarget = g };
        menu.Items.Add(copy);
        var open = new MenuItem { Header = "Open file location" };
        open.Click += (_, _) =>
        {
            if (g.SelectedItem is IHasPath { Path: { } p } && System.IO.Path.IsPathFullyQualified(p)) MainWindow.ShowInExplorer(p);
        };
        if (g == DiskGrid || g == HandleGrid) menu.Items.Add(open);
        var only = new MenuItem { Header = "Show only this process" };
        only.Click += (_, _) => { if (g.SelectedItem is IHasPid r) FilterBox.Text = r.Pid.ToString(); };
        menu.Items.Add(only);
        menu.Opened += (_, _) => open.IsEnabled = g.SelectedItem is IHasPath { Path: { } p } && System.IO.Path.IsPathFullyQualified(p);
        g.ContextMenu = menu;
    }

    static void Sort(DataGrid g, string key, ListSortDirection dir, string? then = null)
    {
        var v = (ICollectionView)g.ItemsSource;
        v.SortDescriptions.Add(new SortDescription(key, dir));
        if (then != null) v.SortDescriptions.Add(new SortDescription(then, dir));
        foreach (var c in g.Columns) if (c.SortMemberPath == key) c.SortDirection = dir;
    }

    /// <summary>Rows kept in place by key, so selection and scrolling survive updates.</summary>
    sealed class RowSet<T> where T : Bindable, IHasPid
    {
        readonly Dictionary<object, T> _byKey = new();
        public readonly ObservableCollection<T> Rows = new();
        public readonly ListCollectionView View;
        public Func<int, bool>? Want;

        public RowSet()
        {
            View = (ListCollectionView)CollectionViewSource.GetDefaultView(Rows);
        }

        public T Get(object key, Func<T> make)
        {
            if (_byKey.TryGetValue(key, out var r)) return r;
            r = make();
            r.Key = key;
            _byKey[key] = r;
            Rows.Add(r);
            return r;
        }

        public void Sweep(Func<T, bool> keep)
        {
            for (int i = Rows.Count - 1; i >= 0; i--)
            {
                var r = Rows[i];
                if (keep(r)) continue;
                Rows.RemoveAt(i);
                _byKey.Remove(r.Key!);
            }
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        foreach (var v in new[] { _conns.View, _listen.View, _mem.View, _disk.View })
            v.Filter = o => Wanted(((IHasPid)o).Pid);
    }
}

// ───────────────────────── row types ─────────────────────────

public interface IHasPid { int Pid { get; } }
public interface IHasPath { string? Path { get; } }

public abstract class Bindable : INotifyPropertyChanged
{
    public object? Key;
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class ConnRow : Bindable, IHasPid
{
    public int Pid { get; init; }
    public string PidText => Pid.ToString();
    string _process = ""; public string Process { get => _process; set => Set(ref _process, value); }
    public string Proto { get; init; } = "";
    public string LocalAddr { get; init; } = "";
    public int LocalPort { get; init; }
    public string LocalPortText => LocalPort.ToString();
    public IPAddress? Remote { get; init; }
    public string RemoteAddr { get; init; } = "";
    public int RemotePort { get; init; }
    public string RemotePortText => RemotePort == 0 ? "" : RemotePort.ToString();
    string _host = ""; public string Host { get => _host; set => Set(ref _host, value); }
    string _state = ""; public string State { get => _state; set => Set(ref _state, value); }

    public bool InTable;
    public double Seen, Active = double.MinValue;
    /// <summary>Bytes per second summed while this sample's flows are added; Publish shows them.</summary>
    public double SendNow, RecvNow;
    public long TotalNow;

    double _send, _recv; long _total;
    public double Send { get => _send; private set => Set(ref _send, value); }
    public double Recv { get => _recv; private set => Set(ref _recv, value); }
    public long Total { get => _total; private set => Set(ref _total, value); }
    string _sendT = "", _recvT = "", _totalT = "";
    public string SendText { get => _sendT; private set => Set(ref _sendT, value); }
    public string RecvText { get => _recvT; private set => Set(ref _recvT, value); }
    public string TotalText { get => _totalT; private set => Set(ref _totalT, value); }

    public void Publish(bool haveTraffic)
    {
        Send = SendNow; Recv = RecvNow; Total = TotalNow;
        SendText = haveTraffic ? Fmt.NetRate(Send) : "";
        RecvText = haveTraffic ? Fmt.NetRate(Recv) : "";
        TotalText = haveTraffic ? ResFmt.Size(Total) : "";
    }
}

public sealed class ListenRow : Bindable, IHasPid
{
    public int Pid { get; init; }
    public string PidText => Pid.ToString();
    string _process = ""; public string Process { get => _process; set => Set(ref _process, value); }
    public string Proto { get; init; } = "";
    public string Address { get; init; } = "";
    public int Port { get; init; }
    public string PortText => Port.ToString();
    public string Service { get; init; } = "";
    public double Seen;
}

public sealed class MemRow : Bindable, IHasPid
{
    public int Pid { get; init; }
    public string PidText => Pid.ToString();
    public string Process { get; init; } = "";
    public double Seen;
    double _hf; long _commit, _ws, _sh, _priv;
    public double HardFaults { get => _hf; set => Set(ref _hf, value); }
    public long Commit { get => _commit; set => Set(ref _commit, value); }
    public long WorkingSet { get => _ws; set => Set(ref _ws, value); }
    public long Shareable { get => _sh; set => Set(ref _sh, value); }
    public long Private { get => _priv; set => Set(ref _priv, value); }
    string _hfT = "", _cT = "", _wsT = "", _shT = "", _pT = "";
    public string HardFaultsText { get => _hfT; private set => Set(ref _hfT, value); }
    public string CommitText { get => _cT; private set => Set(ref _cT, value); }
    public string WorkingSetText { get => _wsT; private set => Set(ref _wsT, value); }
    public string ShareableText { get => _shT; private set => Set(ref _shT, value); }
    public string PrivateText { get => _pT; private set => Set(ref _pT, value); }

    public void Publish()
    {
        HardFaultsText = HardFaults < 0.5 ? "0" : HardFaults.ToString("N0");
        CommitText = ResFmt.Size(Commit);
        WorkingSetText = ResFmt.Size(WorkingSet);
        ShareableText = ResFmt.Size(Shareable);
        PrivateText = ResFmt.Size(Private);
    }
}

public sealed class DiskRow : Bindable, IHasPid, IHasPath
{
    const double Window = 60;
    readonly Queue<(double at, FileIo io)> _recent = new();
    public int Pid { get; init; }
    public string PidText => Pid.ToString();
    string _process = ""; public string Process { get => _process; set => Set(ref _process, value); }
    public string File { get; init; } = "";
    public string? Path => File;
    double _read, _write, _resp;
    public double Read { get => _read; private set => Set(ref _read, value); }
    public double Write { get => _write; private set => Set(ref _write, value); }
    double _total; public double Total { get => _total; private set => Set(ref _total, value); }
    public double Response { get => _resp; private set => Set(ref _resp, value); }
    string _rT = "", _wT = "", _tT = "", _respT = "";
    public string ReadText { get => _rT; private set => Set(ref _rT, value); }
    public string WriteText { get => _wT; private set => Set(ref _wT, value); }
    public string TotalText { get => _tT; private set => Set(ref _tT, value); }
    public string ResponseText { get => _respT; private set => Set(ref _respT, value); }

    public void Add(double now, FileIo io) => _recent.Enqueue((now, io));

    public bool HasRecent(double now) => _recent.Count > 0;

    public void Publish(double now)
    {
        while (_recent.Count > 0 && now - _recent.Peek().at > Window) _recent.Dequeue();
        long r = 0, w = 0, n = 0; double resp = 0;
        foreach (var (_, io) in _recent) { r += io.Read; w += io.Write; n += io.Count; resp += io.Response; }
        Read = r / Window; Write = w / Window;
        Total = Read + Write;
        Response = n > 0 ? resp / n * 1000 : 0;
        ReadText = ResFmt.Rate(Read);
        WriteText = ResFmt.Rate(Write);
        TotalText = ResFmt.Rate(Read + Write);
        ResponseText = n > 0 ? $"{Response:0.0} ms" : "";
    }
}

public sealed class HandleRow : IHasPid, IHasPath
{
    public int Pid { get; init; }
    public string PidText => Pid.ToString();
    public string Process { get; init; } = "";
    public string Type { get; init; } = "";
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
    public string? Path => Type is "File" or "Module" ? Name : null;
}

/// <summary>Byte sizes and rates in the units Resource Monitor uses: KB for small, MB and GB above.</summary>
public static class ResFmt
{
    public static string Size(double b) =>
        b < 1024 * 1024 ? $"{b / 1024:N0} KB" : b < 1024.0 * 1024 * 1024 ? $"{b / 1048576:0.0} MB" : $"{b / 1073741824:0.00} GB";

    public static string Rate(double bps) =>
        bps < 1 ? "0 B/s" : bps < 1024 ? $"{bps:0} B/s" : bps < 1048576 ? $"{bps / 1024:0.0} KB/s" : $"{bps / 1048576:0.0} MB/s";
}
