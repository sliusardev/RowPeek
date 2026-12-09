using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// "Export > All rows" on a table page and the stream behind it.
public class FullExportTests
{
    private static string TempFile(string extension) =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rowpeek-all-" + Guid.NewGuid() + extension);

    [AvaloniaFact]
    public async Task All_rows_follow_the_filter_and_sort_not_the_page_and_leave_unsaved_edits_out()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "many");
        page.where.Text = "n > 1000";
        page.orderBy.Text = "id DESC";
        await page.ApplyFilters();
        await ui.Idle();
        Assert.Equal(100, page.Rows().Count); // a page, while the rows that match are 150
        page.Rows()[0][page.Column("note")].Set("unsaved");
        string file = TempFile(".csv");
        ResultExportDialog? asked = null;
        page.AskExport = d => { asked = d; d.path.Text = file; return Task.FromResult(d.Request); };
        try
        {
            await page.ExportAll();
            await ui.Idle();
            Assert.Null(ui.Failure);
            Assert.Contains(asked!.Window.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == Lang.T("Unsaved changes are not exported."));
            var lines = File.ReadAllLines(file);
            Assert.Equal("id,n,note,blob", lines[0]);
            Assert.Equal(151, lines.Length);
            Assert.StartsWith("250,2500,n/a,", lines[1]);
            Assert.StartsWith("101,1010,n/a,", lines[^1]);
            Assert.DoesNotContain("unsaved", File.ReadAllText(file));
        }
        finally { File.Delete(file); }
    }

    [AvaloniaFact]
    public async Task All_rows_can_be_written_as_json_lines_and_grouped_inserts()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        string file = TempFile(".json");
        ResultExportDialog? asked = null;
        page.AskExport = d =>
        {
            asked = d;
            d.format.SelectedIndex = (int)ExportFormat.Json;
            d.json.SelectedIndex = 1;
            d.path.Text = file;
            return Task.FromResult(d.Request);
        };
        try
        {
            await page.ExportAll();
            await ui.Idle();
            Assert.Null(ui.Failure);
            Assert.DoesNotContain(asked!.Window.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == Lang.T("Unsaved changes are not exported."));
            var lines = File.ReadAllLines(file);
            Assert.Equal(3, lines.Length);
            string done = Lang.T("Exported {0:N0} rows to {1}", 3, System.IO.Path.GetFileName(file));
            var notice = page.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == done);
            Assert.True(ui.Window.TryFindResource("Text.Success", ui.Window.ActualThemeVariant, out var green));
            Assert.Equal(((Avalonia.Media.ISolidColorBrush)green!).Color, ((Avalonia.Media.ISolidColorBrush)notice.Foreground!).Color);
            Assert.Equal("Alpha", System.Text.Json.JsonDocument.Parse(lines[0]).RootElement.GetProperty("title").GetString());

            file = TempFile(".sql");
            page.AskExport = d =>
            {
                d.format.SelectedIndex = (int)ExportFormat.Insert;
                d.rows.Text = "2";
                d.path.Text = file;
                return Task.FromResult(d.Request);
            };
            await page.ExportAll();
            await ui.Idle();
            Assert.Null(ui.Failure);
            string head = "INSERT INTO \"main\".\"stock\" (\"site\", \"sku\", \"title\", \"first name\") VALUES";
            Assert.Equal(head + "\n(1, 1, 'Alpha', 'Zed'),\n(2, 1, 'Bravo', 'Amy');\n" + head + "\n(3, 2, 'Charlie', 'Bob');\n", File.ReadAllText(file));
        }
        finally { File.Delete(file); }
    }

    [AvaloniaFact]
    public async Task Stopping_or_failing_an_export_deletes_the_unfinished_file()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        using var stop = new CancellationTokenSource();
        var op = new OperationLog().Start("job", "t");
        var page = new DataPage(db.Profile, db.Db, new TableName("main", "many"), ui.Work, runJob: async (_, job) =>
        {
            try { await job(op, db.Db, stop.Token); }
            catch (OperationCanceledException) { }
        });
        ui.Window.Content = page;
        await page.Load(0, default);
        await ui.Idle();
        string file = TempFile(".csv");
        page.AskExport = d => { d.path.Text = file; return Task.FromResult(d.Request); };
        stop.Cancel();
        await page.ExportAll();
        await ui.Idle();
        Assert.False(File.Exists(file));

        string failing = TempFile(".csv");
        var request = new ResultExportRequest(failing, ExportSettings.Of(ExportFormat.Csv), false, false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExportFile.Run(null, request, db.Profile, default, async sink =>
        {
            await sink.Start(["a"], [false], [TableSql.Format]);
            await sink.Row(["1"]);
            throw new InvalidOperationException("boom");
        }));
        Assert.False(File.Exists(failing));
    }

    [AvaloniaFact]
    public async Task The_stream_reads_a_table_without_a_key_in_a_stable_order()
    {
        using var db = new Sqlite();
        db.Exec("CREATE TABLE loose(a INTEGER, b TEXT); INSERT INTO loose VALUES (2,'y'),(1,'x'),(3,NULL)");
        await using var rows = await TableExport.Open(db.Db, db.Profile, new TableName("main", "loose"), "a > 0", "a", false, default);
        Assert.Equal(["a", "b"], rows.Names);
        var read = new List<object?[]>();
        await foreach (var row in rows.Rows()) read.Add(row);
        Assert.Equal([1L, 2L, 3L], read.Select(r => r[0]));
        Assert.Null(read[2][1]);
    }

    [AvaloniaFact]
    public async Task The_dialog_remembers_choices_validates_and_follows_the_format_in_the_file_name()
    {
        ResultExportDialog.Forget();
        var first = new ResultExportDialog("Export t", ExportFormat.Csv, "t", "\"t\"");
        Assert.Contains(".csv", first.path.Text);
        first.format.SelectedIndex = (int)ExportFormat.Json;
        Assert.EndsWith("t.json", first.path.Text);
        first.compress.IsChecked = true;
        Assert.EndsWith("t.json.gz", first.path.Text);
        first.format.SelectedIndex = (int)ExportFormat.Csv;
        first.delimiter.SelectedIndex = 1;
        first.nullText.Text = "NULL";
        first.quoteAll.IsChecked = true;
        first.header.IsChecked = false;
        first.encoding.SelectedIndex = 1;
        var request = first.Request!;
        Assert.Equal(new CsvOptions(';', false, "NULL", true), request.Settings.Csv);
        Assert.True(request.Gzip);
        Assert.False(request.Bom);
        first.format.SelectedIndex = (int)ExportFormat.Insert;
        first.rows.Text = "5000";
        Assert.False(first.ok.IsEnabled);
        Assert.Null(first.Request);
        first.rows.Text = "500";
        Assert.Equal(500, first.Request!.Settings.RowsPerInsert);
        Assert.Equal("\"t\"", first.Request.Settings.InsertTable);
        first.path.Text = "";
        Assert.Null(first.Request);
        first.path.Text = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "x.sql.gz");
        first.Remember(first.Request!);

        var second = new ResultExportDialog("Export t", ExportFormat.Csv, "t", "\"t\"");
        Assert.Equal(1, second.delimiter.SelectedIndex);
        Assert.Equal("NULL", second.nullText.Text);
        Assert.Equal(false, second.header.IsChecked);
        Assert.Equal(true, second.compress.IsChecked);
        Assert.Equal(ExportFormat.Csv, second.Format); // the caller's format wins
        Assert.StartsWith(System.IO.Path.GetTempPath().TrimEnd('\\', '/'), second.path.Text);
        ResultExportDialog.Forget();
    }
}
