using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Collections.ObjectModel;

namespace RowPeek;

/// Bottom "Log" tool window: operations on the left, the selected operation's statements on the right.
internal sealed class LogPanel : DockPanel
{
    private readonly OperationLog log;
    internal readonly ListBox operations = new() { Width = 260, Classes = { "log" } };
    internal readonly ListBox entries = new() { Classes = { "log" } };
    private readonly TextBlock empty = new() { Classes = { "caption" }, Margin = new Thickness(12, 8), IsHitTestVisible = false };
    internal readonly Button toggle = ButtonIcons.Tool("Show the log", ButtonIcons.ChevronUp);
    internal readonly Button clear = ButtonIcons.Tool("Clear finished operations", ButtonIcons.Delete);
    internal readonly Button stop = ButtonIcons.Tool("Stop the operation", ButtonIcons.Stop);
    private readonly TextBlock headline = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(10, 0),
        TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Grid body = new() { ColumnDefinitions = new ColumnDefinitions("Auto,1,*") };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private int seenLog = -1;
    private ObservableCollection<LogEntry> rows = [];
    private LogOperation? shownOp;
    private long shownSeq;
    private int shownResets = -1;

    public bool IsOpen => body.IsVisible;
    public event Action<bool>? OpenChanged;

    public LogPanel(OperationLog log)
    {
        this.log = log;
        var title = new TextBlock { Classes = { "paneTitle" }, VerticalAlignment = VerticalAlignment.Center };
        title.Bind(TextBlock.TextProperty, Lang.Label("Log"));
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Children = { stop, clear, toggle } };
        DockPanel.SetDock(tools, Dock.Right);
        DockPanel.SetDock(title, Dock.Left);
        // As tall as the explorer header and the page toolbars; a long headline trims before the tools.
        var header = new Border { Height = 34, Padding = new Thickness(12, 0, 6, 0), BorderThickness = new Thickness(0, 1, 0, 1),
            Child = new DockPanel { Children = { tools, title, headline } } }
            .Res(Border.BackgroundProperty, "Bg.Panel").Res(Border.BorderBrushProperty, "Border.Divider");
        DockPanel.SetDock(header, Dock.Top);
        Children.Add(header);

