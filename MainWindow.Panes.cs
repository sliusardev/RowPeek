using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace RowPeek;

internal sealed partial class MainWindow
{
    private readonly HashSet<TabItem> second = [];
    private readonly TabItem?[] visibleTabs = new TabItem?[2];
    private readonly List<TabItem> headings = [];
    private bool arrangingTabs;
    private TabItem? previousTab;
    internal bool IsSplit => second.Count > 0;
    internal int PaneOf(TabItem tab) => second.Contains(tab) ? 1 : 0;
    private int FocusPane => tabs.SelectedItem is TabItem tab ? PaneOf(tab) : 0;
    private IEnumerable<TabItem> Documents => tabs.Items.OfType<TabItem>().Where(t => !headings.Contains(t));

    private Grid? panes;
    private Border[] frames = [];
    private ContentPresenter[] hosts = [];
    private Border line = null!, target = null!;
    private GridSplitter grip = null!;

    private void AttachPanes(INameScope scope)
    {
        panes = scope.Find<Grid>("Panes")!;
        panes.ColumnDefinitions = new ColumnDefinitions("*,0,0");
        panes.RowDefinitions = new RowDefinitions("*,0,0");
        frames = [scope.Find<Border>("FirstPane")!, scope.Find<Border>("SecondPane")!];
        hosts = [scope.Find<ContentPresenter>("FirstPage")!, scope.Find<ContentPresenter>("SecondPage")!];
        line = scope.Find<Border>("PaneLine")!;
        target = scope.Find<Border>("PaneTarget")!;
        grip = scope.Find<GridSplitter>("PaneGrip")!;
        for (int i = 0; i < 2; i++)
        {
            int index = i;
            frames[i].AddHandler(PointerPressedEvent, (_, _) =>
            {
                if (visibleTabs[index] is { } tab) Activate(tab);
            }, RoutingStrategies.Tunnel, true);
            // Keyboard focus entering a pane (Tab) makes it the focused pane, so links open where the user is.
            frames[i].AddHandler(GotFocusEvent, (_, _) =>
            {
                if (visibleTabs[index] is { } tab && tabs.SelectedItem != tab) Activate(tab);
            }, RoutingStrategies.Bubble, true);
        }
        grip.DragCompleted += (_, _) =>
        {
            bool down = UiSettings.SplitDown;
            double length = down ? panes.Bounds.Height : panes.Bounds.Width;
            if (length > 1)
                UiSettings.SaveSplit(down, (down ? frames[0].Bounds.Height : frames[0].Bounds.Width) / (length - 1));
            LayoutPanes();
        };
        LayoutPanes();
        ShowPages();
    }

    private void LayoutPanes()
    {
        if (panes == null) return;
        bool down = UiSettings.SplitDown;
        frames[1].IsVisible = line.IsVisible = grip.IsVisible = IsSplit;
        double ratio = UiSettings.SplitRatio;
        GridLength[] split = [new(ratio, GridUnitType.Star), new(1), new(1 - ratio, GridUnitType.Star)];
        GridLength[] single = [GridLength.Star, new(0), new(0)];
        for (int i = 0; i < 3; i++)
        {
            panes.ColumnDefinitions[i].Width = (IsSplit && !down ? split : single)[i];
            panes.RowDefinitions[i].Height = (IsSplit && down ? split : single)[i];
        }
        if (!IsSplit) return;
        foreach (var control in new Control[] { line, grip, frames[1] })
        {
            int position = control == frames[1] ? 2 : 1;
            Grid.SetColumn(control, down ? 0 : position);
            Grid.SetRow(control, down ? position : 0);
        }
        grip.ResizeDirection = down ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        grip.Width = down ? double.NaN : 7;
        grip.Height = down ? 7 : double.NaN;
        grip.Margin = down ? new Thickness(0, -3) : new Thickness(-3, 0);
        grip.HorizontalAlignment = HorizontalAlignment.Stretch;
        grip.VerticalAlignment = VerticalAlignment.Stretch;
    }

