using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace TaskScope;

/// <summary>Process list columns: right-click a column header to show or hide columns; choices and order are saved.</summary>
public partial class MainWindow
{
    /// <summary>Columns are identified by their sort key, which is unique per column.</summary>
    static string ColumnKey(DataGridColumn c) => c.SortMemberPath;

    static string ColumnTitle(DataGridColumn c) => c.Header switch
    {
        string s => s,
        TextBlock t => t.Text,
        _ => c.SortMemberPath,
    };

    void InitColumns()
    {
        var hidden = (_settings.HiddenColumns ?? Settings.DefaultHiddenColumns.ToList()).ToHashSet();
        foreach (var c in ProcGrid.Columns)
            c.Visibility = hidden.Contains(ColumnKey(c)) && ColumnKey(c) != "Name" ? Visibility.Collapsed : Visibility.Visible;

        // Restore the order the user dragged the columns into (unknown or new columns keep their place at the end).
        if (_settings.ColumnOrder is { Count: > 0 } order)
        {
            var byKey = ProcGrid.Columns.ToDictionary(ColumnKey);
            var sorted = order.Where(byKey.ContainsKey).Select(k => byKey[k])
                .Concat(ProcGrid.Columns.Where(c => !order.Contains(ColumnKey(c)))).ToList();
            for (int i = 0; i < sorted.Count; i++) sorted[i].DisplayIndex = i;
        }
        ProcGrid.ColumnReordered += (_, _) =>
        {
            _settings.ColumnOrder = ProcGrid.Columns.OrderBy(c => c.DisplayIndex).Select(ColumnKey).ToList();
            _settings.Save();
        };
    }

    /// <summary>Opens the columns menu when the right-click was on a column header (instead of the process menu).</summary>
    bool OpenColumnsMenu(ContextMenuEventArgs e)
    {
        var header = FindAncestor<DataGridColumnHeader>(e.OriginalSource as DependencyObject);
        if (header == null) return false;
        e.Handled = true;
        var menu = BuildColumnsMenu();
        menu.PlacementTarget = header;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        return true;
    }

    ContextMenu BuildColumnsMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "Show columns", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        foreach (var col in ProcGrid.Columns.OrderBy(c => c.DisplayIndex))
        {
            var c = col;
            string key = ColumnKey(c);
            var item = new MenuItem
            {
                Header = ColumnTitle(c),
                IsCheckable = true,
                IsChecked = c.Visibility == Visibility.Visible,
                IsEnabled = key != "Name", // the name column always stays
                StaysOpenOnClick = true,   // tick several in one go
            };
            // Checked/Unchecked rather than Click, so keyboard and accessibility toggles count too.
            RoutedEventHandler toggled = (_, _) =>
            {
                c.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                SaveHiddenColumns();
            };
            item.Checked += toggled;
            item.Unchecked += toggled;
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var reset = new MenuItem { Header = "Reset columns" };
        reset.Click += (_, _) =>
        {
            _settings.HiddenColumns = null;
            _settings.ColumnOrder = null;
            var defaults = Settings.DefaultHiddenColumns.ToHashSet();
            int i = 0;
            foreach (var c in ProcGrid.Columns)
            {
                c.Visibility = defaults.Contains(ColumnKey(c)) ? Visibility.Collapsed : Visibility.Visible;
                c.DisplayIndex = i++;
            }
            _settings.Save();
        };
        menu.Items.Add(reset);
        return menu;
    }

    void SaveHiddenColumns()
    {
        _settings.HiddenColumns = ProcGrid.Columns.Where(c => c.Visibility != Visibility.Visible).Select(ColumnKey).ToList();
        _settings.Save();
    }

    static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }
}
