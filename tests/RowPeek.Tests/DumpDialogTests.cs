using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Controls;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpDialogTests
{
    private static readonly Profile Pg = new(Guid.NewGuid(), "pg", Engine.PostgreSQL, "h", 5432, "u", "d", false);
    private static readonly Profile Lite = new(Guid.NewGuid(), "lite", Engine.SQLite, "", 0, "", "x.db", false);

    private static string TempDump(string sql)
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        File.WriteAllText(file, sql);
        return file;
    }

    [AvaloniaFact]
    public void Full_import_needs_a_file_and_carries_the_options()
    {
        var d = new ImportDialog(Pg, ["public", "sales"], "sales", []);
        Assert.False(d.ok.IsEnabled);
        Assert.Equal("sales", d.schema.SelectedItem);
        d.file.Text = "C:/dumps/shop.sql";
        d.continueOnError.IsChecked = true;
        d.writeLog.IsChecked = true;
        Assert.True(d.ok.IsEnabled);
        var r = d.Request!;
        Assert.Equal("C:/dumps/shop.sql", r.Path);
        Assert.Equal(new ImportOptions(ImportMode.Full, "sales", IgnoreUse: true, ContinueOnError: true, DisableForeignKeys: true, WriteLogFile: true), r.Options);
    }

    [AvaloniaFact]
    public void Sqlite_imports_into_main_only()
    {
        var d = new ImportDialog(Lite, ["main", "aux"], "aux", []);
        Assert.False(d.schema.IsEnabled);
        d.file.Text = "a.sql";
        Assert.Null(d.Request!.Options.Schema);
    }

    [AvaloniaFact]
    public async Task Data_only_needs_a_scanned_source_and_a_target()
    {
        string file = TempDump("INSERT INTO `orders` VALUES (1);\nINSERT INTO `items` VALUES (2);\n");
        try
        {
            var mysql = Pg with { Engine = Engine.MySQL };
            var d = new ImportDialog(mysql, ["shop"], "shop", [new TableName("shop", "Items"), new TableName("shop", "users")]);
            d.file.Text = file;
            d.dataOnly.IsChecked = true;
            Assert.False(d.ok.IsEnabled);
            d.scan.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await d.ScanTask!;
            Dispatcher.UIThread.RunJobs();
            var found = d.source.ItemsSource!.Cast<DumpTableStats>().Select(t => t.Table).ToList();
            Assert.Equal(["orders", "items"], found);
            d.source.SelectedIndex = 1;
            Assert.Equal(new TableName("shop", "Items"), d.target.SelectedItem);
            Assert.True(d.ok.IsEnabled);
            Assert.Equal(new ImportOptions(ImportMode.DataOnly, null, true, false, true, false, "items", new TableName("shop", "Items")), d.Request!.Options);

            d.file.Text = file + ".other";
            Assert.Empty(d.source.ItemsSource!.Cast<object>());
            Assert.False(d.ok.IsEnabled);
        }
        finally { File.Delete(file); }
    }

    private static readonly TableName A = new("public", "alpha"), B = new("public", "beta"), C = new("sales", "Alpaca");

    private static ExportDialog Export(IReadOnlyCollection<TableName>? selected = null, IReadOnlyList<string>? extras = null) =>
        new(Pg, [A, B, C], selected ?? [B], extras ?? ["public"], true);

    private static List<TableName> Checked(ExportDialog d) => d.checks.Where(c => c.Value.IsChecked == true).Select(c => c.Key).ToList();

    [AvaloniaFact]
    public void Export_checks_the_preselected_tables()
    {
        var d = Export([C, B]);
        Assert.Equal([B, C], Checked(d));
        Assert.Equal("1000", d.rows.Text);
        Assert.True(d.extras.IsVisible);
        Assert.True(d.extras.IsChecked);
        Assert.Equal("sales.Alpaca", ((TextBlock)d.checks[C].Content!).Text);
    }

    [AvaloniaFact]
    public void Export_filter_and_none_touch_only_visible_rows()
    {
        var d = Export([A, B, C]);
        d.filter.Text = "ALP";
        Assert.True(d.checks[A].IsVisible);
        Assert.False(d.checks[B].IsVisible);
        Assert.True(d.checks[C].IsVisible);
        d.selectNone.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal([B], Checked(d));
        d.selectAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal([A, B, C], Checked(d));
        d.filter.Text = "";
        Assert.True(d.checks[B].IsVisible);
    }

    [AvaloniaFact]
    public void Export_needs_a_target_tables_and_a_valid_row_count()
    {
        var d = Export();
        Assert.True(d.ok.IsEnabled); // a folder and a file name are offered from the start
        d.folder.Text = "";
        Assert.False(d.ok.IsEnabled);
        d.folder.Text = "C:/dumps";
        d.fileName.Text = "";
        Assert.False(d.ok.IsEnabled);
        d.fileName.Text = "bad|name.sql";
        Assert.False(d.ok.IsEnabled);
        d.fileName.Text = "shop.sql";
        Assert.True(d.ok.IsEnabled);
        d.rows.Text = "0";
        Assert.False(d.ok.IsEnabled);
        d.rows.Text = "100001";
        Assert.False(d.ok.IsEnabled);
        d.rows.Text = "500";
        Assert.True(d.ok.IsEnabled);
        d.checks[B].IsChecked = false;
        Assert.False(d.ok.IsEnabled);
        Assert.Null(d.Request);
    }

    [AvaloniaFact]
    public void Export_request_carries_every_option()
    {
        var d = Export([A, C]);
        d.folder.Text = "C:/dumps";
        d.content.SelectedIndex = 2;
        d.dropTables.IsChecked = false;
        d.insert.SelectedIndex = 1;
        d.rows.Text = "250";
        d.filePerTable.IsChecked = true;
        d.compress.IsChecked = true;
        var r = d.Request!;
        Assert.Equal("C:/dumps", r.Target);
        var o = r.Options;
        Assert.Equal([A, C], o.Tables);
        Assert.Equal((ExportContent.DataOnly, false, InsertStyle.IgnoreDuplicates, 250, true, true), (o.Content, o.DropTables, o.Insert, o.RowsPerInsert, o.FilePerTable, o.Compress));
        Assert.Equal(["public"], o.ExtrasSchemas!);
        d.extras.IsChecked = false;
        Assert.Null(d.Request!.Options.ExtrasSchemas);
    }

    [AvaloniaFact]
    public void Export_hides_extras_without_schemas_and_names_engine_inserts()
    {
        var d = new ExportDialog(Lite, [new TableName("main", "t")], [], [], false);
        Assert.False(d.extras.IsVisible);
        Assert.Empty(Checked(d));
        Assert.Equal("t", ((TextBlock)d.checks.Single().Value.Content!).Text);
        Assert.Contains("INSERT OR IGNORE", d.insert.Items.OfType<string>());
        d.folder.Text = "C:/dumps";
        d.fileName.Text = "x.sql";
        d.checks.Single().Value.IsChecked = true;
        Assert.Null(d.Request!.Options.ExtrasSchemas);
    }

    [AvaloniaFact]
    public void Export_targets_a_folder_and_a_file_name()
    {
        var d = Export();
        Assert.Equal(Lang.T("Choose folder…"), d.browse.Content);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), d.folder.Text);
        Assert.Matches(@"^d_\d{4}-\d{2}-\d{2}\.sql$", d.fileName.Text);
        d.folder.Text = "C:/dumps";
        d.fileName.Text = "shop.sql";
        Assert.Equal(Path.Combine("C:/dumps", "shop.sql"), d.Request!.Target);
        Assert.Contains(Path.Combine("C:/dumps", "shop.sql"), d.pathHint.Text);
        d.compress.IsChecked = true;
        Assert.Equal("shop.sql.gz", d.fileName.Text);
        d.compress.IsChecked = false;
        Assert.Equal("shop.sql", d.fileName.Text);
        d.fileName.Text = "shop.dump";
        d.compress.IsChecked = true;
        Assert.Equal("shop.dump", d.fileName.Text); // a name the user chose keeps its extension
        d.filePerTable.IsChecked = true;
        Assert.False(d.fileName.IsEffectivelyVisible || ((Control)d.fileName.Parent!).IsVisible);
        Assert.Equal("C:/dumps", d.Request!.Target);
    }

    [AvaloniaFact]
    public void Export_warns_when_the_file_exists()
    {
        string file = Path.GetTempFileName();
        try
        {
            var d = Export();
            d.folder.Text = Path.GetDirectoryName(file);
            d.fileName.Text = Path.GetFileName(file);
            Assert.Equal(Lang.T("Will be written to: {0} (the file exists and will be replaced)", file), d.pathHint.Text);
        }
        finally { File.Delete(file); }
    }

    [AvaloniaFact]
    public void Export_starts_from_remembered_choices_and_reports_its_own()
    {
        var choices = new ExportChoices(2, false, 1, "250", true, true, false, "C:/dumps");
        var d = new ExportDialog(Pg, [A, B, C], [B], ["public"], true, choices);
        Assert.Equal(choices, d.Choices);
        Assert.False(d.dropTables.IsEnabled);
        Assert.Equal("C:/dumps", d.Request!.Target);
        var o = d.Request!.Options;
        Assert.Equal((ExportContent.DataOnly, false, InsertStyle.IgnoreDuplicates, 250, true, true), (o.Content, o.DropTables, o.Insert, o.RowsPerInsert, o.FilePerTable, o.Compress));
        Assert.Null(o.ExtrasSchemas);
        Assert.Equal([B], o.Tables);
    }

    [AvaloniaFact]
    public void Dialog_windows_get_the_primary_button_style()
    {
        var d = Export();
        d.Window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("primary", d.ok.Classes);
            Assert.True(d.ok.TryFindResource("Accent", d.ok.ActualThemeVariant, out var accent));
            Assert.Equal(((Avalonia.Media.ISolidColorBrush)accent!).Color, ((Avalonia.Media.ISolidColorBrush)d.ok.Background!).Color);
        }
        finally { d.Window.Close(); }
    }
}
