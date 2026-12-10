using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace RowPeek;

internal sealed partial class DataPage
{
    private readonly Button columnsButton = ButtonIcons.Tool("Columns", "M4,3 H7 V21 H4 Z M10,3 H13 V21 H10 Z M16,3 H19 V21 H16 Z");
    private readonly DispatcherTimer layoutTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool rebuildingColumns;

    private void InitializeLayout()
    {
        grid.CanUserReorderColumns = true;
        columnsButton.Click += (_, _) => new Flyout { Content = LayoutPanel() }.ShowAt(columnsButton);
        grid.ColumnReordered += (_, _) => ScheduleLayout();
        layoutTimer.Tick += (_, _) => FlushLayout();
        DetachedFromVisualTree += (_, _) => FlushLayout();
    }

    private void ScheduleLayout()
    {
        if (rebuildingColumns) return;
        layoutTimer.Stop();
        layoutTimer.Start();
    }

    internal void FlushLayout()
    {
        if (!layoutTimer.IsEnabled) return;
        layoutTimer.Stop();
        var layout = grid.Columns.OrderBy(c => c.DisplayIndex).Select(c => new ColumnLayout(
            columns[grid.Columns.IndexOf(c)], !c.IsVisible, c.Width.IsAbsolute ? c.Width.Value : null)).ToArray();
        TableLayouts.Save(profile.Id, table, layout);
    }

    private void ApplyLayout(ColumnLayout[] layout)
    {
        var byName = layout.ToDictionary(c => c.Name, StringComparer.Ordinal);
        int display = 0;
        foreach (string name in layout.Select(c => c.Name).Concat(columns).Distinct())
        {
            int index = Array.IndexOf(columns, name);
            if (index < 0) continue;
            var c = grid.Columns[index];
            var saved = byName.GetValueOrDefault(name);
            c.IsVisible = saved?.Hidden != true;
            c.DisplayIndex = display++;
            c.Width = saved?.Width is double w && double.IsFinite(w) && w >= c.MinWidth
                ? new DataGridLength(w) : DataGridLength.Auto;
        }
        UpdateColumnsTip();
    }

    private void UpdateColumnsTip()
    {
        int hidden = grid.Columns.Count(c => !c.IsVisible);
        columnsButton.Classes.Set("active", hidden > 0);
        columnsButton.Bind(ToolTip.TipProperty, Lang.Live(() => hidden == 0 ? Lang.T("Columns") : Lang.T("{0} hidden", hidden)));
    }

    internal void ResetLayout()
    {
        rebuildingColumns = true;
        try { ApplyLayout([]); }
        finally { rebuildingColumns = false; }
        layoutTimer.Stop();
        TableLayouts.Save(profile.Id, table, []);
    }

    private ContextMenu HeaderMenu(int index)
    {
        MenuItem Item(string label, Action click)
        {
            var item = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label(label) };
            item.Click += (_, _) => click();
            return item;
        }
        return new ContextMenu { Items = {
            Item("Hide column", () => grid.Columns[index].IsVisible = false),
            Item("Show all columns", () => SetVisibility(false)),
            Item("Columns…", () => new Flyout { Content = LayoutPanel() }.ShowAt(columnsButton))
        } };
    }

    private void SetVisibility(bool onlyKeys)
    {
        for (int i = 0; i < columns.Length; i++) grid.Columns[i].IsVisible = !onlyKeys || keyIndices.Contains(i);
    }

    internal Control LayoutPanel()
    {
        var search = new TextBox { [!TextBox.WatermarkProperty] = Lang.Label("Filter") };
        var list = new StackPanel();
        Button ActionButton(string label, Action click)
        {
            var button = new Button { [!ContentControl.ContentProperty] = Lang.Label(label) };
            button.Click += (_, _) => { click(); Populate(); };
            return button;
        }
        void Populate()
        {
            list.Children.Clear();
            foreach (var column in grid.Columns.OrderBy(c => c.DisplayIndex))
            {
                string name = columns[grid.Columns.IndexOf(column)];
                if (!name.Contains(search.Text ?? "", StringComparison.OrdinalIgnoreCase)) continue;
                var check = new CheckBox { Content = name, IsChecked = column.IsVisible };
                check.IsCheckedChanged += (_, _) => column.IsVisible = check.IsChecked == true;
                var line = new DockPanel();
                foreach (var (arrow, step) in new[] { ("↓", 1), ("↑", -1) })
                {
                    int target = column.DisplayIndex + step;
                    var move = new Button { Content = arrow, IsEnabled = target >= 0 && target < columns.Length };
                    move.Click += (_, _) => { column.DisplayIndex = target; ScheduleLayout(); Populate(); };
                    DockPanel.SetDock(move, Dock.Right);
                    line.Children.Add(move);
                }
                line.Children.Add(check);
                list.Children.Add(line);
            }
        }
        search.TextChanged += (_, _) => Populate();
        Populate();
        return new StackPanel { MinWidth = 240, Spacing = 4, Children = { search,
            new ScrollViewer { MaxHeight = 320, Content = list },
            ActionButton("Show all", () => SetVisibility(false)), ActionButton("Hide all except keys", () => SetVisibility(true)),
            ActionButton("Reset layout", ResetLayout) } };
    }
}
