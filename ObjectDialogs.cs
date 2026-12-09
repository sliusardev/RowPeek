using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace RowPeek;

/// "New schema" (PostgreSQL), "New database" (MySQL) or "Attach database file" (SQLite), with a live SQL preview.
internal sealed class SchemaDialog
{
    private readonly Profile profile;
    internal readonly Window Window;
    internal readonly TextBox name = new();
    internal readonly ComboBox? charset;
    internal readonly TextBox? file;
    internal readonly Button? browse;
    internal readonly TextBlock preview = new() { FontFamily = DataPage.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    internal readonly Button ok;

    public static SchemaDialog Create(Profile p) => new(p);

    private SchemaDialog(Profile p)
    {
        profile = p;
        var body = new StackPanel { Spacing = 12 };
        ConnectionColors.AddBanner(body, p, null);
        body.Children.Add(Dialogs.Labeled(Lang.T(p.Engine == Engine.SQLite ? "Schema alias" : p.Engine == Engine.MySQL ? "Database name" : "Schema name"), name));
        if (p.Engine == Engine.MySQL)
        {
            charset = new ComboBox { ItemsSource = SchemaOps.Charsets, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            body.Children.Add(Dialogs.Labeled(Lang.T("Character set"), charset));
            charset.SelectionChanged += (_, _) => Update();
        }
        if (p.Engine == Engine.SQLite)
        {
            file = new TextBox();
            browse = new Button { Content = Lang.T("Browse…") };
            var row = new DockPanel();
            DockPanel.SetDock(browse, Dock.Right);
            browse.Margin = new Thickness(6, 0, 0, 0);
            row.Children.Add(browse); row.Children.Add(file);
            body.Children.Add(Dialogs.Labeled(Lang.T("Database file"), row));
            file.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
            browse.Click += async (_, _) =>
            {
                var picked = await Window!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false });
                if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) file.Text = path;
            };
        }
        body.Children.Add(new StackPanel
        {
            Spacing = 5, Margin = new Thickness(0, 4, 0, 0),
            Children =
            {
                new TextBlock { Text = Lang.T("SQL preview"), Classes = { "caption" } },
                new Border { Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(4), MinHeight = 34, Child = preview }.Res(Border.BackgroundProperty, "Bg.Editor")
            }
        });
        ok = Dialogs.Action(p.Engine == Engine.SQLite ? "Attach" : "Create", true);
        var cancel = Dialogs.Action("Cancel", false);
        string title = p.Engine == Engine.SQLite ? "Attach database file" : p.Engine == Engine.MySQL ? "New database" : "New schema";
        Window = Dialogs.Shell(Lang.T(title), body, cancel, ok);
        ok.Click += (_, _) => Window.Close(Sql);
        cancel.Click += (_, _) => Window.Close(null);
        name.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
        Window.Opened += (_, _) => name.Focus();
        Update();
    }

    public string? Sql
    {
        get
        {
            string n = name.Text?.Trim() ?? "";
            if (n.Length == 0) return null;
            if (profile.Engine == Engine.SQLite)
                return (file!.Text?.Trim() ?? "") is { Length: > 0 } f ? SchemaOps.Attach(profile, f, n) : null;
            return SchemaOps.CreateSchema(profile, n, charset?.SelectedItem as string ?? "utf8mb4");
        }
    }

    private void Update()
    {
        preview.Text = Sql ?? "";
        ok.IsEnabled = Sql != null;
    }

    public Task<string?> Show(Window owner) => Window.ShowDialog<string?>(owner);
}

internal enum DropKind { DropTables, TruncateTables, DropSchema }

internal sealed record DropTarget(string Label, SchemaOps.RowInfo Rows);

