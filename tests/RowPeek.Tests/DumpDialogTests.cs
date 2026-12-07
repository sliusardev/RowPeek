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
}
