using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;

namespace RowPeek;

/// What the history window hands back to the console: the chosen run, and whether to run it straight away.
internal sealed record HistoryChoice(QueryRecord Record, bool Run);

/// "Query history": every console run, newest first, filtered by text and connection; the selected SQL is shown in
/// full below the list. Insert (Enter, double-click) puts it into the console, Run (Ctrl+Enter) also runs it.
internal sealed class HistoryWindow : Window
{
    /// An entry of the connection filter; a null id stands for every connection.
    internal sealed record Scope(Guid? Id, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly QueryHistory history;
    private List<QueryRecord> all;
    internal readonly TextBox search = new() { VerticalAlignment = VerticalAlignment.Center };
    internal readonly ComboBox connection = new() { Width = 220, VerticalAlignment = VerticalAlignment.Center };
    internal readonly ListBox list = new() { BorderThickness = new Thickness(0) };
    internal readonly TextEditor preview = new()
    {
        IsReadOnly = true, ShowLineNumbers = false, WordWrap = true, FontSize = 13, FontFamily = DataPage.Mono, Padding = new Thickness(10, 8)
    };
    internal readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(10, 0, 10, 8) };
    internal readonly TextBlock count = new() { Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    internal readonly TextBlock empty = new() { Classes = { "caption" }, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    internal readonly Button insert = Dialogs.Action("Insert into console", false);
    internal readonly Button run = Dialogs.Action("Run", true);
    internal readonly Button close = Dialogs.Action("Close", false);
    internal readonly Button clear = Dialogs.Action("Clear history…", false);
    private bool everyConnection;

    public HistoryWindow(QueryHistory history, Profile? current)
    {
        this.history = history;
        all = history.Load();
        Title = Lang.T("Query history");
        Width = 920; Height = 600; MinWidth = 640; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontSize = 13;
        this.Res(BackgroundProperty, "Bg.Panel").Res(ForegroundProperty, "Text.Primary");
        // Dense rows, like the explorer tree, instead of the roomy default list items.
        Styles.Add(new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<ListBoxItem>(x))
        {
            Setters = { new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(10, 4)), new Avalonia.Styling.Setter(MinHeightProperty, 26.0) }
        });

        search.Watermark = Lang.T("Search queries");
        var bar = new DockPanel { Children = { count } };
        DockPanel.SetDock(count, Dock.Right);
        DockPanel.SetDock(connection, Dock.Left);
        connection.Margin = new Thickness(0, 0, 8, 0);
        bar.Children.Insert(0, connection);
        bar.Children.Add(search);
        var top = new Border { Classes = { "filterBar" }, Padding = new Thickness(12, 8), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar }
            .Res(Border.BackgroundProperty, "Bg.Panel").Res(Border.BorderBrushProperty, "Border.Divider");
        DockPanel.SetDock(top, Dock.Top);

        list.Res(ListBox.BackgroundProperty, "Bg.Editor");
        list.ItemTemplate = new FuncDataTemplate<QueryRecord>((r, _) => r == null ? new Panel() : Row(r, everyConnection));
        ConsolePage.UseSqlColors(preview);
        error.Res(TextBlock.ForegroundProperty, "Text.Error");
        var details = new DockPanel { Children = { error, preview } };
        DockPanel.SetDock(error, Dock.Bottom);
        details.Res(DockPanel.BackgroundProperty, "Bg.Editor");
        var body = new Grid { RowDefinitions = new RowDefinitions("*,1,180") };
        body.Children.Add(new Panel { Children = { list, empty } });
        var split = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, Height = 1 };
        split.Res(GridSplitter.BackgroundProperty, "Border.Divider");
        Grid.SetRow(split, 1); body.Children.Add(split);
        Grid.SetRow(details, 2); body.Children.Add(details);

        ToolTip.SetTip(insert, Lang.T("Adds the query to the end of the console and selects it (Enter)"));
        ToolTip.SetTip(run, Lang.T("Adds the query to the console and runs it (Ctrl+Enter)"));
        Content = new DockPanel { Children = { Dialogs.Footer(clear, close, insert, run), top, body } };

        // The filter: every connection seen in the history, the console's own first; it starts on the console's one.
        var scopes = new List<Scope> { new(null, Lang.T("All connections")) };
        if (current != null) scopes.Add(new(current.Id, current.Name));
        foreach (var r in Enumerable.Reverse(all))
            if (!scopes.Any(s => s.Id == r.ConnectionId)) scopes.Add(new(r.ConnectionId, r.Connection));
        connection.ItemsSource = scopes;
        connection.SelectedIndex = current != null ? 1 : 0;

