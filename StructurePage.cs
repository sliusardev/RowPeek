using System.Data.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

internal sealed class StructurePage : DockPanel
{
    private readonly Profile profile;
    private readonly TableName table;
    private readonly DbConnection db;
    private readonly Func<Func<LogOperation?, CancellationToken, Task>, Task> run;
    private readonly Func<TableName, CancellationToken, Task> refresh;
    private readonly bool creating;
    private bool locked;
    private readonly TextBlock readOnlyLabel = Label("Read-only");
    internal string Schema => table.Schema;
    private TableStructure original;
    internal readonly TextBox name = new() { Width = 190 };
    private readonly TextBox storage = new() { Width = 110, Text = "InnoDB" };
    private readonly Button apply = Dialogs.Action("Apply", true);
    private readonly Button revert = ButtonIcons.Tool("Revert changes", ButtonIcons.Reset);
    private readonly TextBlock error = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel body = new() { Spacing = 10 };
    private readonly List<Row<ColumnInfo>> columns = [];
    private readonly List<Row<KeyInfo>> indexes = [], foreign = [];
    private readonly string[] targets;
    private bool collations;
    private bool My => profile.Engine == Engine.MySQL;
    private bool Lite => profile.Engine == Engine.SQLite;
    internal Func<TableName, Task>? Created;
    internal Func<ReviewSql, Task<bool>>? Confirm;
    /// False when another document has unsaved edits of this table (the owner says which and brings it forward).
    internal Func<bool>? CanApply;
    private sealed class Row<T>(T value, bool added = false)
    {
        public T Original = value;
        public T Value = value;
        public bool Added = added, Deleted;
    }

    private static T[] Active<T>(List<Row<T>> rows) => rows.Where(r => !r.Deleted).Select(r => r.Value).ToArray();
    private TableStructure Model => original with { Columns = Active(columns), Indexes = Active(indexes), ForeignKeys = Active(foreign), Storage = storage.Text ?? "" };
    public bool HasChanges => (creating && (!string.IsNullOrEmpty(name.Text) || storage.Text != "InnoDB")) ||
        !Active(columns).SequenceEqual(original.Columns) || !Active(indexes).SequenceEqual(original.Indexes) || !Active(foreign).SequenceEqual(original.ForeignKeys);