    private void ShowPages()
    {
        if (tabs.SelectedItem is TabItem selected && !headings.Contains(selected))
        {
            if (visibleTabs[FocusPane] is { } previous && previous != selected && tabs.Items.Contains(previous))
                previousTab = previous;
            visibleTabs[FocusPane] = selected;
        }
        for (int i = 0; i < 2; i++)
        {
            if (visibleTabs[i] is not { } old || !tabs.Items.Contains(old) || PaneOf(old) != i)
                visibleTabs[i] = previousTab is { } last && tabs.Items.Contains(last) && PaneOf(last) == i
                    ? last : Documents.FirstOrDefault(t => PaneOf(t) == i);
            if (hosts.Length != 0 && hosts[i].Content != visibleTabs[i]?.Content)
            {
                hosts[i].Content = null;
                hosts[i].UpdateChild();
            }
        }
        for (int i = 0; i < hosts.Length; i++)
        {
            hosts[i].Content = visibleTabs[i]?.Content;
            frames[i].BorderThickness = new Thickness(0, IsSplit && FocusPane == i ? 2 : 0, 0, 0);
        }
    }

    internal void Activate(TabItem tab)
    {
        tabs.SelectedItem = tab;
        if (tab.Tag is Document d && d.Session != current) Select(d.Session);
    }

    /// Ctrl+Tab and Ctrl+PageDown go through all documents in list order (both panes), wrapping at the ends.
    internal void NextTab(int step)
    {
        var all = Documents.ToList();
        if (all.Count < 2) return;
        int index = tabs.SelectedItem is TabItem tab ? all.IndexOf(tab) : -1;
        Activate(all[((index < 0 ? 0 : index + step) % all.Count + all.Count) % all.Count]);
    }

    internal void SplitTab(TabItem tab, bool down)
    {
        if (Documents.Count() < 2) return;
        UiSettings.SaveSplit(down, UiSettings.SplitRatio);
        if (IsSplit && !second.Contains(tab) && Documents.Count(t => !second.Contains(t)) == 1)
            second.Clear();
        second.Add(tab);
        Regroup(tab);
    }

    internal void MoveTab(TabItem tab)
    {
        if (!second.Remove(tab)) second.Add(tab);
        Regroup(tab);
    }

    internal Task OpenFromLink(Session session, TableName table, string where)
    {
        var existing = Documents.FirstOrDefault(t => t.Tag is Document d && d.Session == session && d.Table == table);
        if (existing != null && PaneOf(existing) != FocusPane) MoveTab(existing);
        return OpenTable(session, table, where);
    }

    private void RemoveDocument(TabItem tab)
    {
        int pane = PaneOf(tab);
        var group = Documents.Where(t => PaneOf(t) == pane).ToList();
        int index = group.IndexOf(tab);
        if (index < 0) return;
        group.RemoveAt(index);
        if (previousTab == tab) previousTab = null;
        if (visibleTabs[pane] == tab)
            visibleTabs[pane] = group.Count == 0 ? null : group[Math.Min(index, group.Count - 1)];
        var next = tabs.SelectedItem == tab ? visibleTabs[pane] ?? visibleTabs[1 - pane] : tabs.SelectedItem as TabItem;
        arrangingTabs = true;
        tabs.Items.Remove(tab);
        second.Remove(tab);
        arrangingTabs = false;
        Regroup(next);
    }

    private void Regroup(TabItem? selected)
    {
        var all = Documents.OrderBy(PaneOf).ToArray();
        if (all.Length == second.Count) second.Clear();
        arrangingTabs = true;
        try
        {
            tabs.Items.Clear();
            headings.Clear();
            foreach (var group in all.GroupBy(PaneOf))
            {
                if (IsSplit)
                {
                    string Label() => UiSettings.SplitDown
                        ? group.Key == 0 ? Lang.T("Top") : Lang.T("Bottom")
                        : group.Key == 0 ? Lang.T("Left") : Lang.T("Right");
                    var title = new TextBlock { FontSize = 11 };
                    title.Bind(TextBlock.TextProperty, Lang.Live(() => Label().ToUpperInvariant()));
                    title.Res(TextBlock.ForegroundProperty, "Text.Secondary");
                    var heading = new TabItem { Header = title, IsEnabled = false, Focusable = false };
                    headings.Add(heading);
                    tabs.Items.Add(heading);
                }
                foreach (var item in group) tabs.Items.Add(item);
            }
            tabs.SelectedItem = selected;
        }
        finally { arrangingTabs = false; }
        LayoutPanes();
        ShowPages();
        if (selected != null) Activate(selected);
        UpdateChrome();
    }

