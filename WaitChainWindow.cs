using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace TaskScope;

/// <summary>"Analyze wait chain": shows what a (hung) process's threads are waiting on, and lets you end the blocker.</summary>
public sealed class WaitChainWindow : Window
{
    readonly int _pid;
    readonly string _name;
    readonly Func<int, string> _procName;
    readonly TreeView _tree = new() { Margin = new Thickness(0, 10, 0, 0) };
    readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    readonly Button _end = new() { Content = "End process", MinWidth = 110, Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };

    public WaitChainWindow(int pid, string name, Func<int, string> procName)
    {
        _pid = pid; _name = name; _procName = procName;
        Title = $"Wait chain · {name} (PID {pid})";
        Width = 760; Height = 520; MinWidth = 480; MinHeight = 300;
        FontSize = 13;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var refresh = new Button { Content = "Refresh", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        refresh.Click += (_, _) => Load();
        var close = new Button { Content = "Close", MinWidth = 90, IsCancel = true };
        _end.Click += (_, _) => EndSelected();
        _tree.SelectedItemChanged += (_, _) =>
        {
            int target = SelectedPid();
            _end.IsEnabled = target > 4;
            _end.Content = target > 4 ? $"End {_procName(target)} ({target})" : "End process";
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(_end); buttons.Children.Add(refresh); buttons.Children.Add(close);
        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 16) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = $"What {name}'s threads are waiting on", FontWeight = FontWeights.SemiBold, FontSize = 14 });
        head.Children.Add(_summary);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(buttons); root.Children.Add(head); root.Children.Add(_tree);
        Content = root;
        Loaded += (_, _) => Load();
    }

    void Load()
    {
        _tree.Items.Clear();
        int[] tids;
        try
        {
            using var p = Process.GetProcessById(_pid);
            tids = p.Threads.Cast<ProcessThread>().Select(t => t.Id).ToArray();
        }
        catch (Exception ex) { _summary.Text = $"Can't read the threads: {ex.Message}"; return; }

        var chains = WaitChain.Analyze(tids, out string? error);
        var waiting = chains.Where(c => c.chain.Count > 1).ToList();
        int otherProcs = waiting.SelectMany(c => c.chain).Where(n => n.IsThread && n.Pid != _pid && n.Pid != 0).Select(n => n.Pid).Distinct().Count();

        if (chains.Count == 0)
            _summary.Text = $"No wait information is available ({error ?? "no threads"})." +
                            (error == "access denied" ? " Run TaskScope as admin to analyze elevated and system processes." : "");
        else if (waiting.Count == 0)
            _summary.Text = $"None of the {chains.Count} threads is waiting on a lock, window or another process. " +
                            "If the app isn't responding, it is busy running its own code rather than stuck waiting.";
        else
            _summary.Text = $"{waiting.Count} of {chains.Count} threads {(waiting.Count == 1 ? "is" : "are")} waiting" +
                            (otherProcs > 0 ? $", on {otherProcs} other process{(otherProcs == 1 ? "" : "es")}. Ending the process at the end of a chain may unfreeze {_name}, but its unsaved work is lost." : ".") +
                            (chains.Any(c => c.cycle) ? " A deadlock (threads waiting on each other) was found." : "");

        foreach (var (tid, chain, cycle) in waiting.OrderByDescending(c => c.chain.Count))
        {
            var first = chain[0];
            var top = new TreeViewItem { Header = $"Thread {tid} · {first.Status}" + (first.WaitMs > 0 ? $" · waiting {first.WaitMs / 1000.0:0.#} s" : "") + (cycle ? " · DEADLOCK" : ""), IsExpanded = true, Tag = 0 };
            TreeViewItem parent = top;
            foreach (var n in chain.Skip(1))
            {
                string text = n.IsThread
                    ? $"thread {n.Tid} in {_procName(n.Pid)} (PID {n.Pid}) · {n.Status}" + (n.WaitMs > 0 ? $" · waiting {n.WaitMs / 1000.0:0.#} s" : "")
                    : $"{n.Object} · {n.Status}";
                var item = new TreeViewItem { Header = "→ " + text, IsExpanded = true, Tag = n.IsThread && n.Pid != _pid ? n.Pid : 0 };
                parent.Items.Add(item);
                parent = item;
            }
            _tree.Items.Add(top);
        }
        // Threads that aren't waiting are listed collapsed for completeness.
        var idle = chains.Where(c => c.chain.Count <= 1).ToList();
        if (idle.Count > 0)
        {
            var group = new TreeViewItem { Header = $"{idle.Count} thread{(idle.Count == 1 ? "" : "s")} not waiting on anything traceable", Tag = 0 };
            foreach (var (tid, chain, _) in idle)
                group.Items.Add(new TreeViewItem { Header = $"Thread {tid}" + (chain.Count == 1 ? $" · {chain[0].Status}" : ""), Tag = 0 });
            _tree.Items.Add(group);
        }
    }

    int SelectedPid() => _tree.SelectedItem is TreeViewItem { Tag: int pid } ? pid : 0;

    void EndSelected()
    {
        int pid = SelectedPid();
        if (pid <= 4) return;
        string name = _procName(pid);
        bool critical = Actions.Critical.Contains(name);
        string msg = $"End {name} (PID {pid})? Unsaved work in it will be lost." +
                     (critical ? $"\n\n{name} is part of Windows: ending it may freeze, crash or log you out." : "");
        if (MessageBox.Show(this, msg, "End process", MessageBoxButton.YesNo, critical ? MessageBoxImage.Warning : MessageBoxImage.Question,
                            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            IntPtr h = Native.OpenChecked(new ProcKey(pid, 0), Native.PROCESS_TERMINATE);
            try { if (!Native.TerminateProcess(h, 1)) throw new System.ComponentModel.Win32Exception(); }
            finally { Native.CloseHandle(h); }
        }
        catch (Exception ex) { MessageBox.Show(this, $"Couldn't end {name}: {ex.Message}", "TaskScope", MessageBoxButton.OK, MessageBoxImage.Warning); }
        Load();
    }
}
