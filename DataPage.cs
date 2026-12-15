using System.Collections.ObjectModel;
using System.Data.Common;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

namespace RowPeek;

/// Table editor in the DataGrip layout: icon toolbar, one WHERE | ORDER BY row, numbered grid.
internal sealed partial class DataPage : DockPanel
{
    internal static readonly FontFamily Mono = new("JetBrains Mono, Consolas, Cascadia Mono, Menlo, DejaVu Sans Mono, monospace");

    private readonly ResultGrid grid = new();
    internal readonly ValuePanel value = new();
    internal readonly RowForm form = new();
    internal readonly ToggleButton showForm = new() { Content = "", Classes = { "tool", "valuePanel" } };
    private RowFormColumn[] formColumns = [];
    internal readonly ToggleButton showValue = ValuePanel.Toggle();
    internal readonly TextBox where = FilterBox();
    internal readonly TextBox orderBy = FilterBox();
    internal readonly FilterBuilderBar builder;
    internal readonly Button save = ButtonIcons.Tool("Submit changes (Ctrl+S)", ButtonIcons.Save);
    internal readonly Button undo = ButtonIcons.Tool("Revert changes", ButtonIcons.Reset);
    internal readonly Button addRow = ButtonIcons.Tool("Add row", ButtonIcons.New);
    internal readonly Button removeRow = ButtonIcons.Tool("Delete rows", ButtonIcons.Minus);
    internal readonly Button refresh = ButtonIcons.Tool("Refresh", ButtonIcons.Refresh);
    private readonly Button back = ButtonIcons.Tool("Previous page", ButtonIcons.Previous);
    private readonly Button next = ButtonIcons.Tool("Next page", ButtonIcons.Next);
    internal readonly TextBlock count = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0), FontSize = 12, Classes = { "caption" } };
    internal readonly TextBlock state = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock empty = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Classes = { "caption" }, IsHitTestVisible = false };
    private readonly Profile profile;
    private readonly DbConnection db;
    private readonly TableName table;
    private readonly Func<Func<CancellationToken, Task>, Task> work;
    private readonly Func<Func<LogOperation?, CancellationToken, Task>, Task> saveWork;
    private ObservableCollection<TableRow> rows = [];
    private string[] columns = [];
    private Type[] types = [];
    private string[] sqlTypes = [];
    private Func<object, string>[] formats = [];
    private string[]? keys;
    private IReadOnlyList<ForeignLink> links = [];
    private readonly Func<TableName, string, Task>? openRows;
    private long? total;
    private (string Text, string Tone)? notice;
    private bool transactional = true;
    private int[] keyIndices = [];
    private string filter = "";
    private string? sort;
    private bool desc;
    private int offset;
    private int pageSize = UiSettings.PageSize;
    private TableStructure? duplicateStructure;
    private TableCell? editing;
    private string? beforeEdit;
    private bool beforeAssigned;
    public bool HasChanges => Structure?.HasChanges == true || form.HasDraft || rows.Any(row => row.Changed);
    public TableName Table => table;
    private string Target => $"{profile.Quote(table.Schema)}.{profile.Quote(table.Table)}";
    private string[]? aliases;
    private Func<int, CancellationToken, Task>? reload;
    internal TableName TargetTable => table;

    internal void ShowResult(ResultSet set, EditableSource source, Func<int, CancellationToken, Task> refresh)
    {
        reload = refresh;
        aliases = set.Names;
        columns = source.Columns;
        keyIndices = source.Keys;
        transactional = source.Transactional;
        types = set.Types;
        sqlTypes = set.SqlTypes;
        formats = set.Formats;
        rows = new(set.Values.Select(values => new TableRow(values.Select((v, i) =>
            new TableCell(v ?? DBNull.Value, UpdateState, false, formats[i])).ToArray(), false)));
        grid.IsReadOnly = false;
        for (int i = 0; i < columns.Length; i++) AddColumn(i);
        grid.ItemsSource = rows;
        empty.IsVisible = false;
        UpdateState();
    }

    private bool Writable => keyIndices.Length > 0 && !locked;
    private bool locked;
    private readonly Button importCsv = ButtonIcons.Tool("Import CSV…", ButtonIcons.Submit);

    internal Task RefreshAfterImport(CancellationToken token) => HasChanges ? Task.CompletedTask : Load(offset, token);

    /// The connection or database is read-only in RowPeek: rows can be read, filtered and copied, not changed.
    internal bool IsView
    {
        get;
        init { field = value; structureView.IsVisible = !value; }
    }

    internal bool Locked
    {
        get => locked;
        set
        {
            value |= IsView;
            if (locked == value) return;
            locked = value;
            Structure?.SetLocked(value);
            importCsv.IsEnabled = !locked;
            importCsv.Bind(ToolTip.TipProperty, Lang.Label(locked ? "Read-only" : "Import CSV…"));
            grid.IsReadOnly = !Writable;
            ShowForm(refresh: true);
            UpdateState();
        }
    }

    private static TextBox FilterBox() => new()
    {
        FontFamily = Mono, Classes = { "inline" }, VerticalContentAlignment = VerticalAlignment.Center
    };

    public DataPage(Profile profile, DbConnection db, TableName table, Func<Func<CancellationToken, Task>, Task> work,
        Action? openConsole = null, Func<TableName, string, Task>? openRows = null,
        Func<Func<LogOperation?, CancellationToken, Task>, Task>? saveWork = null,
        Func<string, Func<LogOperation, DbConnection, CancellationToken, Task>, Task>? runJob = null, Func<Task>? import = null, bool resultOnly = false)
    {
        // Without a session behind the page, an export runs on the page's own connection.
        this.runJob = runJob ?? ((title, job) => work(token => job(new LogOperation(title, profile.Name), db, token)));
        this.profile = profile;
        this.openRows = openRows;
        this.db = db;
        this.table = table;
        if (!resultOnly) InitializeLayout();
        this.work = work;
        this.saveWork = saveWork ?? (job => work(token => job(null, token)));
        ConfirmChanges = (summary, sql) => TopLevel.GetTopLevel(this) is Window owner
            ? SqlPreviewDialog.Show(owner, Lang.T("Review changes"), summary, sql, danger: profile.EffectiveSafety != SafeMode.Off,
                warning: profile.EffectiveSafety == SafeMode.Off ? null : SafeModeGate.Banner(profile, table.Schema),
                enterConfirms: profile.EffectiveSafety == SafeMode.Off) : Task.FromResult(false);
        void ApplyDensity()
        {
            grid.ApplyDensity();
            ShowForm(refresh: true);
            where.FontSize = orderBy.FontSize = UiSettings.Compact ? 12 : 13;
        }
        AttachedToVisualTree += (_, _) => { UiSettings.Changed += ApplyDensity; ApplyDensity(); };
        DetachedFromVisualTree += (_, _) => UiSettings.Changed -= ApplyDensity;

        // Toolbar
        var exportCsv = new Button { Classes = { "tool", "text" } };
        exportCsv.Bind(ContentControl.ContentProperty, Lang.Label("Export"));
        exportCsv.Bind(ToolTip.TipProperty, Lang.Label("Export"));
        ButtonIcons.Set(exportCsv, ButtonIcons.Export);
        // Left: what is shown (table, position, total). Right: what can be done with the data.
        var title = new TextBlock
        {
            Text = table.Table, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 10, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260
        };
        ToolTip.SetTip(title, $"{table.Schema}.{table.Table}");
        var sizeSelector = new ComboBox { ItemsSource = new[] { 100, 300, 1000 }, SelectedItem = pageSize, Classes = { "toolbarCombo" } };
        sizeSelector.Bind(ToolTip.TipProperty, Lang.Label("Rows per page"));
        sizeSelector.SelectionChanged += async (_, _) =>
        {
            if (sizeSelector.SelectedItem is not int size || size == pageSize) return;
            sizeSelector.IsEnabled = false;
            try { await work(t => ChangePageSize(size, t)); }
            finally { sizeSelector.SelectedItem = pageSize; sizeSelector.IsEnabled = true; }
        };
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
            Children = { ButtonIcons.Themed(ButtonIcons.Table, "Icon.Table", 14), title, back, count, next, sizeSelector, refresh }
        };
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
            Children = { state, addRow, removeRow, ButtonIcons.Separator(), undo, save, ButtonIcons.Separator() }
        };
        Button? sql = null;
        if (openConsole != null)
        {
            sql = new Button { Content = "SQL", Classes = { "tool", "text" } };
            sql.Bind(ToolTip.TipProperty, Lang.Label("Open SQL console for this table"));
            sql.Click += (_, _) => openConsole();
            right.Children.Add(sql);
        }
        right.Children.Add(columnsButton);
        right.Children.Add(exportCsv);
        if (import != null)
        {
            importCsv.Click += async (_, _) => { if (!Locked) await import(); };
            right.Children.Add(importCsv);
        }
        right.Children.Add(showValue);
        ButtonIcons.Set(showForm, "M3,5 H6 M9,5 H21 M3,12 H6 M9,12 H21 M3,19 H6 M9,19 H21");
        showForm.Bind(ToolTip.TipProperty, Lang.Label("Row form"));
        right.Children.Add(showForm);
        // Narrow: button labels go first, then the SQL and CSV import shortcuts (both also in the explorer menu) and the page size, then the title is trimmed.
        var toolbar = new Border { Classes = { "toolbar" } };
        SetDock(toolbar, Dock.Top);
        if (resultOnly)
        {
            left.Children.Clear();
            title.Bind(TextBlock.TextProperty, Lang.Live(() => Lang.T("Editable: {0}", $"{table.Schema}.{table.Table}")));
            title.Res(TextBlock.ForegroundProperty, "Text.Secondary");
            ToolTip.SetTip(title, Lang.T("Cells change rows of this table by its primary key."));
            left.Children.Add(title);
            right.Children.Clear();
            right.Children.Add(state);
            right.Children.Add(undo);
            right.Children.Add(save);
            right.Children.Add(showValue);
        }
        toolbar.Child = resultOnly ? new ToolbarRow(left, right, title) : new ToolbarRow(left, right, title, [.. new Control?[] { sql, import != null ? importCsv : null, sizeSelector }.OfType<Control>()]);
        Children.Add(toolbar);

        // WHERE | ORDER BY
        Control Prefixed(string label, string icon, TextBox box)
        {
            var caption = new TextBlock { Text = label, FontFamily = Mono, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 6, 0), Classes = { "muted" } };
            var panel = new DockPanel { Margin = new Thickness(8, 0, 4, 0) };
            var glyph = ButtonIcons.Themed(icon, "Text.Muted", 13);
            SetDock(glyph, Dock.Left); SetDock(caption, Dock.Left);
            panel.Children.Add(glyph); panel.Children.Add(caption); panel.Children.Add(box);
            return panel;
        }
        var filters = new Grid { ColumnDefinitions = new ColumnDefinitions("*,1,*"), Height = 30 };
        var builderToggle = new ToggleButton { Classes = { "tool" }, IsChecked = UiSettings.FilterBuilderOpen };
        ButtonIcons.Set(builderToggle, ButtonIcons.Filter + " M17,15 V21 M14,18 H20");
        builderToggle.Bind(ToolTip.TipProperty, Lang.Label("Filter builder"));
        builder = new FilterBuilderBar(async predicate => { where.Text = predicate; await ApplyFilters(); })
            { IsVisible = UiSettings.FilterBuilderOpen };
        where.TextChanged += (_, _) => builder.WhereChanged(where.Text ?? "");
        builderToggle.IsCheckedChanged += (_, _) => { builder.IsVisible = builderToggle.IsChecked == true; UiSettings.SaveFilterBuilder(builder.IsVisible); };
        var whereGroup = new DockPanel();
        SetDock(builderToggle, Dock.Right);
        whereGroup.Children.Add(builderToggle);
        whereGroup.Children.Add(Prefixed("WHERE", ButtonIcons.Filter, where));
        filters.Children.Add(whereGroup);
        var divider = new Border().Res(Border.BackgroundProperty, "Border.Subtle");
        Grid.SetColumn(divider, 1);
        filters.Children.Add(divider);
        var orderPart = Prefixed("ORDER BY", ButtonIcons.SortBoth, orderBy);
        Grid.SetColumn(orderPart, 2);
        filters.Children.Add(orderPart);
        var filterBar = new Border { Classes = { "filterBar" }, Child = filters };
        SetDock(filterBar, Dock.Top);
        if (!resultOnly) Children.Add(filterBar);
        SetDock(builder, Dock.Top);
        if (!resultOnly) Children.Add(builder);
        Children.Add(ValuePanel.Beside(new Grid { Children = { grid, empty } }, value, showValue, form, showForm));
        showForm.IsCheckedChanged += (_, _) =>
        {
            if (showForm.IsChecked == true) ShowForm(refresh: true);
            else form.Show([], null, 0, 0, true, true, Editable);
        };
        form.DraftChanged += UpdateState;
        form.Move += delta =>
        {
            int index = grid.SelectedIndex + delta;
            if (index < 0 || index >= rows.Count) return;
            form.Commit();
            grid.SelectedItem = rows[index];
            grid.ScrollIntoView(rows[index], grid.CurrentColumn);
        };
        form.OpenValue += index =>
        {
            grid.CurrentColumn = grid.Columns[index];
            showValue.IsChecked = true;
            ShowValue();
        };
        value.Refresh = ShowValue;
        grid.CurrentCellChanged += (_, _) => ShowValue();

        grid.NumberRows(() => offset);

        if (!resultOnly) InitializeViews();
        where.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await ApplyFilters(); } };
        orderBy.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await ApplyFilters(); } };
        refresh.Click += async (_, _) => await work(t => Load(offset, t));
        back.Click += async (_, _) => await work(t => ReadPage(Math.Max(0, offset - pageSize), filter, sort, desc, t, recount: false));
        next.Click += async (_, _) => await work(t => ReadPage(checked(offset + pageSize), filter, sort, desc, t, recount: false));
        save.Click += async (_, _) => await Submit();
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (!resultOnly && e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.D1 or Key.D2)
            {
                e.Handled = true;
                if (e.Key == Key.D1) await ShowData(); else await ShowStructure();
                return;
            }
            if (Structure != null) return;
            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control) && (save.IsEnabled || form.IsKeyboardFocusWithin)) { e.Handled = true; await Submit(); }
            else if (!resultOnly && e.Key == Key.Enter && e.KeyModifiers == (KeyModifiers.Shift | KeyModifiers.Control) && grid.IsKeyboardFocusWithin)
            { e.Handled = true; grid.CommitEdit(); showForm.IsChecked = true; form.filter.Focus(); }
            else if (e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control && e.Source is Visual b && b.FindAncestorOfType<DataGrid>(true) == grid
                     && e.Source is not TextBox && CurrentParentLink() != null)
            {
                e.Handled = true;
                await OpenParent();
            }
            else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Shift && e.Source is Visual v && v.FindAncestorOfType<DataGrid>(true) == grid)
            {
                e.Handled = true;
                grid.CommitEdit();
                showValue.IsChecked = true;
                ShowValue();
                value.editor.Focus();
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        undo.Click += (_, _) => Revert();
        addRow.Click += (_, _) => AddRow();
        removeRow.Click += (_, _) => DeleteSelected();
        exportCsv.Click += (_, _) => ShowExportMenu(exportCsv);
        grid.SelectionChanged += (_, _) => { UpdateState(); ShowValue(); ShowForm(); };
        grid.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && e.Source is not TextBox)
            {
                e.Handled = true;
                await grid.Copy(await CopyText("TSV"));
            }
            if (!resultOnly && e.Key == Key.Delete && grid.SelectedItems.Count > 0 && Writable) { e.Handled = true; DeleteSelected(); }
            if (!resultOnly && e.Key == Key.D && e.KeyModifiers == KeyModifiers.Control && Writable && e.Source is not TextBox)
            {
                e.Handled = true;
                await work(t => DuplicateRows(grid.SelectedItems.OfType<TableRow>().ToList(), t));
            }
        };
        grid.BeginningEdit += (_, e) =>
        {
            var row = (TableRow)e.Row.DataContext!;
            int i = grid.Columns.IndexOf(e.Column);
            if (!Editable(row, i)) { e.Cancel = true; return; }
            editing = row[i]; beforeEdit = editing.Value; beforeAssigned = editing.Assigned;
        };
        grid.CellEditEnded += (_, e) =>
        {
            if (e.EditAction == DataGridEditAction.Cancel && editing is { } cell)
            {
                if (cell.Inserted && !beforeAssigned) cell.ResetToDefault();
                else if (cell.Value != beforeEdit) cell.Set(beforeEdit);
            }
            editing = null;
            ShowValue();
        };
        var setNull = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Set NULL") };
        var setEmpty = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Set empty string") };
        var deleteItem = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Delete rows") };
        void SetSelected(string? v)
        {
            if (grid.SelectedItem is TableRow row && grid.CurrentColumn is { } col && Editable(row, grid.Columns.IndexOf(col)))
                row[grid.Columns.IndexOf(col)].Set(v);
            value.Discard();
            ShowValue();
        }
        setNull.Click += (_, _) => SetSelected(null);
        setEmpty.Click += (_, _) => SetSelected("");
        deleteItem.Click += (_, _) => DeleteSelected();
        var parentItem = new MenuItem { InputGesture = new KeyGesture(Key.B, KeyModifiers.Control) };
        parentItem.Click += async (_, _) => await OpenParent();
        var childrenItem = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Referencing rows") };
        var linkSeparator = new Separator();
        var openForm = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Open row in form") };
        openForm.Click += (_, _) => { grid.CommitEdit(); showForm.IsChecked = true; };
        var duplicate = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Duplicate row"), InputGesture = new KeyGesture(Key.D, KeyModifiers.Control) };
        duplicate.Click += async (_, _) => await work(t => DuplicateRows(grid.SelectedItems.OfType<TableRow>().ToList(), t));
        grid.ContextMenu = new ContextMenu { Items = { parentItem, childrenItem, linkSeparator, CopyMenu(), setNull, setEmpty, openForm, new Separator(), duplicate, deleteItem } };
        if (resultOnly) duplicate.IsVisible = deleteItem.IsVisible = openForm.IsVisible = false;
        // Tunnel, and handled too: the menu opens in the bubble phase and marks the event handled, so a plain
        // ContextRequested handler would run after it opened (or not at all) and leave its items stale.
        grid.AddHandler(ContextRequestedEvent, (_, e) =>
        {
            if (e.Source is Visual source && source.FindAncestorOfType<DataGridCell>(true) is { } cell
                && cell.DataContext is TableRow row && cell.Content is CellView { Index: var i })
            {
                if (!grid.SelectedItems.Contains(row)) grid.SelectedItem = row;
                grid.CurrentColumn = grid.Columns[i];
            }
            bool enabled = grid.SelectedItem is TableRow selected && grid.CurrentColumn is { } c && Editable(selected, grid.Columns.IndexOf(c));
            setNull.IsEnabled = setEmpty.IsEnabled = enabled;
            deleteItem.IsEnabled = Writable && grid.SelectedItems.Count > 0;
            duplicate.IsEnabled = Writable && grid.SelectedItems.OfType<TableRow>().Any(r => !r.Deleted);

            var currentRow = grid.SelectedItem as TableRow;
            var parent = CurrentParentLink();
            parentItem.IsVisible = parent != null;
            if (parent != null)
            {
                parentItem.Header = Lang.T("Go to row in {0}", parent.Parent.Table);
                parentItem.IsEnabled = currentRow != null && ParentFilter(parent, currentRow) != null;
            }
            var incoming = Incoming().ToList();
            childrenItem.IsVisible = incoming.Count > 0;
            childrenItem.Items.Clear();
            foreach (var link in incoming)
            {
                var item = new MenuItem { Header = $"{link.Child.Table} ({string.Join(", ", link.ChildColumns)})" };
                item.IsEnabled = currentRow != null && ChildFilter(link, currentRow) != null;
                item.Click += async (_, _) => await OpenChildren(link);
                childrenItem.Items.Add(item);
            }
            linkSeparator.IsVisible = parentItem.IsVisible || childrenItem.IsVisible;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// Applies the typed WHERE and ORDER BY (Enter in either box) and returns to the first page.
    internal Task ApplyFilters() => work(async t =>
    {
        var (sortBy, descending) = ParseOrder(orderBy.Text);
        await ReadPage(0, where.Text?.Trim() ?? "", sortBy, descending, t);
    });

    /// Shows the current cell in the value panel: what is staged for it, or the BLOB as read.
    internal void ShowValue()
    {
        if (!value.IsVisible) return;
        if (grid.SelectedItem is TableRow row && grid.CurrentColumn is { } column && grid.Columns.IndexOf(column) is var i and >= 0 && i < row.Length)
        {
            var cell = row[i];
            object shown = cell.Original is byte[] && !cell.Dirty ? cell.Original : (object?)cell.Value ?? DBNull.Value;
            value.Show(columns[i], shown, Editable(row, i) ? cell.Set : null, formats[i]);
        }
        else value.Show(null, null);
    }

    private bool Editable(TableRow row, int index)
    {
        if (index < 0 || !Writable || row.Deleted || index >= row.Length) return false;
        if (row.Inserted) return types[index] != typeof(byte[]);
        return !keyIndices.Contains(index) && keyIndices.All(k => row[k].Original != DBNull.Value) && row[index].Original is not byte[];
    }

    private void ShowForm(bool refresh = false)
    {
        if (showForm.IsChecked != true) return;
        var row = grid.SelectedItem as TableRow;
        int index = row == null ? -1 : rows.IndexOf(row);
        form.Show(formColumns, index < 0 ? null : row, offset + index + 1, Math.Max(total ?? 0, offset + rows.Count),
            index <= 0, index == rows.Count - 1, Editable, refresh);
    }

    private void UpdateState()
    {
        int pending = rows.Sum(r => r.Inserted || r.Deleted ? 1 : r.Cells.Count(c => c.Dirty));
        if (form.HasDraft && pending == 0) pending = 1;
        save.IsEnabled = undo.IsEnabled = pending != 0;
        // The apply action becomes the obvious next step while edits are pending.
        save.Classes.Set("accent", pending > 0);
        save.Bind(Button.ContentProperty, Lang.Live(() => pending > 0 ? Lang.T("Submit ({0})", pending) : ""));
        addRow.IsEnabled = Writable;
        removeRow.IsEnabled = Writable && grid.SelectedItems.Count > 0;
        if (pending > 0) notice = null;
        var shown = notice;
        state.Bind(TextBlock.TextProperty, Lang.Live(() => pending > 0 ? Lang.T("Pending changes: {0}", pending) :
            shown is { } n ? n.Text :
            IsView ? Lang.T("Views are read-only in RowPeek.") : locked ? Lang.T("Read-only") : !Writable ? Lang.T("Read-only · no primary key") : transactional ? "" : Lang.T("No transactions · changes cannot be rolled back")));
        state.Res(TextBlock.ForegroundProperty, pending > 0 ? "Text.Warning" : shown is { } m ? m.Tone
            : Writable && !transactional ? "Text.Warning" : "Text.Muted");
        ToolTip.SetTip(state, Writable && !transactional
            ? Lang.T("This table's storage engine has no transactions. Conflicts are checked before writing, but a failure in the middle cannot be undone.")
            : null);
    }

    public Task Load(int start, CancellationToken token) => ReadPage(start, filter, sort, desc, token);

    internal async Task ChangePageSize(int size, CancellationToken token)
    {
        if (size is not (100 or 300 or 1000)) throw new ArgumentOutOfRangeException(nameof(size));
        await ReadPage(offset - offset % size, filter, sort, desc, token, recount: false, size: size);
        pageSize = size;
        UiSettings.SavePageSize(size);
    }

    private sealed record PageRead(string[] Names, Type[] Types, Func<object, string>[] Formats, string[] SqlTypes,
        ObservableCollection<TableRow> Page, bool More, long? Counted, string Condition);

    /// The database half of ReadPage; touches no control, so on SQLite it runs off the UI thread.
    private async Task<PageRead> Query(int start, int size, string predicate, string? sortBy, bool descending, string[] known, bool recount,
        CancellationToken token)
    {
        if (IsView) keys = [];
        if (keys == null)
        {
            var loadedKeys = await TableSql.Keys(db, profile, table, token);
            transactional = await TableSql.Transactional(db, profile, table, token);
            // Row navigation is a convenience: a catalog the user cannot read leaves it out, not the table.
            try { links = await ForeignLinks.Load(db, profile, table, token); }
            catch (DbException) { links = []; }
            keys = loadedKeys;
        }
        if (known.Length == 0 && predicate.Length > 0)
        {
            // A page opened with a filter (row navigation) checks it against the table's columns.
            using var probe = db.CreateCommand();
            probe.CommandText = $"SELECT * FROM {Target} LIMIT 0";
            using var fields = await probe.ExecuteReaderAsync(token);
            known = Enumerable.Range(0, fields.FieldCount).Select(fields.GetName).ToArray();
        }
        using var cmd = db.CreateCommand();
        string condition = TableSql.Predicate(cmd, profile, predicate, known);
        long? counted = total;
        if (recount || total == null || predicate != filter)
        {
            using var countCmd = db.CreateCommand();
            string countCondition = TableSql.Predicate(countCmd, profile, predicate, known);
            countCmd.CommandText = $"SELECT COUNT(*) FROM {Target}" + (countCondition.Length == 0 ? "" : " WHERE (" + countCondition + ")");
            counted = Convert.ToInt64(await countCmd.ExecuteScalarAsync(token));
        }
        var order = await TableExport.Order(db, profile, Target, keys!, sortBy, descending, token, IsView);
        cmd.CommandText = TableExport.SelectText(Target, condition, order) + $" LIMIT {size + 1} OFFSET {start}";
        using var reader = await cmd.ExecuteReaderAsync(token);
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var fieldTypes = Enumerable.Range(0, names.Length).Select(reader.GetFieldType).ToArray();
        var fieldFormats = Enumerable.Range(0, names.Length).Select(i => TableSql.FormatterFor(reader.GetDataTypeName(i))).ToArray();
        var page = new ObservableCollection<TableRow>();
        while (page.Count < size && await reader.ReadAsync(token))
            page.Add(new TableRow(Enumerable.Range(0, names.Length)
                .Select(i => new TableCell(TableSql.ReadCell(reader, i), UpdateState, false, fieldFormats[i])).ToArray(), false));
        bool more = page.Count == size && await reader.ReadAsync(token);
        var fieldSqlTypes = Enumerable.Range(0, names.Length).Select(reader.GetDataTypeName).ToArray();
        return new PageRead(names, fieldTypes, fieldFormats, fieldSqlTypes, page, more, counted, condition);
    }

    /// Reads one page. The total row count is refreshed on open, filter, refresh and save, but not while paging.
    private async Task ReadPage(int start, string predicate, string? sortBy, bool descending, CancellationToken token, bool recount = true, int? size = null)
    {
        value.Commit();
        if (HasChanges) throw new InvalidOperationException(Lang.T("Save or discard your changes first."));
        string[] known = columns;
        var read = await DbWork.Run(db, () => Query(start, size ?? pageSize, predicate, sortBy, descending, known, recount, token), token);
        value.Commit();
        if (HasChanges) throw new InvalidOperationException(Lang.T("Save or discard your changes first."));
        var (names, fieldTypes, fieldFormats, fieldSqlTypes, page, more, counted, condition) = read;
        // A cached total can be stale while paging; never show fewer rows in total than the page itself proves.
        if (page.Count > 0 && counted is { } stated) counted = Math.Max(stated, (long)start + page.Count + (more ? 1 : 0));
        FlushLayout();
        rebuildingColumns = true;
        columns = names; types = fieldTypes; formats = fieldFormats; sqlTypes = fieldSqlTypes;
        if (recount) duplicateStructure = null;
        rows = page; filter = predicate; sort = sortBy; desc = descending; offset = start; total = counted;
        notice = null;
        var orderText = sortBy == null ? "" : $"{OrderIdentifier(sortBy)} {(descending ? "DESC" : "ASC")}";
        if (orderBy.Text != orderText) orderBy.Text = orderText;
        if (where.Text != predicate) where.Text = predicate;
        keyIndices = keys!.Select(k => Array.IndexOf(columns, k)).ToArray();
        if (keyIndices.Contains(-1)) keyIndices = [];
        builder.SetColumns(columns, types.Select((t, i) => FilterBuilder.FilterType(profile.Engine, t, sqlTypes[i])).ToArray(), keyIndices);
        formColumns = names.Select((name, i) => new RowFormColumn(name, sqlTypes[i], keyIndices.Contains(i),
            Outgoing().Any(link => link.ChildColumns.Contains(name)), types[i] == typeof(byte[]))).ToArray();
        grid.IsReadOnly = !Writable;
        grid.Columns.Clear();
        for (int i = 0; i < names.Length; i++) AddColumn(i);
        ApplyLayout(TableLayouts.Load(profile.Id, table));
        rebuildingColumns = false;
        grid.ItemsSource = rows;
        empty.IsVisible = page.Count == 0;
        empty.Bind(TextBlock.TextProperty, Lang.Label(condition.Length == 0 ? "This page contains no rows." : "No rows match this filter."));
        long all = counted ?? 0;
        count.Bind(TextBlock.TextProperty, Lang.Live(() => page.Count == 0 ? Lang.T("0 rows")
            : Lang.T("{0}–{1} of {2:N0}", start + 1, start + page.Count, all)));
        ToolTip.SetTip(count, Lang.T("Total rows matching the filter: {0:N0}", all));
        back.IsEnabled = start > 0; next.IsEnabled = more;
        ShowForm();
        UpdateState();
        ShowValue();
    }

    private Control ColumnHeader(int index)
    {
        var name = columns[index];
        bool key = keyIndices.Contains(index);
        var sortIcon = sort != name ? ButtonIcons.SortBoth : desc ? ButtonIcons.SortDescending : ButtonIcons.SortAscending;
        var sortButton = new Button { Content = "", Classes = { "headerTool" }, Tag = "sort" };
        ButtonIcons.Set(sortButton, sortIcon);
        if (sort == name) sortButton.Classes.Add("active");
        sortButton.Bind(ToolTip.TipProperty, Lang.Label("Sort by column"));
        var filterButton = new Button { Content = "", Classes = { "headerTool" }, Tag = "filter" };
        ButtonIcons.Set(filterButton, ButtonIcons.Filter);
        filterButton.Bind(ToolTip.TipProperty, Lang.Label("Filter by value"));
        var title = new TextBlock
        {
            Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = Mono, FontSize = grid.FontSize, Margin = new Thickness(5, 0, 6, 0)
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), Background = Brushes.Transparent };
        var link = Outgoing().FirstOrDefault(l => l.ChildColumns.Contains(name));
        // As in the explorer: a key glyph, gold for the primary key and blue for a foreign key.
        header.Children.Add(ButtonIcons.Themed(key || link != null ? ButtonIcons.Key : ButtonIcons.Column,
            key ? "Icon.Key" : link != null ? "Icon.Schema" : "Icon.Column", 13));
        if (link != null)
            ToolTip.SetTip(title, Lang.T("{0} → {1} ({2}) · Ctrl+B opens the row", name, link.Parent.Table,
                link.ParentColumns[link.ChildColumns.ToList().IndexOf(name)]));
        Grid.SetColumn(title, 1); header.Children.Add(title);
        filterButton.IsVisible = types[index] != typeof(byte[]);
        Grid.SetColumn(filterButton, 2); header.Children.Add(filterButton);
        Grid.SetColumn(sortButton, 3); header.Children.Add(sortButton);
        Task Sort() => work(t => sort != name ? ReadPage(0, filter, name, false, t)
            : !desc ? ReadPage(0, filter, name, true, t) : ReadPage(0, filter, null, false, t));
        sortButton.Click += async (_, e) => { e.Handled = true; await Sort(); };
        title.Tapped += async (_, _) => await Sort();
        filterButton.Click += async (_, e) => { e.Handled = true; await ShowValueFilter(filterButton, index); };
        header.ContextMenu = HeaderMenu(index);
        return header;
    }

    private async Task ShowValueFilter(Control anchor, int index)
    {
        var values = new List<object>();
        await work(t => DbWork.Run(db, async () =>
        {
            using var cmd = db.CreateCommand();
            string column = profile.Quote(columns[index]);
            string condition = TableSql.Predicate(cmd, profile, filter, columns);
            cmd.CommandText = $"SELECT DISTINCT {column} FROM {Target}" + (condition.Length == 0 ? "" : $" WHERE ({condition})")
                + $" ORDER BY {column} LIMIT 100";
            using var reader = await cmd.ExecuteReaderAsync(t);
            while (await reader.ReadAsync(t)) values.Add(TableSql.ReadCell(reader, 0));
        }, t));
        var list = new ListBox
        {
            MaxHeight = 320, MinWidth = 180, Classes = { "plain" },
            ItemsSource = values.Select(v => v is DBNull ? "<null>" : formats[index](v)).ToList()
        };
        var flyout = new Flyout { Content = list, Placement = PlacementMode.BottomEdgeAlignedLeft };
        list.SelectionChanged += async (_, _) =>
        {
            if (list.SelectedIndex < 0) return;
            object value = values[list.SelectedIndex];
            string column = "\"" + columns[index].Replace("\"", "\"\"") + "\"";
            string clause = value is DBNull ? $"{column} IS NULL" : $"{column} = {FilterLiteral(value, index)}";
            string current = where.Text?.Trim() ?? "";
            where.Text = current.Length == 0 ? clause : $"({current}) AND {clause}";
            flyout.Hide();
            await work(t => ReadPage(0, where.Text, sort, desc, t));
        };
        flyout.ShowAt(anchor);
    }

    /// A literal the filter parser accepts and every engine compares correctly with the column's values.
    internal string FilterLiteral(object value, int index) => value switch
    {
        bool b => b ? "TRUE" : "FALSE",
        float f => ((double)f).ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        _ when TableSql.IsNumeric(value.GetType()) => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
        _ => "'" + formats[index](value).Replace("'", "''") + "'"
    };

    private void AddColumn(int index)
    {
        bool numeric = TableSql.IsNumeric(types[index]);
        var align = numeric ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        var column = new DataGridTemplateColumn
        {
            Header = aliases == null ? ColumnHeader(index) : aliases[index], MinWidth = 70, Width = new DataGridLength(1, DataGridLengthUnitType.Auto),
            CellTemplate = new FuncDataTemplate<TableRow>((_, _) => new CellView(index, align)),
            CellEditingTemplate = new FuncDataTemplate<TableRow>((row, _) =>
            {
                var box = new TextBox { Text = row[index].Text, Padding = new Thickness(6, 1), FontFamily = Mono, Classes = { "cellEditor" } };
                box.TextChanging += (_, _) => row[index].Set(box.Text ?? "");
                box.AttachedToVisualTree += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); });
                return box;
            })
        };
        grid.Columns.Add(column);
        column.PropertyChanged += (_, e) =>
        {
            if (aliases != null || rebuildingColumns) return;
            if (e.Property == DataGridColumn.IsVisibleProperty) UpdateColumnsTip();
            if (e.Property == DataGridColumn.IsVisibleProperty || e.Property == DataGridColumn.WidthProperty && column.Width.IsAbsolute)
                ScheduleLayout();
        };
    }

    internal async Task DuplicateRows(IReadOnlyList<TableRow> selected, CancellationToken token)
    {
        if (!Writable || selected.Count == 0) return;
        grid.CommitEdit();
        value.Commit();
        form.Commit();
        duplicateStructure ??= await DbWork.Run(db, () => TableStructure.Load(db, profile, table, token), token);
        if (!Writable) return;
        var copyable = duplicateStructure.Columns.Where(c => !c.AutoIncrement && !c.Generated).Select(c => c.Name).ToHashSet();
        foreach (var source in selected.Where(r => !r.Deleted && rows.Contains(r)))
        {
            var copy = NewRow();
            for (int i = 0; i < columns.Length; i++)
                if (copyable.Contains(columns[i])) copy[i].CopyFrom(source[i]);
            rows.Insert(rows.IndexOf(source) + 1, copy);
            grid.SelectedItem = copy;
        }
        UpdateState();
    }

    private TableRow NewRow() => new(Enumerable.Range(0, columns.Length)
        .Select(i => new TableCell(DBNull.Value, UpdateState, true, formats[i])).ToArray(), true);

    private void AddRow()
    {
        if (!Writable) return;
        grid.CommitEdit();
        var row = NewRow();
        rows.Add(row);
        empty.IsVisible = false;
        grid.SelectedItem = row;
        grid.ScrollIntoView(row, grid.Columns.FirstOrDefault());
        UpdateState();
    }

    internal void DeleteSelected()
    {
        if (!Writable) return;
        grid.CommitEdit();
        foreach (var row in grid.SelectedItems.OfType<TableRow>().ToList())
        {
            if (row.Inserted) rows.Remove(row);
            else row.Deleted = true;
        }
        UpdateState();
    }

    // ---------- foreign key navigation ----------

    private bool IsThisTable(TableName name) => profile.Engine == Engine.SQLite
        ? string.Equals(name.Schema, table.Schema, StringComparison.OrdinalIgnoreCase) && string.Equals(name.Table, table.Table, StringComparison.OrdinalIgnoreCase)
        : name == table;

    private bool OnPage(IReadOnlyList<string> names) => names.All(n => Array.IndexOf(columns, n) >= 0);

    /// This table's foreign keys whose columns are all shown.
    internal IEnumerable<ForeignLink> Outgoing() => links.Where(l => IsThisTable(l.Child) && OnPage(l.ChildColumns));

    /// Foreign keys of other tables (or this one) that point at columns shown here.
    internal IEnumerable<ForeignLink> Incoming() => links.Where(l => IsThisTable(l.Parent) && OnPage(l.ParentColumns));

    /// The foreign key the current cell's column belongs to.
    internal ForeignLink? CurrentParentLink() =>
        grid.CurrentColumn is { } c && grid.Columns.IndexOf(c) is var i and >= 0 && i < columns.Length
            ? Outgoing().FirstOrDefault(l => l.ChildColumns.Contains(columns[i]))
            : null;

    internal string? ParentFilter(ForeignLink link, TableRow row) => LinkFilter(row, link.ChildColumns, link.ParentColumns);
    internal string? ChildFilter(ForeignLink link, TableRow row) => LinkFilter(row, link.ParentColumns, link.ChildColumns);

    /// The WHERE that finds, in the other table, the rows linked to this row by its saved values; null for a new row
    /// or when a key value is NULL (nothing is linked then).
    private string? LinkFilter(TableRow row, IReadOnlyList<string> here, IReadOnlyList<string> there)
    {
        if (row.Inserted) return null;
        var parts = new List<string>();
        for (int k = 0; k < here.Count; k++)
        {
            int i = Array.IndexOf(columns, here[k]);
            if (i < 0 || row[i].Original is DBNull or byte[]) return null;
            parts.Add(FilterIdentifier(there[k]) + " = " + FilterLiteral(row[i].Original, i));
        }
        return string.Join(" AND ", parts);
    }

    /// A column name as typed in the WHERE box: plain when the filter parser reads it as a name, quoted otherwise.
    internal static string FilterIdentifier(string name) =>
        TableSql.PlainIdentifier(name) ? name : "\"" + name.Replace("\"", "\"\"") + "\"";

    /// Opens the parent table on the row the current cell's foreign key points at (Ctrl+B).
    internal async Task OpenParent()
    {
        if (openRows == null || grid.SelectedItem is not TableRow row || CurrentParentLink() is not { } link) return;
        if (ParentFilter(link, row) is { } condition) await openRows(link.Parent, condition);
    }

    /// Opens the child table on the rows that point at the current row.
    internal async Task OpenChildren(ForeignLink link)
    {
        if (openRows == null || grid.SelectedItem is not TableRow row) return;
        if (ChildFilter(link, row) is { } condition) await openRows(link.Child, condition);
    }

    /// Shows the first page of rows matching <paramref name="predicate"/>, as if it was typed in the WHERE box.
    internal Task Show(string predicate, CancellationToken token) => ReadPage(0, predicate, sort, desc, token);

    internal void Revert()
    {
        Structure?.Revert();
        form.Commit();
        grid.CancelEdit();
        value.Discard();
        foreach (var row in rows.Where(r => r.Inserted).ToList()) rows.Remove(row);
        foreach (var row in rows)
        {
            row.Deleted = false;
            foreach (var cell in row.Cells) if (cell.Dirty) cell.Undo();
        }
        empty.IsVisible = rows.Count == 0;
        UpdateState();
        ShowValue();
    }

    private (string? SortBy, bool Descending) ParseOrder(string? input)
    {
        string text = (input ?? "").Trim();
        if (text.Length == 0) return (null, false);
        // column [ASC|DESC]; the column may be quoted with "..." or `...` when it contains spaces.
        bool descending = false;
        var direction = System.Text.RegularExpressions.Regex.Match(text, @"\s+(ASC|DESC)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (direction.Success)
        {
            descending = direction.Groups[1].Value.Equals("DESC", StringComparison.OrdinalIgnoreCase);
            text = text[..direction.Index].Trim();
        }
        string requested = text;
        if (text.Length >= 2 && text[0] is '"' or '`' && text[^1] == text[0])
            requested = text[1..^1].Replace(new string(text[0], 2), text[0].ToString());
        else if (text.Any(char.IsWhiteSpace))
            throw new FormatException(Lang.T("Use ORDER BY format: column [ASC|DESC]."));
        var col = columns.FirstOrDefault(c => c == requested)
            ?? columns.FirstOrDefault(c => c.Equals(requested, StringComparison.OrdinalIgnoreCase));
        if (col == null) throw new FormatException(Lang.T("Unknown ORDER BY column: {0}", requested));
        return (col, descending);
    }

    private static string OrderIdentifier(string name) =>
        name.Any(c => char.IsWhiteSpace(c) || c is '"' or '`') ? "\"" + name.Replace("\"", "\"\"") + "\"" : name;

    private TableChanges Changes() => new(profile, table, columns, types, sqlTypes, formats, keyIndices);
    internal Func<string, ReviewSql, Task<bool>> ConfirmChanges { get; set; }

    internal async Task Submit()
    {
        form.Commit();
        grid.CommitEdit();
        value.Commit();
        if (!Writable || !HasChanges) return;
        if (UiSettings.PreviewChanges || profile.EffectiveSafety != SafeMode.Off)
        {
            ReviewSql preview;
            try { preview = Changes().Preview(rows); }
            catch (Exception ex) { await work(_ => Task.FromException(ex)); return; }
            var parts = new List<string>();
            int updates = rows.Count(r => !r.Inserted && !r.Deleted && r.Changed);
            int inserts = rows.Count(r => r.Inserted && !r.Deleted);
            int deletes = rows.Count(r => !r.Inserted && r.Deleted);
            if (updates > 0) parts.Add(updates == 1 ? Lang.T("1 update") : Lang.T("{0} updates", updates));
            if (inserts > 0) parts.Add(inserts == 1 ? Lang.T("1 insert") : Lang.T("{0} inserts", inserts));
            if (deletes > 0) parts.Add(deletes == 1 ? Lang.T("1 delete") : Lang.T("{0} deletes", deletes));
            parts.Add(Lang.T("table {0}", table.Schema + "." + table.Table));
            if (!await ConfirmChanges(string.Join(" · ", parts), preview)) { grid.Focus(); return; }
        }
        await saveWork(Save);
    }

    /// Applies the staged changes; with a log operation, every executed statement is recorded in the Log panel.
    private async Task Save(LogOperation? op, CancellationToken token)
    {
        if (!Writable || !HasChanges) return;
        int applied = rows.Count(r => r.Changed);
        var selected = showForm.IsChecked == true ? grid.SelectedItem as TableRow : null;
        var selectedKey = selected is { Deleted: false } ? keyIndices.Select(i => selected[i].Value).ToArray() : null;
        await DbWork.Run(db, () => Write(op, token), token);
        // Committed: drop the staged rows before reloading so a failed reload cannot leave stale edits on screen.
        rows = [];
        grid.ItemsSource = rows;
        UpdateState();
        try
        {
            if (reload != null) { await reload(applied, token); return; }
            await Load(offset, token);
        }
        catch (Exception ex)
        {
            // The changes are committed; only showing the rows again failed, so the operation still succeeded.
            string text = Lang.T("Changes applied: {0}. Reloading the rows failed: {1}", applied,
                ex is OperationCanceledException ? Lang.T("Cancelled") : ex.Message);
            op?.Add(LogKind.Warning, text);
            op?.Report(null, text);
            notice = (text, "Text.Warning");
            UpdateState();
            return;
        }
        if (selectedKey != null)
            grid.SelectedItem = rows.FirstOrDefault(r => keyIndices.Select(i => r[i].Value).SequenceEqual(selectedKey));
        notice = (Lang.T("Changes applied: {0}", applied), "Text.Success");
        op?.Report(null, notice.Value.Text);
        UpdateState();
    }

    /// The database half of Save; touches no control, so on SQLite it runs off the UI thread.
    private async Task Write(LogOperation? op, CancellationToken token)
    {
        // Check every changed row first, so a conflict is reported before anything is written
        // (this is the only protection on storage engines without transactions).
        var changes = Changes();
        foreach (var statement in changes.Plan(rows, checks: true))
        {
            using var check = statement.Command(db);
            if (Convert.ToInt64(await check.ExecuteScalarAsync(token)) != 1)
                throw new InvalidOperationException(Lang.T("A row changed in the database. No changes were saved."));
        }
        using var transaction = await db.BeginTransactionAsync(token);
        // The literal plan lists the same statements in the same order; it is only the readable text for the log.
        var logged = op == null ? null : changes.Plan(rows, literals: true).Select(s => s.Sql).ToList();
        int index = 0;
        foreach (var statement in changes.Plan(rows))
        {
            using var cmd = statement.Command(db);
            cmd.Transaction = transaction;
            var started = System.Diagnostics.Stopwatch.StartNew();
            if (await cmd.ExecuteNonQueryAsync(token) != 1)
                throw new InvalidOperationException(Lang.T("A row changed in the database. No changes were saved."));
            op?.Statement(logged![index++], started.Elapsed, 1);
        }
        await transaction.CommitAsync(token);
    }

    private readonly Func<string, Func<LogOperation, DbConnection, CancellationToken, Task>, Task> runJob;
    /// Asks what to export and where; replaced in tests, which have no dialog to click.
    internal Func<ResultExportDialog, Task<ResultExportRequest?>>? AskExport { get; set; }

    private void ShowExportMenu(Control anchor)
    {
        var current = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Current page as CSV") };
        current.Click += async (_, _) => await ExportCsv();
        var all = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Live(() => total is { } n ? Lang.T("All rows ({0})…", n) : Lang.T("All rows…")) };
        all.Click += async (_, _) => await ExportAll();
        new ContextMenu { Placement = Avalonia.Controls.PlacementMode.BottomEdgeAlignedRight, Items = { current, all } }.Open(anchor);
    }

    /// Every row of the table that the current filter and sort show, streamed to a file on its own connection.
    internal async Task ExportAll()
    {
        string name = table.Table;
        var dialog = new ResultExportDialog(Lang.T("Export {0}", name), ExportFormat.Csv, name, Target, HasChanges);
        var request = await (AskExport ?? (d => TopLevel.GetTopLevel(this) is Window owner ? d.Show(owner) : Task.FromResult<ResultExportRequest?>(null)))(dialog);
        if (request == null) return;
        // What the page shows now: the applied filter and sort, not text typed but not yet applied.
        string predicate = filter;
        var (sortBy, descending) = (sort, desc);
        long? exported = null;
        await runJob(Lang.T("Export {0} to {1}", name, Path.GetFileName(request.Path)), async (op, jobDb, token) =>
        {
            await using var rows = await TableExport.Open(jobDb, profile, table, predicate, sortBy, descending, token, IsView);
            exported = await ExportFile.Run(op, request, profile, rows, token);
        });
        if (exported is not { } count) return;
        notice = (Lang.T("Exported {0:N0} rows to {1}", count, Path.GetFileName(request.Path)), "Text.Success");
        UpdateState();
    }

    private async Task ExportCsv()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        IStorageFile? file;
        try
        {
            file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Lang.T("Export page to CSV"), SuggestedFileName = table.Table + ".csv", DefaultExtension = "csv",
                FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
            });
        }
        catch (Exception ex) { await work(_ => Task.FromException(ex)); return; }
        if (file == null) return;
        await work(async _ => await WriteCsv(file));
    }

    internal string PageCsv()
    {
        return ResultExport.Csv(columns, rows.Where(r => !r.Inserted && !r.Deleted)
            .Select(row => row.Cells.Select((c, i) => c.Original is DBNull ? null : formats[i](c.Original)).ToArray()));
    }

    private async Task WriteCsv(IStorageFile file)
    {
        string text = PageCsv();
        await using (var stream = await file.OpenWriteAsync())
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
            await writer.WriteAsync(text);
        notice = (Lang.T("Exported: {0}", file.Name), "Text.Success");
        UpdateState();
    }

    /// Grid cell bound through DataContext, so rows recycled by the DataGrid re-attach to their new data.
    private sealed class CellView : Border
    {
        private readonly Border state = new() { Padding = new Thickness(6, 0), Classes = { "cellState" } };
        private readonly TextBlock text;
        private TableRow? row;
        private TableCell? cell;
        public int Index { get; }

        public CellView(int index, HorizontalAlignment align)
        {
            Index = index;
            Classes.Add("rowState");
            text = new TextBlock
            {
                FontFamily = Mono, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = align,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420, Classes = { "cellText" }
            };
            state.Child = text;
            Child = state;
            DataContextChanged += (_, _) => Attach(DataContext as TableRow);
        }

        private void Attach(TableRow? next)
        {
            if (row != null) row.PropertyChanged -= Changed;
            if (cell != null) cell.PropertyChanged -= Changed;
            row = next;
            cell = next != null && Index < next.Length ? next[Index] : null;
            if (row != null) row.PropertyChanged += Changed;
            if (cell != null) cell.PropertyChanged += Changed;
            Sync();
        }

        private void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Sync();

        private void Sync()
        {
            text.Text = cell?.Display ?? "";
            bool deleted = row?.Deleted == true, inserted = row?.Inserted == true;
            text.Classes.Set("placeholder", cell != null && (cell.IsNull || cell.IsDefault));
            text.Classes.Set("deleted", deleted);
            state.Classes.Set("modified", cell?.Dirty == true && !inserted);
            Classes.Set("inserted", inserted && !deleted);
            Classes.Set("deleted", deleted);
        }
    }
}
