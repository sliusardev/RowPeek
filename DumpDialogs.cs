using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace RowPeek;

internal sealed record ImportRequest(string Path, ImportOptions Options);

/// "Run SQL file": a full dump into a schema, or the rows of one dumped table into an existing table.
internal sealed class ImportDialog
{
    private readonly Profile profile;
    private readonly IReadOnlyList<TableName> tables;
    private CancellationTokenSource? scanning;
    private bool scanBusy;
    internal readonly Window Window;
    internal readonly TextBox file = new();
    internal readonly Button browse = new() { Content = Lang.T("Browse…") };
    internal readonly RadioButton full = new() { GroupName = "mode", IsChecked = true, Content = Lang.T("Full dump") };
    internal readonly RadioButton dataOnly = new() { GroupName = "mode", Content = Lang.T("Only data, into an existing table") };
    internal readonly ComboBox schema = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly CheckBox ignoreUse = new() { IsChecked = true, Content = Lang.T("Ignore USE and \\connect in the file") };
    internal readonly CheckBox continueOnError = new() { Content = Lang.T("Continue after errors") };
    internal readonly CheckBox disableKeys = new() { IsChecked = true, Content = Lang.T("Turn off foreign key checks during the import") };
    internal readonly CheckBox writeLog = new();
    internal readonly Button scan = new() { Content = Lang.T("Scan file") };
    internal readonly TextBlock scanStatus = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };
    internal readonly ComboBox source = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly ComboBox target = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel fullPanel = new() { Spacing = 10 }, dataPanel = new() { Spacing = 12 };
    internal readonly Button ok;
    internal Task? ScanTask { get; private set; }

    public ImportDialog(Profile p, IReadOnlyList<string> schemas, string? selected, IReadOnlyList<TableName> tables)
    {
        profile = p;
        this.tables = tables;
        var body = new StackPanel { Spacing = 12 };
        ConnectionColors.AddBanner(body, p, selected);
        var row = new DockPanel();
        browse.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(file);
        body.Children.Add(Dialogs.Labeled(Lang.T("SQL file"), row));
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { full, dataOnly } });

        bool sqlite = p.Engine == Engine.SQLite;
        schema.ItemsSource = sqlite ? new[] { "main" } : schemas;
        schema.SelectedIndex = sqlite ? 0 : Math.Max(0, schemas.ToList().FindIndex(s => selected != null && SchemaOps.SameSchema(p.Engine, s, selected)));
        schema.IsEnabled = !sqlite;
        fullPanel.Children.Add(Dialogs.Labeled(Lang.T(p.Engine == Engine.MySQL ? "Database" : "Schema"), schema));
        fullPanel.Children.Add(ignoreUse);
        body.Children.Add(fullPanel);

        source.ItemTemplate = new FuncDataTemplate<DumpTableStats>((t, _) => new TextBlock
        {
            Text = t == null ? "" : t.Rows > 0 ? Lang.T("{0} — {1:N0} rows", t.Table, t.Rows) : Lang.T("{0} — {1:N0} statements", t.Table, t.Statements)
        });
        target.ItemsSource = tables;
        target.ItemTemplate = new FuncDataTemplate<TableName>((t, _) => new TextBlock { Text = t == null ? "" : $"{t.Schema}.{t.Table}" });
        dataPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { scan, scanStatus } });
        dataPanel.Children.Add(Dialogs.Labeled(Lang.T("Table in the file"), source));
        dataPanel.Children.Add(Dialogs.Labeled(Lang.T("Existing table to fill"), target));
        dataPanel.IsVisible = false;
        body.Children.Add(dataPanel);

        body.Children.Add(new StackPanel { Spacing = 2, Children = { continueOnError, disableKeys, writeLog } });

        ok = Dialogs.Action("Run", true);
        var cancel = Dialogs.Action("Cancel", false);
        Window = Dialogs.Shell(Lang.T("Run SQL file"), body, cancel, ok);
        Window.Width = 520;
        ok.Click += (_, _) => Window.Close(Request);
        cancel.Click += (_, _) => Window.Close(null);
        Window.Closed += (_, _) => scanning?.Cancel();
        browse.Click += async (_, _) =>
        {
            var picked = await Window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(Lang.T("SQL dumps")) { Patterns = ["*.sql", "*.sql.gz", "*.gz"] }, FilePickerFileTypes.All]
            });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) file.Text = path;
        };
        file.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            scanning?.Cancel();
            source.ItemsSource = Array.Empty<DumpTableStats>();
            scanStatus.Text = "";
            Update();
        };
        foreach (var mode in new[] { full, dataOnly }) mode.IsCheckedChanged += (_, _) => Update();
        foreach (var box in new[] { ignoreUse, continueOnError, disableKeys, writeLog }) box.IsCheckedChanged += (_, _) => Update();
        schema.SelectionChanged += (_, _) => Update();
        target.SelectionChanged += (_, _) => Update();
        source.SelectionChanged += (_, _) =>
        {
            if (source.SelectedItem is DumpTableStats s)
            {
                string name = s.Table.Contains('.') ? s.Table[(s.Table.LastIndexOf('.') + 1)..] : s.Table;
                target.SelectedItem = tables.FirstOrDefault(t => SchemaOps.SameSchema(p.Engine, t.Table, name)) ?? target.SelectedItem;
            }
            Update();
        };
        scan.Click += (_, _) => ScanTask = Scan();
        Update();
    }

    private string Path => file.Text?.Trim() ?? "";

    private async Task Scan()
    {
        scanning?.Cancel();
        var cts = scanning = new CancellationTokenSource();
        string path = Path;
        scanBusy = true;
        Update();
        scanStatus.Text = Lang.T("Scanning… {0:P0}", 0.0);
        scanStatus.Res(TextBlock.ForegroundProperty, "Text.Secondary");
        try
        {
            var found = await Task.Run(() => DumpSql.Scan(path, profile.Engine,
                f => Dispatcher.UIThread.Post(() => { if (!cts.IsCancellationRequested) scanStatus.Text = Lang.T("Scanning… {0:P0}", f); }),
                cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            source.ItemsSource = found;
            source.SelectedIndex = found.Count > 0 ? 0 : -1;
            scanStatus.Text = found.Count > 0 ? Lang.T("{0:N0} tables with data", found.Count) : Lang.T("No table data found in this file.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            scanStatus.Text = ex.Message;
            scanStatus.Res(TextBlock.ForegroundProperty, "Text.Error");
        }
        finally
        {
            scanBusy = false;
            Update();
        }
    }

    public ImportRequest? Request
    {
        get
        {
            if (Path.Length == 0) return null;
            bool keys = disableKeys.IsChecked == true, cont = continueOnError.IsChecked == true, log = writeLog.IsChecked == true;
            if (full.IsChecked == true)
                return new ImportRequest(Path, new ImportOptions(ImportMode.Full, profile.Engine == Engine.SQLite ? null : schema.SelectedItem as string,
                    ignoreUse.IsChecked == true, cont, keys, log));
            if (source.SelectedItem is not DumpTableStats s || target.SelectedItem is not TableName t) return null;
            return new ImportRequest(Path, new ImportOptions(ImportMode.DataOnly, null, true, cont, keys, log, s.Table, t));
        }
    }

    private void Update()
    {
        fullPanel.IsVisible = full.IsChecked == true;
        dataPanel.IsVisible = dataOnly.IsChecked == true;
        scan.IsEnabled = Path.Length > 0 && !scanBusy;
        writeLog.Content = Dialogs.Plain(Lang.T("Write the full log to {0}", System.IO.Path.GetFileName(DumpImporter.LogFileFor(Path.Length > 0 ? Path : "dump.sql"))));
        ok.IsEnabled = Request != null;
    }

    public Task<ImportRequest?> Show(Window owner) => Window.ShowDialog<ImportRequest?>(owner);
}

internal sealed record ExportRequest(string Target, ExportOptions Options);

/// The export options a main window remembers between runs of the dialog (not the tables or the target).
internal sealed record ExportChoices(int Content, bool DropTables, int Insert, string Rows, bool FilePerTable, bool Compress, bool Extras,
    string Folder = "");

/// "Export dump": which tables (checkboxes with a filter), what to write and where.
internal sealed class ExportDialog
{
    private readonly Profile profile;
    private readonly IReadOnlyList<TableName> tables;
    private readonly IReadOnlyList<string> extrasSchemas;
    internal readonly Window Window;
    internal readonly TextBox filter = new() { Watermark = Lang.T("Filter tables") };
    internal readonly IReadOnlyDictionary<TableName, CheckBox> checks;
    internal readonly Button selectAll = new() { Content = Lang.T("Select all") };
    internal readonly Button selectNone = new() { Content = Lang.T("Select none") };
    internal readonly ComboBox content = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly CheckBox dropTables = new() { IsChecked = true, Content = Lang.T("Drop tables before creating them") };
    internal readonly ComboBox insert = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly TextBox rows = new() { Text = "1000", Width = 110 };
    internal readonly CheckBox filePerTable = new() { Content = Lang.T("A file per table, into a folder") };
    internal readonly CheckBox compress = new() { Content = Lang.T("Compress with gzip (.gz)") };
    internal readonly CheckBox extras = new() { IsChecked = true };
    internal readonly TextBox folder = new();
    internal readonly Button browse = new() { Content = Lang.T("Choose folder…") };
    internal readonly TextBox fileName = new();
    private readonly StackPanel fileNamePanel = new() { Spacing = 8 };
    internal readonly TextBlock pathHint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    internal readonly Button ok;

    public ExportDialog(Profile p, IReadOnlyList<TableName> tables, IReadOnlyCollection<TableName> selected,
        IReadOnlyList<string> extrasSchemas, bool qualifyLabels, ExportChoices? remembered = null)
    {
        profile = p;
        this.tables = tables;
        this.extrasSchemas = extrasSchemas;
        var body = new StackPanel { Spacing = 12 };

        var tools = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(6, 0, 0, 0), Children = { selectAll, selectNone } };
        DockPanel.SetDock(buttons, Dock.Right);
        tools.Children.Add(buttons);
        tools.Children.Add(filter);
        var tablesGroup = Dialogs.Labeled(Lang.T("Tables"), tools);
        body.Children.Add(tablesGroup);
        var list = new StackPanel { Spacing = 2 };
        var map = new Dictionary<TableName, CheckBox>();
        foreach (var t in tables)
        {
            var box = new CheckBox { Content = Dialogs.Plain(qualifyLabels ? $"{t.Schema}.{t.Table}" : t.Table), IsChecked = selected.Contains(t) };
            box.IsCheckedChanged += (_, _) => Update();
            map[t] = box;
            list.Children.Add(box);
        }
        checks = map;
        tablesGroup.Children.Add(new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 4), Height = 200,
            Child = new ScrollViewer { Content = list }
        }.Res(Border.BorderBrushProperty, "Border.Divider"));

        content.ItemsSource = new[] { Lang.T("Structure and data"), Lang.T("Structure only"), Lang.T("Data only") };
        content.SelectedIndex = 0;
        insert.ItemsSource = new[]
        {
            "INSERT",
            p.Engine switch { Engine.MySQL => "INSERT IGNORE", Engine.SQLite => "INSERT OR IGNORE", _ => "INSERT … ON CONFLICT DO NOTHING" }
        };
        insert.SelectedIndex = 0;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), RowSpacing = 8, ColumnSpacing = 12 };
        void Cell(Control c, int row, int column)
        {
            Grid.SetRow(c, row);
            Grid.SetColumn(c, column);
            if (c is TextBlock) c.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(c);
        }
        Cell(new TextBlock { Text = Lang.T("Content") }, 0, 0);
        Cell(content, 0, 1);
        Cell(new TextBlock { Text = Lang.T("Statements") }, 1, 0);
        Cell(insert, 1, 1);
        Cell(new TextBlock { Text = Lang.T("Rows per INSERT") }, 2, 0);
        Cell(rows, 2, 1);
        rows.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(grid);
        var choices = new StackPanel { Spacing = 2, Children = { dropTables, extras, filePerTable, compress } };
        body.Children.Add(choices);
        extras.Content = p.Engine switch
        {
            Engine.MySQL => Lang.T("Views, triggers, procedures and functions"),
            Engine.PostgreSQL => Lang.T("Views, types and sequences"),
            _ => Lang.T("Views")
        };
        extras.IsVisible = extrasSchemas.Count > 0;
        var row = new DockPanel();
        browse.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(folder);
        body.Children.Add(Dialogs.Labeled(Lang.T("Folder"), row));
        fileNamePanel.Spacing = 5;
        fileNamePanel.Children.Add(new TextBlock { Text = Lang.T("File name") });
        fileNamePanel.Children.Add(fileName);
        body.Children.Add(fileNamePanel);
        pathHint.Res(TextBlock.ForegroundProperty, "Text.Muted");
        pathHint.Margin = new Thickness(0, -6, 0, 0);
        body.Children.Add(pathHint);

        ok = Dialogs.Action("Export", true);
        var cancel = Dialogs.Action("Cancel", false);
        Window = Dialogs.Shell(Lang.T("Export dump"), body, cancel, ok);
        Window.Width = 520;
        ok.Click += (_, _) => Window.Close(Request);
        cancel.Click += (_, _) => Window.Close(null);
        if (remembered != null)
        {
            content.SelectedIndex = Math.Clamp(remembered.Content, 0, 2);
            dropTables.IsChecked = remembered.DropTables;
            insert.SelectedIndex = Math.Clamp(remembered.Insert, 0, 1);
            rows.Text = remembered.Rows;
            filePerTable.IsChecked = remembered.FilePerTable;
            compress.IsChecked = remembered.Compress;
            extras.IsChecked = remembered.Extras;
        }
        folder.Text = remembered is { Folder.Length: > 0 } ? remembered.Folder : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string stem = p.Engine == Engine.SQLite ? System.IO.Path.GetFileNameWithoutExtension(p.Database) : p.Database is { Length: > 0 } d ? d : p.Name;
        fileName.Text = $"{stem}_{DateTime.Now:yyyy-MM-dd}" + Extension;
        browse.Click += async (_, _) => await Browse();
        filter.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Filter(); };
        selectAll.Click += (_, _) => SetVisible(true);
        selectNone.Click += (_, _) => SetVisible(false);
        compress.IsCheckedChanged += (_, _) => FixExtension();
        foreach (var box in new[] { folder, fileName, rows })
            box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
        content.SelectionChanged += (_, _) => Update();
        insert.SelectionChanged += (_, _) => Update();
        foreach (var box in new[] { dropTables, filePerTable, compress, extras }) box.IsCheckedChanged += (_, _) => Update();
        Update();
    }

    private string Extension => compress.IsChecked == true ? ".sql.gz" : ".sql";

    /// The folder for a file per table, or the folder joined with the file name; empty while either is missing.
    private string Target
    {
        get
        {
            string dir = folder.Text?.Trim() ?? "", name = fileName.Text?.Trim() ?? "";
            if (dir.Length == 0) return "";
            if (filePerTable.IsChecked == true) return dir;
            if (name.Length == 0 || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) return "";
            return System.IO.Path.Combine(dir, name);
        }
    }

    /// Keeps the file name's extension in step with the gzip box (a name with another extension is left alone).
    private void FixExtension()
    {
        string name = fileName.Text?.Trim() ?? "";
        string? bare = name.EndsWith(".sql.gz", StringComparison.OrdinalIgnoreCase) ? name[..^7]
            : name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? name[..^4] : null;
        if (bare != null) fileName.Text = bare + Extension;
    }

    private void Filter()
    {
        string text = filter.Text?.Trim() ?? "";
        foreach (var (t, box) in checks)
            box.IsVisible = text.Length == 0 || ((TextBlock)box.Content!).Text!.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    private void SetVisible(bool value)
    {
        foreach (var box in checks.Values.Where(b => b.IsVisible)) box.IsChecked = value;
    }

    private async Task Browse()
    {
        var start = folder.Text?.Trim() is { Length: > 0 } dir && Directory.Exists(dir) ? await Window.StorageProvider.TryGetFolderFromPathAsync(dir) : null;
        var folders = await Window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { AllowMultiple = false, SuggestedStartLocation = start });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) folder.Text = path;
    }

    private int? RowsPerInsert => int.TryParse(rows.Text?.Trim(), out int n) && n is >= 1 and <= 100_000 ? n : null;

    public ExportRequest? Request
    {
        get
        {
            var picked = tables.Where(t => checks[t].IsChecked == true).ToList();
            if (picked.Count == 0 || Target.Length == 0 || RowsPerInsert is not { } perInsert) return null;
            var kind = content.SelectedIndex switch { 1 => ExportContent.StructureOnly, 2 => ExportContent.DataOnly, _ => ExportContent.StructureAndData };
            return new ExportRequest(Target, new ExportOptions(picked, kind, dropTables.IsChecked == true,
                insert.SelectedIndex == 1 ? InsertStyle.IgnoreDuplicates : InsertStyle.Plain, perInsert,
                filePerTable.IsChecked == true, compress.IsChecked == true,
                extras.IsVisible && extras.IsChecked == true ? extrasSchemas : null));
        }
    }

    /// The current options, for the next run of the dialog.
    public ExportChoices Choices => new(content.SelectedIndex, dropTables.IsChecked == true, insert.SelectedIndex, rows.Text?.Trim() ?? "",
        filePerTable.IsChecked == true, compress.IsChecked == true, extras.IsChecked == true, folder.Text?.Trim() ?? "");

    private void Update()
    {
        dropTables.IsEnabled = content.SelectedIndex != 2;
        bool perTable = filePerTable.IsChecked == true;
        fileNamePanel.IsVisible = !perTable;
        string target = Target;
        pathHint.Text = target.Length == 0 ? ""
            : perTable ? Lang.T("One file per table will be written into: {0}", target)
            : File.Exists(target) ? Lang.T("Will be written to: {0} (the file exists and will be replaced)", target)
            : Lang.T("Will be written to: {0}", target);
        ok.IsEnabled = Request != null;
    }

    public Task<ExportRequest?> Show(Window owner) => Window.ShowDialog<ExportRequest?>(owner);
}