    private void RegisterDocument(TabItem tab, int pane)
    {
        MenuItem ActionItem(string label, Action action)
        {
            var item = new MenuItem();
            item.Bind(MenuItem.HeaderProperty, Lang.Label(label));
            item.Click += (_, _) => action();
            return item;
        }
        var right = ActionItem("Split right", () => SplitTab(tab, false));
        var down = ActionItem("Split down", () => SplitTab(tab, true));
        var move = ActionItem("Move to other pane", () => MoveTab(tab));
        var menu = new ContextMenu { Items = { right, down, move, ActionItem("Close", () => CloseTab(tab)) } };
        menu.Opening += (_, _) =>
        {
            right.IsEnabled = down.IsEnabled = Documents.Count() > 1;
            move.IsEnabled = IsSplit;
        };
        tab.ContextMenu = menu;
        EnableTabDrag(tab);
        if (pane == 1 && IsSplit) second.Add(tab);
        if (IsSplit && !second.Contains(tab)) tabs.Items.Insert(tabs.Items.IndexOf(headings[1]), tab);
        else tabs.Items.Add(tab);
    }

    private void EnableTabDrag(TabItem tab)
    {
        Point? start = null;
        bool dragging = false;
        tab.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(tab).Properties.IsLeftButtonPressed ||
                e.Source is Visual v && (v is Button || v.FindAncestorOfType<Button>() != null)) return;
            start = e.GetPosition(this);
            e.Pointer.Capture(tab);
        }, RoutingStrategies.Tunnel, true);
        tab.PointerCaptureLost += (_, _) =>
        {
            start = null;
            dragging = false;
            if (panes != null) target.IsVisible = false;
        };
        tab.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (start is not { } origin || panes == null) return;
            var delta = e.GetPosition(this) - origin;
            if (!dragging && Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
            dragging = true;
            target.IsVisible = false;
            if (DropZoneAt(e.GetPosition(panes)) is not { } zone) return;
            double w = panes.Bounds.Width / 2, h = panes.Bounds.Height / 2;
            target.Margin = zone.Down ? zone.First ? new Thickness(0, 0, 0, h) : new Thickness(0, h, 0, 0)
                : zone.First ? new Thickness(0, 0, w, 0) : new Thickness(w, 0, 0, 0);
            target.IsVisible = true;
        }, RoutingStrategies.Tunnel, true);
        tab.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (start == null || panes == null) return;
            bool drop = dragging;
            e.Pointer.Capture(null);
            if (!drop) return;
            e.Handled = true;
            if (DropZoneAt(e.GetPosition(panes)) is { } zone) DropTab(tab, zone.Down, zone.First);
            else if (IsSplit)
            {
                foreach (var row in tabs.Items.OfType<TabItem>())
                {
                    if (!new Rect(row.Bounds.Size).Contains(e.GetPosition(row))) continue;
                    int destination = headings.Contains(row) ? headings.IndexOf(row) : PaneOf(row);
                    if (destination != PaneOf(tab)) MoveTab(tab);
                    break;
                }
            }
        }, RoutingStrategies.Tunnel, true);
    }

    /// The half of the document area nearest the pointer: left, right, top or bottom. While split, the halves
    /// follow the split, so a drop picks a pane and never turns the layout around.
    private (bool Down, bool First)? DropZoneAt(Point point)
    {
        if (panes == null || !new Rect(panes.Bounds.Size).Contains(point) || Documents.Count() < 2) return null;
        double dx = point.X / panes.Bounds.Width - .5, dy = point.Y / panes.Bounds.Height - .5;
        bool down = IsSplit ? UiSettings.SplitDown : Math.Abs(dy) > Math.Abs(dx);
        return (down, down ? dy < 0 : dx < 0);
    }

    /// A document dropped on a half of the document area: that half becomes its pane.
    internal void DropTab(TabItem tab, bool down, bool first)
    {
        if (Documents.Count() < 2) return;
        if (!IsSplit && !first) { SplitTab(tab, down); return; }
        UiSettings.SaveSplit(down, UiSettings.SplitRatio);
        if (!IsSplit)
        {
            // The dragged document takes the left or top pane; the others move to the second.
            foreach (var other in Documents) if (other != tab) second.Add(other);
            Regroup(tab);
        }
        else if (PaneOf(tab) != (first ? 0 : 1)) MoveTab(tab);
        else Regroup(tab);
    }
}
