using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ResultExportTests
{
    [Theory, InlineData("01"), InlineData("١٢"), InlineData("12\n")]
    public void Non_json_number_text_is_never_written_as_a_raw_number(string value) =>
        Assert.Null(ResultExport.Number(value));
    private static readonly Profile My = new(Guid.NewGuid(), "my", Engine.MySQL, "localhost", 3306, "u", "db", false);
    private static readonly Profile Pg = new(Guid.NewGuid(), "pg", Engine.PostgreSQL, "localhost", 5432, "u", "db", false);

    private static ResultSet Set(string[] names, bool[] numeric, params object?[][] rows) =>
        new(names, numeric, [], false, rows.ToList(), names.Select(_ => (Func<object, string>)TableSql.Format).ToArray());

    private static readonly ResultSet Sample = Set(["id", "name", "price", "ok", "data"], [true, false, true, false, false],
        [1, "Alpha, \"A\"", 2.5m, true, new byte[] { 1, 0xAB }],
        [2L, "рядок\nдва", "12.50", false, null],
        [3, null, double.NaN, null, null]);

    [Fact]
    public void Csv_quotes_commas_quotes_and_line_breaks_and_writes_binary_as_hex()
    {
        string csv = ResultExport.Write(ExportFormat.Csv, Sample, My, "SELECT * FROM goods");
        Assert.Equal("id,name,price,ok,data\r\n1,\"Alpha, \"\"A\"\"\",2.5,true,0x01AB\r\n2,\"рядок\nдва\",12.50,false,\r\n3,,NaN,,\r\n", csv);
    }

    [Fact]
    public void Json_keeps_numbers_booleans_and_nulls_and_cyrillic_as_is()
    {
        string text = ResultExport.Write(ExportFormat.Json, Sample, My, "SELECT 1");
        Assert.Contains("рядок", text);
        var rows = JsonDocument.Parse(text).RootElement;
        Assert.Equal(3, rows.GetArrayLength());
        Assert.Equal(1, rows[0].GetProperty("id").GetInt32());
        Assert.Equal(2.5m, rows[0].GetProperty("price").GetDecimal());
        Assert.True(rows[0].GetProperty("ok").GetBoolean());
        Assert.Equal("0x01AB", rows[0].GetProperty("data").GetString());
        Assert.Equal(12.50m, rows[1].GetProperty("price").GetDecimal()); // DECIMAL read as text stays a number
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("name").ValueKind);
        Assert.Equal("NaN", rows[2].GetProperty("price").GetString());
    }

    [Fact]
    public void Insert_targets_the_first_from_table_and_writes_literals_of_the_engine()
    {
        string my = ResultExport.Write(ExportFormat.Insert, Sample, My, "SELECT * FROM `shop`.`goods` g JOIN other o");
        Assert.StartsWith("INSERT INTO `shop`.`goods` (`id`, `name`, `price`, `ok`, `data`) VALUES (1, 'Alpha, \"A\"', 2.5, 1, 0x01AB);", my);
        Assert.Contains("VALUES (2, 'рядок\\nдва', 12.50, 0, NULL);", my);
        Assert.Contains("VALUES (3, NULL, NULL, NULL, NULL);", my);

        string pg = ResultExport.Write(ExportFormat.Insert, Sample, Pg, "select 1");
        Assert.StartsWith("INSERT INTO \"query_result\" (\"id\", ", pg);
        Assert.Contains("'\\x01AB'::bytea", pg);
        Assert.Contains("TRUE", pg);
        Assert.Contains("'NaN'", pg);
        Assert.Equal("goods.sql", ResultExport.FileName("SELECT * FROM shop.goods", My, ExportFormat.Insert));
        Assert.Equal("query_result.csv", ResultExport.FileName("SELECT 1 FROM dual", My, ExportFormat.Csv));
    }

    private static async Task<string> Written(ExportSettings settings, Profile profile, ResultSet? set = null)
    {
        var text = new StringWriter();
        await ResultExport.Write(settings, set ?? Sample, profile, text);
        return text.ToString();
    }

    [Fact]
    public async Task Csv_options_choose_the_delimiter_header_null_text_and_quoting()
    {
        var semicolon = ExportSettings.Of(ExportFormat.Csv) with { Csv = new CsvOptions(';', true, "NULL") };
        Assert.Equal("id;name;price;ok;data\r\n1;\"Alpha, \"\"A\"\"\";2.5;true;0x01AB\r\n2;\"рядок\nдва\";12.50;false;NULL\r\n3;NULL;NaN;NULL;NULL\r\n",
            await Written(semicolon, My));
        var plain = ExportSettings.Of(ExportFormat.Csv) with { Csv = new CsvOptions('\t', false) };
        Assert.StartsWith("1\t\"Alpha, \"\"A\"\"\"\t2.5", await Written(plain, My));
        Assert.Contains("a;b", await Written(ExportSettings.Of(ExportFormat.Csv) with { Csv = new CsvOptions(',') }, My, Set(["x"], [false], ["a;b"])));
        Assert.Contains("\"a;b\"", await Written(ExportSettings.Of(ExportFormat.Csv) with { Csv = new CsvOptions(';') }, My, Set(["x"], [false], ["a;b"])));
        var all = ExportSettings.Of(ExportFormat.Csv) with { Csv = new CsvOptions(',', true, "", true) };
        Assert.Equal("\"x\",\"y\"\r\n\"1\",\r\n", await Written(all, My, Set(["x", "y"], [true, false], [1, null])));
    }

    [Fact]
    public async Task Json_lines_write_one_object_per_row_and_the_array_style_is_unchanged()
    {
        var lines = (await Written(ExportSettings.Of(ExportFormat.Json) with { JsonLines = true }, My)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("{\"id\":1,\"name\":\"Alpha, \\\"A\\\"\",\"price\":2.5,\"ok\":true,\"data\":\"0x01AB\"}", lines[0]);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(lines[2]).RootElement.GetProperty("name").ValueKind);
        Assert.Equal(ResultExport.Write(ExportFormat.Json, Sample, My, "SELECT 1"), await Written(ExportSettings.Of(ExportFormat.Json), My));
    }

    [Fact]
    public async Task Insert_can_group_rows_into_one_statement()
    {
        var set = Set(["id", "v"], [true, false], [1, "a"], [2, "b"], [3, "c"], [4, "d"]);
        string text = await Written(ExportSettings.Of(ExportFormat.Insert) with { RowsPerInsert = 3, InsertTable = "`t`" }, My, set);
        Assert.Equal("INSERT INTO `t` (`id`, `v`) VALUES\n(1, 'a'),\n(2, 'b'),\n(3, 'c');\nINSERT INTO `t` (`id`, `v`) VALUES\n(4, 'd');\n", text);
    }

    [Fact]
    public async Task A_large_result_streams_to_a_file_without_growing_memory()
    {
        string path = Path.Combine(Path.GetTempPath(), "rowpeek-stream-" + Guid.NewGuid() + ".csv");
        try
        {
            GC.Collect();
            long before = GC.GetTotalMemory(true), peak = 0;
            await using (var file = new StreamWriter(path))
            {
                await using var writer = new ResultWriter(file, ExportSettings.Of(ExportFormat.Csv), My);
                await writer.Begin(["id", "text"], [true, false], [TableSql.Format, TableSql.Format]);
                for (int i = 0; i < 100_000; i++)
                {
                    await writer.Row([i, "row number " + i + new string('x', 40)]);
                    if (i % 20_000 == 0) peak = Math.Max(peak, GC.GetTotalMemory(true) - before);
                }
                await writer.End();
                Assert.Equal(100_000, writer.Rows);
            }
            Assert.True(peak < 50 << 20, $"memory grew by {peak >> 20} MB");
            var lines = File.ReadLines(path).ToList();
            Assert.Equal(100_001, lines.Count);
            Assert.Equal("99999,row number 99999" + new string('x', 40), lines[^1]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Tsv_and_markdown_for_copied_rows()
    {
        string?[][] rows = [["1", "a\tb", null], ["2", "x|y\nz", ""]];
        Assert.Equal("1\t\"a\tb\"\t\r\n2\t\"x|y\nz\"\t\r\n", ResultExport.Tsv(["n", "s", "e"], rows, false));
        Assert.StartsWith("n\ts\te\r\n1\t", ResultExport.Tsv(["n", "s", "e"], rows, true));
        string md = ResultExport.Markdown(["n", "s", "e"], rows);
        var lines = md.Split(Environment.NewLine);
        Assert.Equal("| n | s | e |", lines[0]);
        Assert.Equal("| --- | --- | --- |", lines[1]);
        Assert.Equal("| 1 | a\tb | NULL |", lines[2]);
        Assert.Equal("| 2 | x\\|y<br>z |  |", lines[3]);
    }

    private static (ConsolePage Page, TextEditor Editor, Button Run) Open(Ui ui, Sqlite db)
    {
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work);
        ui.Window.Content = page;
        ui.Window.UpdateLayout();
        return (page, page.GetVisualDescendants().OfType<TextEditor>().First(),
            page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
    }

    private const string Numbers = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 150) SELECT i, 'row ' || i AS label FROM n";

    [AvaloniaFact]
    public async Task Export_runs_a_reading_query_again_for_every_row()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (page, editor, run) = Open(ui, db);
        var export = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("export"));
        Assert.False(export.IsEnabled);
        editor.Text = Numbers;
        await ui.Click(run);
        Assert.Null(ui.Failure);
        Assert.True(export.IsEnabled);
        Assert.Equal(100, page.results.Shown!.Rows.Count);

        string csv = await page.ExportTo(ui, ExportFormat.Csv);
        Assert.EndsWith("150,row 150\r\n", csv);
        Assert.Equal(151, csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length); // header and every row
        Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("only the rows shown") == true);

        // The INSERT export targets the query's FROM table (here the CTE) and loads into a table of that name.
        db.Exec("CREATE TABLE n(i INTEGER, label TEXT)");
        editor.Text = await page.ExportTo(ui, ExportFormat.Insert);
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll")));
        Assert.Null(ui.Failure);
        editor.Text = "SELECT COUNT(*), SUM(i) FROM main.n";
        await ui.Click(run);
        Assert.Equal("150|11325", string.Join("|", page.results.Shown!.Rows[0]));
    }

    [AvaloniaFact]
    public async Task Export_does_not_run_sql_that_changes_data_twice()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (page, editor, run) = Open(ui, db);
        editor.Text = "INSERT INTO audit VALUES('again');\n" + Numbers;
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll")));
        Assert.Null(ui.Failure);
        string json = await page.ExportTo(ui, ExportFormat.Json);
        Assert.Equal(100, JsonDocument.Parse(json).RootElement.GetArrayLength());
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains(Lang.T(" · only the rows shown: the SQL changes data, so it was not run again")) == true);
        editor.Text = "SELECT COUNT(*) FROM audit WHERE message = 'again'";
        await ui.Click(run);
        Assert.Equal("1", page.results.Shown!.Rows[0][0]);
        page.Exported!("x.json", new ConsolePage.ExportDone(100, false));
    }

    [AvaloniaFact]
    public async Task A_script_exports_its_last_result_set_with_a_byte_order_mark_and_the_chosen_options()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (page, editor, _) = Open(ui, db);
        editor.Text = "SELECT 'first' AS earlier;\n" + Numbers;
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll")));
        Assert.Null(ui.Failure);
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rowpeek-sets-" + Guid.NewGuid() + ".csv");
        page.AskExport = d =>
        {
            d.delimiter.SelectedIndex = 1;
            d.header.IsChecked = false;
            d.path.Text = file;
            return Task.FromResult(d.Request);
        };
        try
        {
            await page.ExportResult(ExportFormat.Csv);
            await ui.Idle();
            Assert.Null(ui.Failure);
            byte[] bytes = File.ReadAllBytes(file);
            Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
            var lines = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(150, lines.Length);
            Assert.Equal("1;row 1", lines[0]);
            Assert.Equal("150;row 150", lines[^1]);
        }
        finally { File.Delete(file); }
    }

    [AvaloniaFact]
    public async Task A_full_console_export_reads_again_in_the_console_session()
    {
        // A temporary table lives only in the console's session; a fresh connection would not find it.
        using var db = new Sqlite(); using var ui = new Ui();
        var (page, editor, run) = Open(ui, db);
        editor.Text = "CREATE TEMP TABLE scratch AS WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 250) SELECT i FROM n";
        await ui.Click(run);
        editor.Text = "SELECT i FROM scratch ORDER BY i";
        await ui.Click(run);
        Assert.Null(ui.Failure);
        Assert.True(page.results.Shown!.More);
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rowpeek-temp-" + Guid.NewGuid() + ".csv");
        page.AskExport = d => { d.path.Text = file; return Task.FromResult(d.Request); };
        try
        {
            await page.ExportResult(ExportFormat.Csv);
            await ui.Idle();
            Assert.Null(ui.Failure);
            var lines = File.ReadAllLines(file).Where(l => l.Length > 0).ToArray();
            Assert.Equal(251, lines.Length);
            Assert.Equal("250", lines[^1]);
        }
        finally { File.Delete(file); }
    }

    [AvaloniaFact]
    public async Task Json_and_sql_exports_have_no_byte_order_mark_and_gzip_compresses()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (page, editor, run) = Open(ui, db);
        editor.Text = "SELECT site, title FROM stock ORDER BY site";
        await ui.Click(run);
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rowpeek-gz-" + Guid.NewGuid() + ".json.gz");
        page.AskExport = d => { d.compress.IsChecked = true; d.path.Text = file; return Task.FromResult(d.Request); };
        try
        {
            await page.ExportResult(ExportFormat.Json);
            await ui.Idle();
            Assert.Null(ui.Failure);
            using var gz = new System.IO.Compression.GZipStream(File.OpenRead(file), System.IO.Compression.CompressionMode.Decompress);
            using var text = new StreamReader(gz, new System.Text.UTF8Encoding(false), false);
            string json = text.ReadToEnd();
            Assert.StartsWith("[", json);
            Assert.Equal(3, JsonDocument.Parse(json).RootElement.GetArrayLength());
        }
        finally { File.Delete(file); }
    }

    [AvaloniaFact]
    public async Task Copies_selected_rows_in_grid_order()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (page, editor, run) = Open(ui, db);
        editor.Text = "SELECT site, title FROM stock ORDER BY site";
        await ui.Click(run);
        var grid = page.results;
        Assert.Null(grid.SelectedText(false));
        grid.SelectedItems.Add(grid.Shown!.Rows[2]);
        grid.SelectedItems.Add(grid.Shown.Rows[0]);
        Assert.Equal("1\tAlpha\r\n3\tCharlie\r\n", grid.SelectedText(false));
        Assert.Equal("site\ttitle\r\n1\tAlpha\r\n3\tCharlie\r\n", grid.SelectedText(true));
        Assert.StartsWith("| site | title |", grid.SelectedMarkdown());
    }
}
