using Avalonia.VisualTree;
using System.Data.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

internal sealed class DataPage : DockPanel
{
    private readonly ResultGrid grid = new();
    private readonly TextBox where = new() { Watermark = "id > 10", FontFamily = new FontFamily("Consolas, monospace") };
    private readonly TextBox orderBy = new() { Watermark = "id DESC", FontFamily = new FontFamily("Consolas, monospace") };
    private readonly Button save = ActionButton("Save changes", ButtonIcons.Save, true);
    private readonly Button undo = ActionButton("Discard", ButtonIcons.Reset, true);
    private readonly Button back = new() { Content = "‹" }, next = new() { Content = "›" };
    private readonly TextBlock count = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock state = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock empty = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Profile profile;
    private readonly DbConnection db;
    private readonly TableName table;
    private readonly Func<Func<CancellationToken, Task>, Task> work;
    private List<TableCell[]> rows = [];
    private string[] columns = [];
    private string[]? keys;
    private int[] keyIndices = [];
    private string filter = "";
    private string? sort;
    private bool desc;
    private int offset;
    private TableCell? editing;
    private string? beforeEdit;
    public bool HasChanges => rows.Any(row => row.Any(c => c.Dirty));
    private string Target => $"{profile.Quote(table.Schema)}.{profile.Quote(table.Table)}";

    private static Button ActionButton(string key, string icon, bool iconOnly = false)
    {
        var button = new Button();
        if (iconOnly)
        {
            button.Content = "";
            button.Classes.Add("iconToolbar");
            button.Bind(ToolTip.TipProperty, Lang.Label(key));
        }
        else button[!Button.ContentProperty] = Lang.Label(key);
        ButtonIcons.Set(button, icon);
        return button;
    }

