using System.Text;
using Xunit;

namespace RowPeek.Tests;

public class CsvImportTests
{
    [Fact]
    public void Reading_two_hundred_megabytes_retains_only_the_current_record()
    {
        using var input = new SqlScriptReaderTests.SyntheticDump(200L << 20);
        using var reader = new CsvReader(input, new(Encoding.UTF8, ',', '"', false, 0));
        long baseline = GC.GetTotalMemory(true), count = 0;
        while (reader.Next(default) != null)
            if (++count % 250_000 == 0) Assert.True(GC.GetTotalMemory(true) - baseline < 32L << 20);
        Assert.True(count > 1_000_000);
    }

    [Theory, InlineData(','), InlineData(';'), InlineData('|'), InlineData('\t')]
    public void Preview_detects_delimiters_through_quotes_and_stops_at_fifty_rows(char sep)
    {
        string file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.csv.gz");
        try
        {
            using (var gz = new System.IO.Compression.GZipStream(File.Create(file), System.IO.Compression.CompressionLevel.Fastest))
            using (var output = new StreamWriter(gz))
            {
                output.WriteLine($"name{sep}text");
                for (int i = 0; i < 100; i++) output.WriteLine($"{i}{sep}\"a,\n;b|c\"");
            }
            var sample = CsvSample.Load(file, new(Encoding.UTF8, ',', '"', false, 0), true, null, default);
            Assert.True(sample.Header);
            Assert.Equal(sep, sample.Delimiter);
            Assert.Equal(50, sample.Rows.Count);
            Assert.Equal("0", sample.Rows[0][0]);
            Assert.Equal("a,\n;b|c", sample.Rows[0][1]);
        }
        finally { File.Delete(file); }
    }

    [Theory, InlineData(null, 0), InlineData(2, 2)]
    public async Task Cancellation_during_an_insert_rolls_back_the_open_transaction(int? batch, int committed)
    {
        using var db = new Sqlite();
        using var stop = new CancellationTokenSource();
        db.Db.CreateFunction("cancel_csv", () => { stop.Cancel(); return 0; });
        db.Exec("CREATE TABLE dest(v TEXT); CREATE TRIGGER stop_csv AFTER INSERT ON dest WHEN new.v='c' BEGIN SELECT cancel_csv(); END");
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "a\nb\nc\nd\ne");
            var options = new CsvImportOptions(new(Encoding.UTF8, ',', null, false, 0), [new("v", 0)], false, null, false, batch, false);
            var importer = new CsvImporter(db.Profile, db.Db, new LogOperation("csv", "test"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importer.Run(file, new("main", "dest"), options, stop.Token));
            Assert.Equal(committed.ToString(), db.Scalar("SELECT COUNT(*) FROM dest"));
        }
        finally { File.Delete(file); }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Table_import_refreshes_clean_pages_and_preserves_staged_edits()
    {
        var (window, session) = await DumpExplorerTests.Connected();
        string file = Path.GetTempFileName();
        try
        {
            var table = new TableName("main", "users");
            await window.OpenTable(session, table);
            var page = (DataPage)((Avalonia.Controls.TabItem)window.tabs.SelectedItem!).Content!;
            File.WriteAllText(file, "id;N_a me\n40;Paris");
            async Task<CsvImportRequest?> Ask(CsvImportDialog dialog)
            {
                dialog.path.Text = file;
                await dialog.Reading;
                var request = Assert.IsType<CsvImportRequest>(dialog.Request);
                Assert.Equal(new CsvMapping("name", 1), Assert.Single(request.Options.Mapping));
                return request;
            }
            await window.ImportCsv(session, table, Ask);
            Assert.Equal(OperationState.Succeeded, window.log.Operations[^1].State);
            Assert.Equal(3, page.Rows().Count);
            page.Rows()[0][page.Column("name")].Set("draft");
            await window.ImportCsv(session, table, Ask);
            Assert.True(page.HasChanges);
            Assert.Equal(3, page.Rows().Count);
            using var cmd = session.Database!.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM users WHERE name='Paris' AND id<>40";
            Assert.Equal(2L, cmd.ExecuteScalar());
        }
        finally
        {
            if (window.tabs.SelectedItem is Avalonia.Controls.TabItem { Content: DataPage open }) open.Revert();
            window.Close();
            File.Delete(file);
        }
    }

    [Theory, InlineData(65001), InlineData(1200), InlineData(1201), InlineData(1251), InlineData(1252), InlineData(28591)]
    public void Encoding_quotes_and_physical_lines(int code)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(code);
        string word = code is 1252 or 28591 ? "été" : "Київ";
        string input = $"skip\rname;note\r\n{word};\"a;\"\"b\r\nc\"\n;\"\"\rbroken;\"oops";
        using var stream = new MemoryStream([.. encoding.GetPreamble(), .. encoding.GetBytes(input)]);
        using var reader = new CsvReader(stream, new(encoding.GetPreamble().Length == 0 ? encoding : Encoding.UTF8, ';', '"', true, 1));
        Assert.Equal(["name", "note"], reader.Header!);
        var first = reader.Next(default)!;
        Assert.Equal(3, first.Line);
        Assert.Equal([word, "a;\"b\r\nc"], first.Fields.Select(f => f.Text));
        Assert.Equal([false, true], reader.Next(default)!.Fields.Select(f => f.Quoted));
        Assert.Contains("6", Assert.Throws<InvalidDataException>(() => reader.Next(default)).Message);
    }

    [Theory, InlineData(null, false, 0), InlineData(2, false, 2), InlineData(2, true, 4)]
    public async Task Transactions_preserve_defaults_and_report_the_bad_line(int? batch, bool skip, int count)
    {
        using var db = new Sqlite();
        db.Exec("CREATE TABLE dest(id INTEGER PRIMARY KEY, n TEXT UNIQUE, v TEXT, d TEXT DEFAULT 'default')");
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "n,v\na,NULL\nb,\"NULL\"\nc,\"\"\na,bad\nd,\n");
            var options = new CsvImportOptions(new(Encoding.UTF8, ',', '"', true, 0), [new("n",0),new("v",1)], true, "NULL", false, batch, skip);
            var op = new LogOperation("csv", "db");
            Task<CsvImportResult> Run(CancellationToken token) => new CsvImporter(db.Profile, db.Db, op).Run(path, new("main","dest"), options, token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(new CancellationToken(true)));
            if (skip)
            {
                Assert.Equal(new CsvImportResult(4,1), await Run(default));
                Assert.Contains(op.Entries(), e => e.Line == 5);
                Assert.Equal("default", db.Scalar("SELECT d FROM dest LIMIT 1"));
                Assert.Equal("2", db.Scalar("SELECT COUNT(*) FROM dest WHERE v IS NULL"));
                Assert.Equal("NULL", db.Scalar("SELECT v FROM dest WHERE n='b'"));
                Assert.Equal("", db.Scalar("SELECT v FROM dest WHERE n='c'"));
            }
            else Assert.Contains("5", (await Assert.ThrowsAnyAsync<Exception>(() => Run(default))).Message);
            Assert.Equal(count.ToString(), db.Scalar("SELECT COUNT(*) FROM dest"));
        }
        finally { File.Delete(path); }
    }
}
