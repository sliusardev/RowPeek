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
    private readonly StackPanel fullPanel = new() { Spacing = 8 }, dataPanel = new() { Spacing = 8 };
    internal readonly Button ok;
    internal Task? ScanTask { get; private set; }

    public ImportDialog(Profile p, IReadOnlyList<string> schemas, string? selected, IReadOnlyList<TableName> tables)
    {
        profile = p;
        this.tables = tables;
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = Lang.T("SQL file") });
        var row = new DockPanel();
        browse.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(file);
        body.Children.Add(row);
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { full, dataOnly } });

        bool sqlite = p.Engine == Engine.SQLite;
        schema.ItemsSource = sqlite ? new[] { "main" } : schemas;
        schema.SelectedIndex = sqlite ? 0 : Math.Max(0, schemas.ToList().FindIndex(s => selected != null && SchemaOps.SameSchema(p.Engine, s, selected)));
        schema.IsEnabled = !sqlite;
        fullPanel.Children.Add(new TextBlock { Text = Lang.T(p.Engine == Engine.MySQL ? "Database" : "Schema") });
        fullPanel.Children.Add(schema);
        fullPanel.Children.Add(ignoreUse);
        body.Children.Add(fullPanel);

        source.ItemTemplate = new FuncDataTemplate<DumpTableStats>((t, _) => new TextBlock
        {
            Text = t == null ? "" : t.Rows > 0 ? Lang.T("{0} — {1:N0} rows", t.Table, t.Rows) : Lang.T("{0} — {1:N0} statements", t.Table, t.Statements)
        });
        target.ItemsSource = tables;
        target.ItemTemplate = new FuncDataTemplate<TableName>((t, _) => new TextBlock { Text = t == null ? "" : $"{t.Schema}.{t.Table}" });
        dataPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { scan, scanStatus } });
        dataPanel.Children.Add(new TextBlock { Text = Lang.T("Table in the file") });
        dataPanel.Children.Add(source);
        dataPanel.Children.Add(new TextBlock { Text = Lang.T("Existing table to fill") });
        dataPanel.Children.Add(target);
        dataPanel.IsVisible = false;
        body.Children.Add(dataPanel);

        body.Children.Add(continueOnError);
        body.Children.Add(disableKeys);
        body.Children.Add(writeLog);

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
        writeLog.Content = Lang.T("Write the full log to {0}", System.IO.Path.GetFileName(DumpImporter.LogFileFor(Path.Length > 0 ? Path : "dump.sql")));
        ok.IsEnabled = Request != null;
    }

    public Task<ImportRequest?> Show(Window owner) => Window.ShowDialog<ImportRequest?>(owner);
}