    public DataPage(Profile profile, DbConnection db, TableName table, Func<Func<CancellationToken, Task>, Task> work)
    {
        this.profile = profile;
        this.db = db;
        this.table = table;
        this.work = work;
        Margin = new Thickness(6, 2, 6, 4);
        void ApplyDensity()
        {
            grid.ApplyDensity();
            where.FontSize = UiSettings.Compact ? 12 : 13;
            orderBy.FontSize = UiSettings.Compact ? 12 : 13;
        }
        ApplyDensity();
        UiSettings.Changed += ApplyDensity;
        DetachedFromVisualTree += (_, _) => UiSettings.Changed -= ApplyDensity;
        var apply = ActionButton("Apply", ButtonIcons.Filter, true);
        var refresh = ActionButton("Refresh", ButtonIcons.Refresh, true);
        var head = new DockPanel { Margin = new Thickness(8, 6, 8, 4) };
        var tableTitle = new TextBlock
        {
            Text = $"{table.Schema}.{table.Table}",
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#D9E3EC"),
            VerticalAlignment = VerticalAlignment.Center
        };
        SetDock(state, Dock.Right);
        state.Classes.Add("caption");
        head.Children.Add(state);
        head.Children.Add(tableTitle);
        SetDock(head, Dock.Top); Children.Add(head);
        var filterBar = new DockPanel { Margin = new Thickness(6, 2, 6, 0) };
        var label = new TextBlock { Text = "WHERE", Foreground = Brush.Parse("#9FC9F2"), FontWeight = FontWeight.SemiBold,
            FontSize = 11, Margin = new Thickness(6, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        SetDock(label, Dock.Left); filterBar.Children.Add(label);
        filterBar.Children.Add(where);
        var wherePanel = new Border
        {
            Margin = new Thickness(8, 2, 8, 0),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush.Parse("#4A4F57"),
            Background = Brush.Parse("#31353A"),
            CornerRadius = new CornerRadius(3),
            Child = filterBar
        };
        SetDock(wherePanel, Dock.Top); Children.Add(wherePanel);
        var orderBar = new DockPanel { Margin = new Thickness(6, 2, 6, 0) };
        var orderLabel = new TextBlock { Text = "ORDER BY", Foreground = Brush.Parse("#9FC9F2"), FontWeight = FontWeight.SemiBold,
            FontSize = 11, Margin = new Thickness(6, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        SetDock(orderLabel, Dock.Left); orderBar.Children.Add(orderLabel);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Children = { save, undo, refresh, apply }
        };
        SetDock(actions, Dock.Right); actions.Margin = new Thickness(6, 0, 0, 0); orderBar.Children.Add(actions);
        orderBar.Children.Add(orderBy);
        var orderPanel = new Border
        {
            Margin = new Thickness(8, 1, 8, 2),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush.Parse("#4A4F57"),
            Background = Brush.Parse("#31353A"),
            CornerRadius = new CornerRadius(3),
            Child = orderBar
        };
        SetDock(orderPanel, Dock.Top); Children.Add(orderPanel);
        var paging = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, Margin = new Thickness(8,3,8,5),
            Children = { back, count, next } };
        SetDock(paging, Dock.Bottom); Children.Add(paging);
        Children.Add(new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = new Grid { Children = { grid, empty } } });
        back.Bind(ToolTip.TipProperty, Lang.Label("Previous page"));
        next.Bind(ToolTip.TipProperty, Lang.Label("Next page"));

        async Task Apply()
        {
            await work(async t =>
            {
                var (sortBy, descending) = ParseOrder(orderBy.Text);
                await ReadPage(0, where.Text?.Trim() ?? "", sortBy, descending, t);
            });
        }
        apply.Click += async (_, _) => await Apply();
        where.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Apply(); } };
        orderBy.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Apply(); } };
        refresh.Click += async (_, _) => await work(t => Load(offset, t));
        back.Click += async (_, _) => await work(t => Load(Math.Max(0, offset - 100), t));
        next.Click += async (_, _) => await work(t => Load(checked(offset + 100), t));
        save.Click += async (_, _) => await work(Save);
        undo.Click += (_, _) => { grid.CancelEdit(); foreach (var cell in rows.SelectMany(r => r)) if (cell.Dirty) cell.Undo(); };
        grid.BeginningEdit += (_, e) =>
        {
            var row = (TableCell[])e.Row.DataContext!;
            int i = grid.Columns.IndexOf(e.Column);
            if (!Editable(row, i)) { e.Cancel = true; return; }
            editing = row[i]; beforeEdit = editing.Value;
        };
        grid.CellEditEnded += (_, e) =>
        {
            if (e.EditAction == DataGridEditAction.Cancel) editing?.Set(beforeEdit);
            editing = null;
        };
        var setNull = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Set NULL") };
        var setEmpty = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Set empty string") };
        void SetSelected(string? v)
        {
            if (grid.SelectedItem is TableCell[] row && grid.CurrentColumn is { } col && Editable(row, grid.Columns.IndexOf(col)))
                row[grid.Columns.IndexOf(col)].Set(v);
        }
        setNull.Click += (_, _) => SetSelected(null);
        setEmpty.Click += (_, _) => SetSelected("");
        grid.ContextMenu = new ContextMenu { Items = { setNull, setEmpty } };
        grid.ContextRequested += (_, e) =>
        {
            if (e.Source is Visual source && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<DataGridCell>(source, true) is { } cell
                && cell.DataContext is TableCell[] row && cell.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Tag is int i)
            { grid.SelectedItem = row; grid.CurrentColumn = grid.Columns[i]; }
            bool enabled = grid.SelectedItem is TableCell[] selected && grid.CurrentColumn is { } c && Editable(selected, grid.Columns.IndexOf(c));
            setNull.IsEnabled = setEmpty.IsEnabled = enabled;
        };
    }

    private bool Editable(TableCell[] row, int index) => index >= 0 && keyIndices.Length > 0 && !keyIndices.Contains(index)
        && keyIndices.All(k => row[k].Original != DBNull.Value) && row[index].Original is not byte[];

    private void UpdateState()
    {
        int dirty = rows.Sum(r => r.Count(c => c.Dirty));
        save.IsEnabled = undo.IsEnabled = dirty != 0;
        state.Bind(TextBlock.TextProperty, Lang.Live(() => dirty > 0 ? Lang.T("Unsaved cells: {0}", dirty) :
            Lang.T(keyIndices.Length == 0 ? "Read-only · no primary key" : "Double-click a cell to edit")));
    }

    public Task Load(int start, CancellationToken token) => ReadPage(start, filter, sort, desc, token);

    private async Task ReadPage(int start, string predicate, string? sortBy, bool descending, CancellationToken token)
    {
        if (HasChanges) throw new InvalidOperationException(Lang.T("Save or discard your changes first."));
        keys ??= await TableSql.Keys(db, profile, table, token);
        using var cmd = db.CreateCommand();
        string condition = TableSql.Predicate(cmd, profile, predicate, columns);
        var order = new List<string>();
        if (sortBy != null) order.Add(profile.Quote(sortBy) + (descending ? " DESC" : " ASC"));
        order.AddRange(keys.Where(k => k != sortBy).Select(profile.Quote));
        cmd.CommandText = $"SELECT * FROM {Target}" + (condition.Length == 0 ? "" : " WHERE (" + condition + ")")
            + (order.Count == 0 ? "" : " ORDER BY " + string.Join(", ", order)) + $" LIMIT 101 OFFSET {start}";
        using var reader = await cmd.ExecuteReaderAsync(token);
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var page = new List<TableCell[]>();
        while (page.Count < 100 && await reader.ReadAsync(token))
            page.Add(Enumerable.Range(0, names.Length).Select(i => new TableCell(reader.GetValue(i), UpdateState)).ToArray());
        bool more = page.Count == 100 && await reader.ReadAsync(token);
        columns = names; rows = page; filter = predicate; sort = sortBy; desc = descending; offset = start;
        var orderText = sortBy == null ? "" : $"{sortBy} {(descending ? "DESC" : "ASC")}";
        if (orderBy.Text != orderText) orderBy.Text = orderText;
        keyIndices = keys.Select(k => Array.IndexOf(columns,k)).ToArray();
        if (keyIndices.Contains(-1)) keyIndices = [];
        grid.IsReadOnly = keyIndices.Length == 0;
        grid.Columns.Clear();
        for (int i = 0; i < names.Length; i++) AddColumn(i);
        grid.ItemsSource = rows;
        empty.IsVisible = page.Count == 0;
        empty.Bind(TextBlock.TextProperty, Lang.Label(condition.Length == 0 ? "This page contains no rows." : "No rows match this filter."));
        count.Bind(TextBlock.TextProperty, Lang.Live(() => page.Count == 0 ? Lang.T("0 rows") : $"{start + 1}–{start + page.Count}"));
        back.IsEnabled = start > 0; next.IsEnabled = more;
        UpdateState();
    }

    private void AddColumn(int index)
    {
        var name = columns[index];
        var marker = sort == name ? (desc ? "▾" : "▴") : "·";
        var header = new Button
        {
            Classes = { "columnHeader" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = marker, Foreground = Brush.Parse("#8FC7F8"), FontSize = 10, VerticalAlignment = VerticalAlignment.Center }
                }
            },
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        header.Bind(ToolTip.TipProperty, Lang.Label("Sort by column"));
        header.Click += async (_, _) => await work(t => ReadPage(0, filter, name, sort == name && !desc, t));
        grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = header, MinWidth = 86, IsReadOnly = keyIndices.Length == 0 || keyIndices.Contains(index),
            CellTemplate = new FuncDataTemplate<TableCell[]>((row, _) =>
            {
                var cell = row[index];
                var text = new TextBlock
                {
                    Tag = index, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center,
                    [!TextBlock.TextProperty] = new Binding(nameof(TableCell.Display)) { Source = cell },
                    [!TextBlock.ForegroundProperty] = new Binding(nameof(TableCell.Dirty)) { Source = cell,
                        Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, IBrush>(dirty => dirty ? Brush.Parse("#F2C98C") : Brush.Parse("#DEE1E6")) },
                    [!TextBlock.FontWeightProperty] = new Binding(nameof(TableCell.IsNull)) { Source = cell,
                        Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, FontWeight>(isNull => isNull ? FontWeight.SemiBold : FontWeight.Normal) }
                };
                var marker = new Border
                {
                    Width = 6, Height = 6, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
                    [!Border.OpacityProperty] = new Binding(nameof(TableCell.Dirty)) { Source = cell,
                        Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, double>(dirty => dirty ? 1 : 0) },
                    Background = Brush.Parse("#F2C98C")
                };
                var container = new Border
                {
                    CornerRadius = new CornerRadius(5), Padding = new Thickness(4, 1),
                    [!Border.BackgroundProperty] = new Binding(nameof(TableCell.IsNull)) { Source = cell,
                        Converter = new Avalonia.Data.Converters.FuncValueConverter<bool, IBrush>(isNull => isNull ? Brush.Parse("#5B4964") : Brushes.Transparent) },
                    Child = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
                        Children = { marker, text }
                    }
                };
                return container;
            }),
            CellEditingTemplate = new FuncDataTemplate<TableCell[]>((row, _) =>
            {
                var box = new TextBox { Text = row[index].Text, Padding = new Thickness(6,1) };
                box.TextChanging += (_, _) => row[index].Set(box.Text ?? "");
                box.AttachedToVisualTree += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); });
                return box;
            })
        });
    }

    private (string? SortBy, bool Descending) ParseOrder(string? input)
    {
        string text = (input ?? "").Trim();
        if (text.Length == 0) return (null, false);
        var parts = text.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2)
            throw new FormatException(Lang.T("Use ORDER BY format: column [ASC|DESC]."));
        var requested = parts[0];
        var col = columns.FirstOrDefault(c => c == requested)
            ?? columns.FirstOrDefault(c => c.Equals(requested, StringComparison.OrdinalIgnoreCase));
        if (col == null) throw new FormatException(Lang.T("Unknown ORDER BY column: {0}", requested));
        bool descending = false;
        if (parts.Length == 2)
        {
            if (parts[1].Equals("DESC", StringComparison.OrdinalIgnoreCase)) descending = true;
            else if (!parts[1].Equals("ASC", StringComparison.OrdinalIgnoreCase))
                throw new FormatException(Lang.T("Use ORDER BY format: column [ASC|DESC]."));
        }
        return (col, descending);
    }

    private async Task Save(CancellationToken token)
    {
        grid.CommitEdit();
        if (!HasChanges) return;
        using var transaction = await db.BeginTransactionAsync(token);
        foreach (var row in rows.Where(r => r.Any(c => c.Dirty)))
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            var assignments = new List<string>();
            var conditions = new List<string>();
            foreach (int index in Enumerable.Range(0, row.Length).Where(i => row[i].Dirty || keyIndices.Contains(i)))
            {
                var cell = row[index];
                string column = profile.Quote(columns[index]);
                conditions.Add(cell.Original == DBNull.Value ? column + " IS NULL" :
                    column + " = " + TableSql.Parameter(cmd, cell.Original).ParameterName);
                if (cell.Dirty)
                {
                    object value = (object?)cell.Value ?? DBNull.Value;
                    if (value is string text && cell.Original is bool) value = bool.Parse(text);
                    assignments.Add(column + " = " + TableSql.Parameter(cmd, value).ParameterName);
                }
            }
            cmd.CommandText = $"UPDATE {Target} SET {string.Join(", ", assignments)} WHERE {string.Join(" AND ", conditions)}";
            if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException(Lang.T("A row changed in the database. No changes were saved."));
        }
        await transaction.CommitAsync(token);
        foreach (var cell in rows.SelectMany(r => r).Where(c => c.Dirty)) cell.Accept();
        UpdateState();
        await Load(offset, token);
    }
}
