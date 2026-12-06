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
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = Lang.T(p.Engine == Engine.SQLite ? "Schema alias" : p.Engine == Engine.MySQL ? "Database name" : "Schema name") });
        body.Children.Add(name);
        if (p.Engine == Engine.MySQL)
        {
            charset = new ComboBox { ItemsSource = SchemaOps.Charsets, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            body.Children.Add(new TextBlock { Text = Lang.T("Character set") });
            body.Children.Add(charset);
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
            body.Children.Add(new TextBlock { Text = Lang.T("Database file") });
            body.Children.Add(row);
            file.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
            browse.Click += async (_, _) =>
            {
                var picked = await Window!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false });
                if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) file.Text = path;
            };
        }
        body.Children.Add(new TextBlock { Text = Lang.T("SQL preview"), Margin = new Thickness(0, 6, 0, 0), Classes = { "caption" } });
        body.Children.Add(new Border { Padding = new Thickness(8), Child = preview }.Res(Border.BackgroundProperty, "Bg.Editor"));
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
    public string Expected { get; }

    public DropDialog(Profile p, DropKind kind, string? schema, IReadOnlyList<TableName> tables, IReadOnlyList<DropTarget> targets, IReadOnlyList<string> unsaved, bool qualify = false)
    {
        profile = p; this.kind = kind; this.schema = schema; this.tables = tables;
        Expected = kind == DropKind.DropSchema ? schema! : tables.Count == 1 ? (qualify ? $"{tables[0].Schema}.{tables[0].Table}" : tables[0].Table) : tables.Count.ToString();
        var body = new StackPanel { Spacing = 8 };
        string question = kind switch
        {
            DropKind.DropSchema => Lang.T("Drop schema {0} and everything in it?", schema!),
            DropKind.TruncateTables => Lang.T("Delete all rows from {0} table(s)?", tables.Count),
            _ => Lang.T("Drop {0} table(s)?", tables.Count)
        };
        body.Children.Add(new TextBlock { Text = question, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        var list = new StackPanel { Spacing = 2 };
        foreach (var t in targets)
        {
            string loss = kind == DropKind.DropSchema
                ? Lang.T("{0:N0} tables", t.Rows.Estimate ?? 0)
                : !t.Rows.Any ? Lang.T("empty") : t.Rows.Estimate is { } n ? Lang.T("≈ {0:N0} rows", n) : Lang.T("has rows");
            var line = new TextBlock { Text = $"{t.Label} — {loss}", FontFamily = DataPage.Mono, FontSize = 12 };
            line.Res(TextBlock.ForegroundProperty, t.Rows.Any ? "Text.Warning" : "Text.Secondary");
            list.Children.Add(line);
        }
        body.Children.Add(new ScrollViewer { MaxHeight = 160, Content = list });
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
            body.Children.Add(new TextBlock { Text = Lang.T("Type {0} to confirm", Expected), Margin = new Thickness(0, 6, 0, 0) });
            body.Children.Add(confirm);
            confirm.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
        }
        body.Children.Add(new Border { Padding = new Thickness(8), Child = preview }.Res(Border.BackgroundProperty, "Bg.Editor"));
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
                DropKind.TruncateTables => tables.Select(t => SchemaOps.Truncate(profile, t, flag)).ToList(),
                _ => tables.Select(t => SchemaOps.DropTable(profile, t, flag)).ToList()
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