        operations.ItemTemplate = new FuncDataTemplate<LogOperation>((op, _) => op == null ? new Panel() : OperationRow(op));
        entries.ItemTemplate = new FuncDataTemplate<LogEntry>((e, _) => e == null ? new Panel() : EntryRow(e));
        foreach (var list in new[] { operations, entries }) list.Res(ListBox.BackgroundProperty, "Bg.Editor");
        body.Children.Add(operations);
        var split = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Width = 1 };
        split.Res(GridSplitter.BackgroundProperty, "Border.Divider");
        Grid.SetColumn(split, 1); body.Children.Add(split);
        Grid.SetColumn(entries, 2); body.Children.Add(entries);
        empty.Bind(TextBlock.TextProperty, Lang.Label("No operations yet. Queries, saves, imports and exports appear here."));
        Grid.SetColumnSpan(empty, 3); body.Children.Add(empty);
        Children.Add(body);
        entries.ItemsSource = rows;
        body.IsVisible = UiSettings.LogOpen;
        UpdateToggle();

        toggle.Click += (_, _) => SetOpen(!IsOpen);
        clear.Click += (_, _) => { log.ClearFinished(); Refresh(); };
        stop.Click += (_, _) => (operations.SelectedItem as LogOperation)?.Stop?.Invoke();
        operations.SelectionChanged += (_, _) => Refresh();
        log.Started += op => Dispatcher.UIThread.Post(() => Open(op));
        timer.Tick += (_, _) => Refresh();
        AttachedToVisualTree += (_, _) => timer.Start();
        DetachedFromVisualTree += (_, _) => timer.Stop();
        Refresh();
    }

    public void Open(LogOperation? select)
    {
        SetOpen(true);
        Refresh();
        if (select != null) operations.SelectedItem = select;
        Refresh();
    }

    private void SetOpen(bool open)
    {
        if (open == IsOpen) return;
        body.IsVisible = open;
        UpdateToggle();
        OpenChanged?.Invoke(open);
    }

    /// The toggle shows what a click does: a chevron down hides the open log, a chevron up shows it.
    private void UpdateToggle()
    {
        ButtonIcons.Set(toggle, IsOpen ? ButtonIcons.ChevronDown : ButtonIcons.ChevronUp);
        toggle.Bind(ToolTip.TipProperty, Lang.Label(IsOpen ? "Hide the log" : "Show the log"));
    }

    /// Rebuilds lists only when the model's version changed.
    public void Refresh()
    {
        // Rebuild the operation list when operations are added/removed or any of them changes state (icon colour).
        int stamp = HashCode.Combine(log.Version, log.Operations.Sum(o => (int)o.State));
        if (seenLog != stamp)
        {
            seenLog = stamp;
            var selected = operations.SelectedItem;
            var list = log.Operations.Reverse().ToList();
            operations.ItemsSource = list;
            operations.SelectedItem = selected is LogOperation s && list.Contains(s) ? s : list.FirstOrDefault();
        }
        var op = operations.SelectedItem as LogOperation;
        if (op != shownOp || op != null && op.Resets != shownResets) Rebuild(op);
        else if (op != null && op.LastSeq > shownSeq) Append(op.EntriesAfter(shownSeq));
        bool none = log.Operations.Count == 0;
        empty.IsVisible = none;
        operations.IsVisible = entries.IsVisible = !none;
        stop.IsEnabled = op is { State: OperationState.Running, Stop: not null };
        clear.IsEnabled = log.Operations.Any(o => o.State != OperationState.Running);
        headline.Text = op == null ? "" : $"{op.Title} · {op.Summary ?? StateText(op.State)}";
        headline.Res(TextBlock.ForegroundProperty, Tone(op?.State));
    }

    /// One collection reset (not thousands of Add events) when the operation changes or old entries were dropped.
    private void Rebuild(LogOperation? op)
    {
        shownOp = op;
        shownResets = op?.Resets ?? -1;
        var list = new List<LogEntry>();
        if (op is { Trimmed: > 0 })
            list.Add(new LogEntry(op.Started, LogKind.Info, Lang.T("… {0:N0} earlier entries are not shown", op.Trimmed)));
        var stored = op?.Entries() ?? [];
        list.AddRange(stored);
        shownSeq = stored.Length > 0 ? stored[^1].Seq : 0;
        rows = new ObservableCollection<LogEntry>(list);
        entries.ItemsSource = rows;
        if (rows.Count > 0 && op?.State == OperationState.Running) ScrollToEnd();
    }

    private void Append(LogEntry[] fresh)
    {
        if (fresh.Length == 0) return;
        bool follow = AtBottom();
        foreach (var e in fresh) rows.Add(e);
        shownSeq = fresh[^1].Seq;
        if (follow) ScrollToEnd();
    }

    /// Scrolls once the new rows are measured; a ScrollIntoView before layout does nothing.
    private void ScrollToEnd() => Dispatcher.UIThread.Post(() =>
    {
        if (rows.Count > 0) entries.ScrollIntoView(rows[^1]);
    }, DispatcherPriority.Loaded);

    /// True when the entry list shows its last row (or cannot scroll at all).
    internal bool AtBottom()
    {
        var viewer = entries.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        return viewer == null || viewer.Offset.Y + viewer.Viewport.Height >= viewer.Extent.Height - 4;
    }

    private static string StateText(OperationState state) => state switch
    {
        OperationState.Running => Lang.T("Running…"),
        OperationState.Succeeded => Lang.T("Done"),
        OperationState.Failed => Lang.T("Failed"),
        _ => Lang.T("Cancelled")
    };

    private static string Tone(OperationState? state) => state switch
    {
        OperationState.Succeeded => "Text.Success",
        OperationState.Failed => "Text.Error",
        OperationState.Cancelled => "Text.Warning",
        _ => "Text.Secondary"
    };

    private static Control OperationRow(LogOperation op)
    {
        string glyph = op.State switch
        {
            OperationState.Running => "●", OperationState.Succeeded => "✓", OperationState.Failed => "✕", _ => "■"
        };
        var mark = new TextBlock { Text = glyph, Width = 14, VerticalAlignment = VerticalAlignment.Center }
            .Res(TextBlock.ForegroundProperty, Tone(op.State));
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines!.Add(new Run(op.Title));
        text.Inlines.Add(new Run($"  {op.Started:HH:mm:ss} · {op.Connection}") { FontSize = 11 }.Res(TextElement.ForegroundProperty, "Text.Muted"));
        ToolTip.SetTip(text, op.Title);
        // A grid, not a stack panel: the title gets the row's width and is trimmed instead of running under the list's edge.
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 4, Children = { mark, text } };
        Grid.SetColumn(text, 1);
        return row;
    }

    private static Control EntryRow(LogEntry e)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
        var time = new TextBlock { Text = e.Time.ToString("HH:mm:ss.fff"), FontFamily = DataPage.Mono, FontSize = 12 }
            .Res(TextBlock.ForegroundProperty, "Text.Muted");
        var text = new TextBlock { Text = (e.Line is { } line ? Lang.T("line {0}: ", line) : "") + e.Text, FontFamily = DataPage.Mono, FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis };
        text.Res(TextBlock.ForegroundProperty, e.Kind switch
        {
            LogKind.Error => "Text.Error", LogKind.Warning => "Text.Warning", LogKind.Success => "Text.Success",
            LogKind.Info => "Text.Secondary", _ => "Text.Primary"
        });
        ToolTip.SetTip(text, e.Text);
        var parts = new List<string>();
        if (e.Rows is { } rows) parts.Add(Lang.T("{0:N0} rows", rows));
        if (e.Duration is { } d) parts.Add(d.TotalSeconds >= 1 ? $"{d.TotalSeconds:0.0} s" : $"{d.TotalMilliseconds:0} ms");
        var meta = new TextBlock { Text = string.Join(" · ", parts), FontSize = 12 }.Res(TextBlock.ForegroundProperty, "Text.Muted");
        grid.Children.Add(time);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Grid.SetColumn(meta, 2); grid.Children.Add(meta);
        return grid;
    }
}