/// Confirms dropping or emptying tables or a schema. When data would be lost the action is enabled only after
/// the user types the object name (or the number of tables), like GitHub's repository deletion.
internal sealed class DropDialog
{
    private readonly Profile profile;
    private readonly DropKind kind;
    private readonly string? schema;
    private readonly IReadOnlyList<TableName> tables;
    internal readonly Window Window;
    internal readonly TextBox? confirm;
    internal readonly CheckBox? option;
    internal readonly TextBlock preview = new() { FontFamily = DataPage.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    internal readonly Button ok;
    internal readonly TextBlock? summary;
    internal readonly Button sqlToggle;
    internal bool SqlShown => sqlToggle.Parent is Panel { Children: [_, { IsVisible: true }] };
    public string Expected { get; }

    public DropDialog(Profile p, DropKind kind, string? schema, IReadOnlyList<TableName> tables, IReadOnlyList<DropTarget> targets, IReadOnlyList<string> unsaved, bool qualify = false)
    {
        profile = p; this.kind = kind; this.schema = schema; this.tables = tables;
        Expected = kind == DropKind.DropSchema ? schema! : tables.Count == 1 ? (qualify ? $"{tables[0].Schema}.{tables[0].Table}" : tables[0].Table) : tables.Count.ToString();
        var body = new StackPanel { Spacing = 10 };
        ConnectionColors.AddBanner(body, p, schema ?? tables.FirstOrDefault()?.Schema);
        string question = kind switch
        {
            DropKind.DropSchema => Lang.T("Drop schema {0} and everything in it?", schema!),
            DropKind.TruncateTables => Lang.T("Delete all rows from {0} table(s)?", tables.Count),
            _ => Lang.T("Drop {0} table(s)?", tables.Count)
        };
        body.Children.Add(new TextBlock { Text = question, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (kind != DropKind.DropSchema && targets.Count > 1)
        {
            int full = targets.Count(t => t.Rows.Any);
            long rows = targets.Where(t => t.Rows.Any).Sum(t => t.Rows.Estimate ?? 0);
            summary = new TextBlock
            {
                Text = full == 0 ? Lang.T("All of them are empty.") : Lang.T("{0} of them hold data · ≈ {1:N0} rows in total", full, rows),
                FontSize = 12, TextWrapping = TextWrapping.Wrap
            }.Res(TextBlock.ForegroundProperty, full == 0 ? "Text.Secondary" : "Text.Warning");
            body.Children.Add(summary);
        }
        // Name on the left, what is lost on the right; tables with data in the warning colour.
        var list = new StackPanel { Spacing = 3 };
        foreach (var t in targets)
        {
            string loss = kind == DropKind.DropSchema
                ? Lang.T("{0:N0} tables", t.Rows.Estimate ?? 0)
                : !t.Rows.Any ? Lang.T("empty") : t.Rows.Estimate is { } n ? Lang.T("≈ {0:N0} rows", n) : Lang.T("has rows");
            string tone = t.Rows.Any ? "Text.Warning" : "Text.Muted";
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            row.Children.Add(new TextBlock { Text = t.Label, FontFamily = DataPage.Mono, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis }
                .Res(TextBlock.ForegroundProperty, t.Rows.Any ? "Text.Primary" : "Text.Secondary"));
            var amount = new TextBlock { Text = loss, FontSize = 12 }.Res(TextBlock.ForegroundProperty, tone);
            Grid.SetColumn(amount, 1);
            row.Children.Add(amount);
            list.Children.Add(row);
        }
        body.Children.Add(new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 6),
            Child = new ScrollViewer { MaxHeight = 150, Content = list }
        }.Res(Border.BorderBrushProperty, "Border.Divider"));
        foreach (var label in unsaved)
            body.Children.Add(new TextBlock { Text = Lang.T("Unsaved changes in {0} will be lost.", label), TextWrapping = TextWrapping.Wrap }
                .Res(TextBlock.ForegroundProperty, "Text.Error"));
        if (p.Engine == Engine.PostgreSQL && kind != DropKind.TruncateTables)
            option = new CheckBox { Content = Lang.T("CASCADE: also drop dependent objects") };
        else if (p.Engine == Engine.PostgreSQL)
            option = new CheckBox { Content = Lang.T("RESTART IDENTITY: reset sequences") };
        if (option != null) { body.Children.Add(option); option.IsCheckedChanged += (_, _) => Update(); }
        if (targets.Any(t => t.Rows.Any))
        {
            confirm = new TextBox();
            var group = Dialogs.Labeled(Lang.T("Type {0} to confirm", Expected), confirm);
            group.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(group);
            confirm.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
        }
        // The SQL scrolls, and a long script (a statement per table of a schema) starts folded.
        var code = new Border
        {
            Padding = new Thickness(8), CornerRadius = new CornerRadius(4), Child = new ScrollViewer { MaxHeight = 140, Content = preview }
        }.Res(Border.BackgroundProperty, "Bg.Editor");
        int count = Statements.Count;
        code.IsVisible = count <= 6;
        string sqlLabel = Lang.T("SQL · {0} statement(s)", count);
        sqlToggle = new Button { Classes = { "disclosure" } };
        void Label() => sqlToggle.Content = (code.IsVisible ? "▾  " : "▸  ") + sqlLabel;
        Label();
        sqlToggle.Click += (_, _) => { code.IsVisible = !code.IsVisible; Label(); };
        body.Children.Add(new StackPanel { Spacing = 4, Children = { sqlToggle, code } });
        ok = Dialogs.Action(kind == DropKind.TruncateTables ? "Delete rows" : "Drop", true, danger: true);
        var cancel = Dialogs.Action("Cancel", false);
        Window = Dialogs.Shell(Lang.T(kind == DropKind.TruncateTables ? "Empty tables" : kind == DropKind.DropSchema ? "Drop schema" : "Drop tables"), body, cancel, ok);
        Window.Width = 480;
        ok.Click += (_, _) => Window.Close(Statements);
        cancel.Click += (_, _) => Window.Close(null);
        Window.Opened += (_, _) => (confirm as Control ?? cancel).Focus();
        Update();
    }

    public IReadOnlyList<string> Statements
    {
        get
        {
            bool flag = option?.IsChecked == true;
            return kind switch
            {
                DropKind.DropSchema => [SchemaOps.DropSchema(profile, schema!, flag)],
                DropKind.TruncateTables => SchemaOps.Truncate(profile, tables, flag),
                _ => SchemaOps.DropTables(profile, tables, flag)
            };
        }
    }

    private void Update()
    {
        preview.Text = string.Join(";\n", Statements) + ";";
        ok.IsEnabled = confirm == null || confirm.Text?.Trim() == Expected;
    }

    public Task<IReadOnlyList<string>?> Show(Window owner) => Window.ShowDialog<IReadOnlyList<string>?>(owner);
}

/// Settings of one database (MySQL, SQLite) or schema (PostgreSQL), kept in the connection profile.
internal sealed class SchemaSettingsDialog
{
    internal readonly Window Window;
    internal readonly CheckBox readOnly;
    internal readonly TextBlock note;
    internal readonly Button ok;