        search.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Filter(); };
        connection.SelectionChanged += (_, _) => Filter();
        list.SelectionChanged += (_, _) => ShowSelected();
        list.DoubleTapped += (_, e) => { if (Chosen() != null) { e.Handled = true; Choose(false); } };
        insert.Click += (_, _) => Choose(false);
        run.Click += (_, _) => Choose(true);
        close.Click += (_, _) => Close(null);
        clear.Click += async (_, _) =>
        {
            if (!await Dialogs.Confirm(this, Lang.T("Clear history"), Lang.T("Remove all {0:N0} queries from the history of every connection?", all.Count),
                "Clear history", danger: true)) return;
            history.Clear();
            all = history.Load();
            Filter();
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(null); }
            else if (e.Key == Key.Enter && Chosen() != null)
            { e.Handled = true; Choose(e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta); }
            else if (e.Key == Key.Down && search.IsFocused && list.ItemCount > 0)
            { e.Handled = true; list.SelectedIndex = Math.Min(list.SelectedIndex + 1, list.ItemCount - 1); list.Focus(); }
        }, RoutingStrategies.Tunnel);
        Opened += (_, _) => search.Focus();
        Filter();
    }

    internal IReadOnlyList<QueryRecord> Shown => list.ItemsSource as IReadOnlyList<QueryRecord> ?? [];

    private QueryRecord? Chosen() => list.SelectedItem as QueryRecord;

    private void Choose(bool runIt)
    {
        if (Chosen() is { } r) Close(new HistoryChoice(r, runIt));
    }

    /// Newest first; every word of the search must appear in the SQL (case ignored).
    private void Filter()
    {
        var scope = connection.SelectedItem as Scope;
        everyConnection = scope?.Id == null;
        string[] words = (search.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var shown = Enumerable.Reverse(all)
            .Where(r => scope?.Id is not { } id || r.ConnectionId == id)
            .Where(r => words.All(w => r.Sql.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        list.ItemsSource = shown;
        list.SelectedIndex = shown.Count > 0 ? 0 : -1;
        count.Text = Lang.T("{0:N0} queries", shown.Count);
        empty.Text = all.Count == 0 ? Lang.T("No queries yet. SQL you run in a console appears here.")
            : Lang.T("No queries match the search.");
        empty.IsVisible = shown.Count == 0;
        clear.IsEnabled = all.Count > 0;
        ShowSelected();
    }

    private void ShowSelected()
    {
        var r = Chosen();
        preview.Text = r?.Sql ?? "";
        error.Text = r?.Error ?? "";
        error.IsVisible = r?.Error is { Length: > 0 };
        insert.IsEnabled = run.IsEnabled = r != null;
    }

    /// One run in one line: an outcome mark (only when it did not succeed), the SQL, then muted connection, database,
    /// duration, rows and time.
    private static Control Row(QueryRecord r, bool withConnection)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("14,*,Auto"), ColumnSpacing = 6 };
        if (r.Outcome != QueryOutcome.Succeeded)
        {
            var mark = new TextBlock { Text = r.Outcome == QueryOutcome.Failed ? "✕" : "■", VerticalAlignment = VerticalAlignment.Center }
                .Res(TextBlock.ForegroundProperty, r.Outcome == QueryOutcome.Failed ? "Text.Error" : "Text.Warning");
            ToolTip.SetTip(mark, r.Error ?? Lang.T(r.Outcome == QueryOutcome.Failed ? "Failed" : "Cancelled"));
            grid.Children.Add(mark);
        }
        // The same font and line height for the SQL and the details, so they share a baseline.
        var sql = new TextBlock { Text = LogOperation.OneLine(r.Sql, 300), FontFamily = DataPage.Mono, FontSize = 12, LineHeight = 18,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(sql, 1); grid.Children.Add(sql);
        var parts = new List<string>();
        if (withConnection) parts.Add(r.Connection);
        if (r.Database is { Length: > 0 } db) parts.Add(db);
        parts.Add(Duration(r.Milliseconds));
        if (r.Rows is { } rows && r.Outcome == QueryOutcome.Succeeded) parts.Add(Lang.T("{0:N0} rows", rows));
        parts.Add(When(r.At));
        var meta = new TextBlock { Text = string.Join(" · ", parts), FontFamily = DataPage.Mono, FontSize = 12, LineHeight = 18,
            VerticalAlignment = VerticalAlignment.Center }
            .Res(TextBlock.ForegroundProperty, "Text.Muted");
        ToolTip.SetTip(meta, r.At.LocalDateTime.ToString("F", CultureInfo.GetCultureInfo(Lang.Current)));
        Grid.SetColumn(meta, 2); grid.Children.Add(meta);
        return grid;
    }

    internal static string Duration(long ms) => ms >= 1000 ? Lang.T("{0:0.0} s", ms / 1000.0) : Lang.T("{0} ms", ms);

    /// Today's runs show the time only; older ones the day too, and the year when it is not this one.
    internal static string When(DateTimeOffset at)
    {
        var local = at.LocalDateTime;
        var culture = CultureInfo.GetCultureInfo(Lang.Current);
        if (local.Date == DateTime.Today) return local.ToString("HH:mm", culture);
        return local.ToString(local.Year == DateTime.Today.Year ? "d MMM HH:mm" : "d MMM yyyy HH:mm", culture);
    }
}