    public StructurePage(Profile p, DbConnection connection, TableName t, TableStructure? loaded, List<TableName> tables,
        Func<Func<LogOperation?, CancellationToken, Task>, Task> run, Func<TableName, CancellationToken, Task> refresh, bool readOnly = false)
    {
        profile = p; db = connection; table = t; this.run = run; this.refresh = refresh;
        creating = loaded == null;
        locked = readOnly || p.IsReadOnly(t.Schema);
        original = loaded ?? new TableStructure([new("id", TableDdl.Types(p.Engine)[0], false, null, true, true, null)], [], [], []);
        targets = tables.Where(x => !Lite || x.Schema == t.Schema).Select(x => x.Schema == t.Schema ? x.Table : x.Schema + "." + x.Table).ToArray();
        var bar = Line();
        if (creating)
        {
            bar.Children.Add(Label("Name"));
            bar.Children.Add(name);
            if (My) { bar.Children.Add(Label("Engine")); bar.Children.Add(storage); }
        }
        bar.Children.Add(readOnlyLabel);
        bar.Children.Add(revert);
        bar.Children.Add(apply);
        error.Res(TextBlock.ForegroundProperty, "Text.Error");
        var header = new DockPanel { Children = { bar, error } };
        SetDock(header, Dock.Top);
        Children.Add(header);
        Children.Add(new ScrollViewer { Content = body });
        Margin = new Thickness(8, 4);
        name.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
        storage.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
        apply.Click += async (_, _) => await Apply();
        revert.Click += (_, _) => Revert();
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control) { e.Handled = true; await Apply(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Revert();
    }

    private static StackPanel Line() => new() { Orientation = Orientation.Horizontal, Spacing = 5 };
    private static TextBlock Label(string key)
    {
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0) };
        text.Bind(TextBlock.TextProperty, Lang.Label(key));
        return text;
    }

    private void Update()
    {
        revert.IsEnabled = HasChanges;
        apply.IsEnabled = !locked && HasChanges && (!creating || !string.IsNullOrWhiteSpace(name.Text));
        error.Text = "";
    }

    internal void Revert()
    {
        name.Text = ""; storage.Text = "InnoDB";
        columns.Clear(); indexes.Clear(); foreign.Clear();
        columns.AddRange(original.Columns.Select(c => new Row<ColumnInfo>(c)));
        indexes.AddRange(original.Indexes.Select(k => new Row<KeyInfo>(k)));
        foreign.AddRange(original.ForeignKeys.Select(k => new Row<KeyInfo>(k)));
        Render();
    }

    internal void AddColumn(string columnName = "")
    {
        columns.Add(new(new(columnName, TableDdl.Types(profile.Engine)[0], true, null, false, false, null), true));
        Render();
    }

    internal void AddIndex(KeyInfo index)
    {
        indexes.Add(new(index, true));
        Render();
    }

    internal void AddForeign(KeyInfo key)
    {
        foreign.Add(new(key, true));
        Render();
    }

    private record Field<T>(string Title, int Width, Func<T, string> Get, Func<T, string, T> Set, string[]? Options = null, bool Flag = false);
    private static Field<T> Toggle<T>(string title, int width, Func<T, bool> get, Func<T, bool, T> set) =>
        new(title, width, x => get(x) ? "1" : "0", (x, v) => set(x, v == "1"), Flag: true);
    /// Comma-separated names; commas inside parentheses or quotes belong to an index expression: (coalesce(a, b)).
    internal static string[] Split(string value)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        char quote = '\0';
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (quote != 0) { if (c == quote) quote = '\0'; continue; }
            if (c is '\'' or '"' or '`') quote = c;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ',' && depth == 0) { parts.Add(value[start..i].Trim()); start = i + 1; }
        }
        parts.Add(value[start..].Trim());
        return parts.ToArray();
    }
    private static string Join(IReadOnlyList<string>? names) => string.Join(", ", names ?? []);
    private static string? Optional(string text) => text == "" ? null : text;

    internal void SetLocked(bool value)
    {
        locked = value;
        Render();
    }

    private void Render()
    {
        name.IsEnabled = storage.IsEnabled = revert.IsVisible = apply.IsVisible = !locked;
        readOnlyLabel.IsVisible = locked;
        body.Children.Clear();
        List<Field<ColumnInfo>> fields = [
            new("Name",154,c=>c.Name,(c,v)=>c with {Name=v}),
            new("Type",158,c=>c.Type,(c,v)=>c with {Type=v},TableDdl.Types(profile.Engine)),
            Toggle<ColumnInfo>("PK",48,c=>c.PrimaryKey,(c,v)=>c with {PrimaryKey=v}),
            Toggle<ColumnInfo>("Nullable",104,c=>c.Nullable,(c,v)=>c with {Nullable=v}),
            new("Default",150,c=>c.Default ?? "",(c,v)=>c with {Default=Optional(v)}),
            Toggle<ColumnInfo>("expression",100,c=>c.Expression,(c,v)=>c with {Expression=v}),
            Toggle<ColumnInfo>("Auto increment",146,c=>c.AutoIncrement,(c,v)=>c with {AutoIncrement=v})];
        if (!Lite)
            fields.Insert(2, new("Length / precision", 150, c => TableDdl.Precision(c.Type),
                (c, v) => c with { Type = TableDdl.WithPrecision(c.Type, v) }));
        if (!Lite) fields.Add(new("Comment", 180, c => c.Comment ?? "", (c, v) => c with { Comment = Optional(v) }));
        if (collations) fields.Add(new("Collation", 164, c => c.Collation, (c, v) => c with { Collation = v }));
        var show = new CheckBox { Content = Lang.T("Collation"), IsChecked = collations };
        show.IsCheckedChanged += (_, _) => { collations = show.IsChecked == true; Render(); };
        Section("Columns", columns, fields, () => AddColumn(), creating || My || Lite, show);
        Field<KeyInfo> keyName = new("Name", 172, k => k.Name, (k, v) => k with { Name = v });
        Field<KeyInfo> cols = new("Columns", 210, k => Join(k.Columns), (k, v) => k with { Columns = Split(v) });
        List<Field<KeyInfo>> keys = [keyName,cols,Toggle<KeyInfo>("Unique",100,k=>k.Kind==KeyKind.UniqueIndex,
            (k,v)=>k with {Kind=v?KeyKind.UniqueIndex:KeyKind.Index})];
        if (!Lite) keys.Add(new("Method", 136, k => k.Method, (k, v) => k with { Method = v }, TableDdl.Methods(profile.Engine)));
        if (!My) keys.Add(new("Where", 250, k => k.Where, (k, v) => k with { Where = v }));
        Section("Indexes", indexes, keys, () => AddIndex(new("", KeyKind.Index, [])));
        string Target(KeyInfo k) => k.Target == null ? "" : k.Target.Schema == table.Schema ? k.Target.Table : k.Target.Schema + "." + k.Target.Table;
        TableName Reference(string input) => !Lite && input.IndexOf('.') is int i && i > 0 ? new(input[..i], input[(i + 1)..]) : new(table.Schema, input);
        Section("Foreign keys", foreign, [keyName,cols,
            new("Referenced table",180,Target,(k,v)=>k with {Target=Reference(v)},targets),
            new("Referenced columns",190,k=>Join(k.TargetColumns),(k,v)=>k with {TargetColumns=Split(v)}),
            new("On update",142,k=>k.Update,(k,v)=>k with {Update=v},TableDdl.Rules),
            new("On delete",142,k=>k.Delete,(k,v)=>k with {Delete=v},TableDdl.Rules)],
            () => AddForeign(new("", KeyKind.Foreign, [])));
        if (original.Checks.Length > 0)
        {
            body.Children.Add(Label("CHECK"));
            foreach (string check in original.Checks) body.Children.Add(new SelectableTextBlock { Text = check, FontFamily = DataPage.Mono, TextWrapping = TextWrapping.Wrap });
        }
        Update();
    }

    private void Section<T>(string title, List<Row<T>> rows, List<Field<T>> fields, Action add, bool reorder = false, Control? extra = null)
    {
        var bar = Line();
        var label = Label(title);
        label.FontWeight = FontWeight.SemiBold;
        bar.Children.Add(label);
        if (!locked)
        {
            var plus = ButtonIcons.Tool("Add", ButtonIcons.New);
            plus.Click += (_, _) => add();
            bar.Children.Add(plus);
        }
        if (extra != null) bar.Children.Add(extra);
        body.Children.Add(bar);
        var list = new StackPanel { Spacing = 1 };
        var headings = Line();
        foreach (var f in fields)
        {
            var heading = Label(f.Title);
            heading.Width = f.Width - 10;
            if (title == "Indexes" && f.Title == "Columns") ToolTip.SetTip(heading, Lang.T("Column names separated by commas, optionally followed by ASC or DESC"));
            heading.FontSize = 12;
            heading.Res(TextBlock.ForegroundProperty, "Text.Secondary");
            headings.Children.Add(heading);
        }
        list.Children.Add(headings);
        foreach (var r in rows)
        {
            var line = Line();
            bool protect = r.Value is ColumnInfo { Generated: true } || r.Value is KeyInfo k && k.Kind != KeyKind.Foreign &&
                (Lite && !r.Added && k.Sql == null || k.Fixed || original.Keys.Any(x => x.Name == k.OriginalName && (x.Kind == KeyKind.Primary || !My)));
            if (r.Value is KeyInfo { Fixed: true })
                ToolTip.SetTip(line, Lang.T("This index uses an operator class or collation. Change it in the SQL console."));
            void Tool(Button tool, Action click, bool enabled = true)
            {
                tool.IsEnabled = enabled;
                tool.Click += (_, _) => { click(); Render(); };
                line.Children.Add(tool);
            }
            AutoCompleteBox? typeBox = null;
            TextBox? precisionBox = null;
            bool syncing = false;
            CheckBox? auto = null;
            CheckBox? primary = null;
            foreach (var f in fields)
            {
                var cell = new Border { Width = f.Width };
                void Paint()
                {
                    if (r.Deleted || r.Added || f.Get(r.Value) != f.Get(r.Original))
                        cell.Res(Border.BackgroundProperty, r.Deleted ? "Row.Deleted" : r.Added ? "Row.Inserted" : "Cell.Modified");
                    else cell.ClearValue(Border.BackgroundProperty);
                }
                void Change(string v)
                {
                    if ((syncing && !f.Flag) || v == f.Get(r.Value)) return;
                    r.Value = f.Set(r.Value, v);
                    syncing = true;
                    if (Lite && f.Title == "PK" && v == "0" && auto != null) auto.IsChecked = false;
                    if (Lite && f.Title == "Auto increment" && v == "1" && primary != null) primary.IsChecked = true;
                    if (f.Title == "Type" && precisionBox != null && r.Value is ColumnInfo changed)
                        precisionBox.Text = TableDdl.Precision(changed.Type);
                    if (f.Title == "Length / precision" && typeBox != null && r.Value is ColumnInfo updated)
                        typeBox.Text = updated.Type;
                    syncing = false;
                    Paint(); Update();
                }
                string value = f.Get(r.Value);
                if (f.Flag)
                {
                    var check = new CheckBox { IsChecked = value == "1", HorizontalAlignment = HorizontalAlignment.Center };
                    if (f.Title == "PK") primary = check;
                    if (f.Title == "Auto increment") auto = check;
                    check.IsCheckedChanged += (_, _) => Change(check.IsChecked == true ? "1" : "0");
                    cell.Child = check;
                }
                else if (f.Options != null)
                {
                    var box = new AutoCompleteBox { ItemsSource = f.Options, Text = value, MinimumPrefixLength = 0, FilterMode = AutoCompleteFilterMode.Contains };
                    if (f.Title == "Type") typeBox = box;
                    box.TextChanged += (_, _) => Change(box.Text ?? "");
                    box.Background = Brushes.Transparent;
                    cell.Child = box;
                }
                else
                {
                    var box = new TextBox { Text = value, Background = Brushes.Transparent, Padding = new Thickness(5, 3) };
                    if (f.Title == "Length / precision") precisionBox = box;
                    box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Change(box.Text ?? ""); };
                    cell.Child = box;
                }
                cell.IsEnabled = !locked && !r.Deleted && !protect;
                Paint();
                line.Children.Add(cell);
            }
            if (!locked && !protect)
            {
                Tool(r.Deleted ? ButtonIcons.Tool("Revert changes", ButtonIcons.Reset) : ButtonIcons.Tool("Remove", ButtonIcons.Minus),
                    () => { if (r.Added) rows.Remove(r); else r.Deleted = !r.Deleted; });
                if (reorder)
                {
                    int i = rows.IndexOf(r);
                    void Swap(int other) => (rows[i], rows[other]) = (rows[other], rows[i]);
                    Tool(ButtonIcons.Tool("Move up", ButtonIcons.ChevronUp), () => Swap(i - 1), i > 0);
                    Tool(ButtonIcons.Tool("Move down", ButtonIcons.ChevronDown), () => Swap(i + 1), i + 1 < rows.Count);
                }
            }
            list.Children.Add(line);
        }
        body.Children.Add(new ScrollViewer
        {
            Content = list,
            AllowAutoHide = false,
            MaxHeight = title == "Columns" ? 300 : 175,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        });
    }

    internal async Task Apply()
    {
        if (!apply.IsEnabled || locked || profile.ReadOnly) return;
        var target = creating ? table with { Table = name.Text!.Trim() } : table;
        try
        {
            var sql = creating ? TableDdl.Create(profile, target, Model) : TableDdl.Alter(profile, target, original, Model);
            if (sql.Count == 0 || CanApply?.Invoke() == false) return;
            var preview = new ReviewSql(string.Join(";\n\n", sql) + ";", null);
            if (!await (Confirm?.Invoke(preview) ?? SqlPreviewDialog.Show((Window)TopLevel.GetTopLevel(this)!, Lang.T("Structure"),
                SafeModeGate.Banner(profile, target.Schema) + " · " + target.Table, preview, danger: true, enterConfirms: false,
                warning: My && sql.Count > 1 ? Lang.T("MySQL applies each statement on its own; a failure leaves earlier statements applied.") : null))) return;
            if (locked) return;
            bool done = false;
            await run(async (op, token) =>
            {
                try
                {
                    foreach (string statement in sql) op?.Add(LogKind.Statement, statement);
                    await DbWork.Run(db, () => TableDdl.Execute(db, profile, sql, token, original, target), token);
                    done = true;
                    if (!creating)
                    {
                        original = await DbWork.Run(db, () => TableStructure.Load(db, profile, target, CancellationToken.None), CancellationToken.None);
                        Revert();
                    }
                    await refresh(target, token);
                }
                catch (Exception ex)
                {
                    if (done || My)
                    {
                        try { await refresh(target, CancellationToken.None); } catch { /* Keep the DDL failure. */ }
                    }
                    error.Text = ex.Message;
                    ToolTip.SetTip(error, ex.Message);
                    throw;
                }
            });
            if (done && Created != null) await Created(target);
        }
        catch (Exception ex) { error.Text = ex.Message; }
    }
}