    public SchemaSettingsDialog(Profile p, string schema, int tables)
    {
        var body = new StackPanel { Spacing = 10 };
        var title = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Text = schema };
        var where = new TextBlock { FontSize = 12, Classes = { "muted" }, TextTrimming = TextTrimming.CharacterEllipsis,
            Text = $"{p.Name} · {(p.Engine == Engine.SQLite ? Path.GetFileName(p.Database) : $"{p.Host}:{p.Port}")} · {Lang.T("{0} tables", tables)}" };
        body.Children.Add(new StackPanel { Spacing = 2, Children = { title, where } });
        body.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 2) }.Res(Border.BackgroundProperty, "Border.Divider"));
        readOnly = new CheckBox { Content = Lang.T("Read-only"), IsChecked = p.IsReadOnly(schema), IsEnabled = !p.ReadOnly };
        note = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(26, -6, 0, 0), Classes = { "muted" },
            Text = p.ReadOnly
                ? Lang.T("The whole connection is read-only. Change it in the connection settings.")
                : Lang.T("Its tables cannot be edited, emptied, dropped or imported into from RowPeek. SQL typed in the console is not checked: for full protection make the whole connection read-only.")
        };
        body.Children.Add(readOnly);
        body.Children.Add(note);
        ok = Dialogs.Action("Save", true);
        var cancel = Dialogs.Action("Cancel", false);
        Window = Dialogs.Shell(Lang.T("Database settings"), body, cancel, ok);
        ok.IsEnabled = !p.ReadOnly;
        ok.Click += (_, _) => Window.Close(readOnly.IsChecked == true);
        cancel.Click += (_, _) => Window.Close(null);
    }

    public Task<bool?> Show(Window owner) => Window.ShowDialog<bool?>(owner);
}
