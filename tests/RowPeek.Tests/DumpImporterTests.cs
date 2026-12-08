using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpImporterTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("rowpeek-import-").FullName;
    private readonly Profile profile;
    private readonly SqliteConnection db;

    public DumpImporterTests()
    {
        string file = Path.Combine(dir, "target.db");
        using (var create = new SqliteConnection($"Data Source={file};Pooling=False")) create.Open();
        profile = new Profile(Guid.NewGuid(), "t", Engine.SQLite, "", 0, "", file, false);
        db = (SqliteConnection)profile.CreateConnection(bulk: true);
        db.Open();
    }

    public void Dispose()
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(dir, true);
    }

    private string Dump(string sql, string name = "dump.sql")
    {
        string file = Path.Combine(dir, name);
        File.WriteAllText(file, sql, new UTF8Encoding(false));
        return file;
    }

    private string Scalar(string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "<null>";
    }

    private static LogOperation Op() => new OperationLog().Start("import", "t");

    [Fact]
    public void Summary_shows_time_left_while_reading_and_no_false_finish_after()
    {
        string reading = DumpImporter.Summary(0.5, 10, 0, 0, TimeSpan.FromSeconds(20), null, 0, TimeSpan.Zero);
        Assert.Equal(Lang.T("{0:P0} · {1:N0} executed · {2:N0} skipped · {3:N0} errors · {4:N0}/s · {5} left", 0.5, 10L, 0L, 0L, 0.5, "0:20"), reading);
        string tail = DumpImporter.Summary(1, 10, 0, 0, TimeSpan.FromSeconds(80), null, 0, TimeSpan.Zero);
        Assert.Equal(Lang.T("File read · finishing the last statements · {0:N0} executed · {1:N0} skipped · {2:N0} errors · {3} elapsed", 10L, 0L, 0L, "1:20"), tail);
        string slow = DumpImporter.Summary(1, 10, 0, 0, TimeSpan.FromSeconds(80), "ALTER TABLE `orders`\n  ADD PRIMARY KEY (`id`)", 4021, TimeSpan.FromSeconds(12.7));
        Assert.EndsWith(" · " + Lang.T("line {0}: {1} — {2} s", 4021L, "ALTER TABLE `orders` ADD PRIMARY KEY (`id`)", 12), slow);
        Assert.DoesNotContain("ALTER", DumpImporter.Summary(1, 10, 0, 0, TimeSpan.FromSeconds(80), "ALTER TABLE t", 1, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task Progress_reports_a_slow_statement_while_it_runs_and_ends_with_the_totals()
    {
        var op = Op();
        var seen = new List<string?>();
        var importer = new DumpImporter(profile, db, op)
        {
            // The whole small file is read at once; a slow first statement must not look finished.
            AfterStatement = n => { if (n == 1) { Thread.Sleep(700); seen.Add(op.Summary); } }
        };
        await importer.Run(Dump("CREATE TABLE a (id INTEGER);\nINSERT INTO a VALUES (1);\n"), new ImportOptions(), default);
        Assert.Contains(seen, s => s != null && s.StartsWith(Lang.T("File read · finishing the last statements · {0:N0} executed · {1:N0} skipped · {2:N0} errors · {3} elapsed", 1L, 0L, 0L, "0:00")));
        Assert.Equal(Lang.T("{0:N0} executed · {1:N0} skipped · {2:N0} errors in {3}", 2L, 0L, 0L, "0:00"), op.Summary);
        Assert.True(op.Progress is null or 1);
    }

    [Fact]
    public async Task Full_import_runs_every_statement_and_logs_lines()
    {
        var op = Op();
        var result = await new DumpImporter(profile, db, op).Run(Dump(
            "-- comment\nCREATE TABLE a (id INTEGER PRIMARY KEY, name TEXT);\nINSERT INTO a VALUES (1, 'x;y'), (2, 'it''s');\n"),
            new ImportOptions(), default);
        Assert.Equal(new ImportResult(2, 0, 0), result);
        Assert.Equal("2", Scalar("SELECT count(*) FROM a"));
        Assert.Equal([2L, 3L], op.Entries().Where(e => e.Kind == LogKind.Statement && e.Line != null).Select(e => e.Line!.Value));
        Assert.Contains("2", op.Summary);
    }

    [Fact]
    public async Task Stop_on_error_reports_the_line_and_stops()
    {
        var op = Op();
        string file = Dump("CREATE TABLE a (id INTEGER);\nINSERT INTO missing VALUES (1);\nINSERT INTO a VALUES (1);\n");
        await Assert.ThrowsAsync<SqliteException>(() => new DumpImporter(profile, db, op).Run(file, new ImportOptions(), default));
        Assert.Equal("0", Scalar("SELECT count(*) FROM a"));
        var error = Assert.Single(op.Entries(), e => e.Kind == LogKind.Error);
        Assert.Equal(2, error.Line);
        Assert.Contains("missing", error.Text);
    }

    [Fact]
    public async Task Continue_on_error_runs_the_rest()
    {
        var result = await new DumpImporter(profile, db, Op()).Run(
            Dump("CREATE TABLE a (id INTEGER);\nINSERT INTO missing VALUES (1);\nINSERT INTO a VALUES (1);\n"),
            new ImportOptions(ContinueOnError: true), default);
        Assert.Equal(new ImportResult(2, 0, 1), result);
        Assert.Equal("1", Scalar("SELECT count(*) FROM a"));
    }

    [Fact]
    public async Task Continue_on_error_stops_when_the_connection_is_gone()
    {
        var op = Op();
        var sql = new StringBuilder("CREATE TABLE a (id INTEGER);\n");
        for (int i = 0; i < 20; i++) sql.Append($"INSERT INTO a VALUES ({i});\n");
        var importer = new DumpImporter(profile, db, op) { AfterStatement = n => { if (n == 1) db.Close(); } };
        await Assert.ThrowsAnyAsync<Exception>(() => importer.Run(Dump(sql.ToString()), new ImportOptions(ContinueOnError: true), default));
        Assert.Equal(1, op.Errors);
    }

    [Fact]
    public async Task Data_only_moves_one_table_into_an_existing_table()
    {
        Scalar("CREATE TABLE target (id INTEGER, name TEXT)");
        var result = await new DumpImporter(profile, db, Op()).Run(Dump(
            "CREATE TABLE src (id INTEGER, name TEXT);\nINSERT INTO src VALUES (1, 'one');\nINSERT INTO other VALUES (9, 'nine');\nINSERT INTO \"SRC\" VALUES (2, 'two');\n"),
            new ImportOptions(ImportMode.DataOnly, SourceTable: "src", TargetTable: new TableName("main", "target")), default);
        Assert.Equal(new ImportResult(2, 2, 0), result);
        Assert.Equal("one,two", Scalar("SELECT group_concat(name, ',') FROM (SELECT name FROM target ORDER BY id)"));
        Assert.Equal("0", Scalar("SELECT count(*) FROM sqlite_schema WHERE name = 'src'"));
    }

    [Fact]
    public async Task Foreign_key_checks_are_restored_after_import()
    {
        Scalar("PRAGMA foreign_keys=ON");
        await new DumpImporter(profile, db, Op()).Run(Dump(
            "CREATE TABLE parent (id INTEGER PRIMARY KEY);\nCREATE TABLE child (pid INTEGER REFERENCES parent(id));\nINSERT INTO child VALUES (7);\n"),
            new ImportOptions(DisableForeignKeys: true), default);
        Assert.Equal("1", Scalar("PRAGMA foreign_keys"));
        Assert.Equal("1", Scalar("SELECT count(*) FROM child"));
    }

    [Fact]
    public async Task Stop_cancels_and_still_restores_foreign_keys()
    {
        Scalar("PRAGMA foreign_keys=ON");
        var sql = new StringBuilder("CREATE TABLE a (id INTEGER);\n");
        for (int i = 0; i < 100; i++) sql.Append($"INSERT INTO a VALUES ({i});\n");
        using var cts = new CancellationTokenSource();
        var importer = new DumpImporter(profile, db, Op()) { AfterStatement = n => { if (n == 3) cts.Cancel(); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importer.Run(Dump(sql.ToString()), new ImportOptions(), cts.Token));
        Assert.Equal("2", Scalar("SELECT count(*) FROM a"));
        Assert.Equal("1", Scalar("PRAGMA foreign_keys"));
    }

    [Fact]
    public async Task Log_file_is_written_next_to_the_dump()
    {
        string file = Dump("CREATE TABLE a (id INTEGER);\nINSERT INTO nope VALUES (1);\n");
        await new DumpImporter(profile, db, Op()).Run(file, new ImportOptions(ContinueOnError: true, WriteLogFile: true), default);
        string[] lines = File.ReadAllLines(DumpImporter.LogFileFor(file));
        Assert.Contains(lines, l => l.Contains("line 1") && l.Contains("CREATE TABLE a"));
        Assert.Contains(lines, l => l.Contains("line 2") && l.Contains("ERROR") && l.Contains("nope"));
    }

    [Fact]
    public async Task Gzip_dumps_are_imported()
    {
        string file = Path.Combine(dir, "dump.sql.gz");
        using (var gz = new GZipStream(File.Create(file), CompressionLevel.Fastest))
            gz.Write(Encoding.UTF8.GetBytes("CREATE TABLE z (v TEXT);\nINSERT INTO z VALUES ('ok');\n"));
        await new DumpImporter(profile, db, Op()).Run(file, new ImportOptions(), default);
        Assert.Equal("ok", Scalar("SELECT v FROM z"));
    }

    [Fact]
    public void Hints_explain_common_mysql_failures()
    {
        Assert.Contains("max_allowed_packet", DumpImporter.Hint(new Exception("Got a packet bigger than 'max_allowed_packet' bytes")));
        Assert.Null(DumpImporter.Hint(new Exception("syntax error")));
    }

    [Fact]
    public async Task A_read_only_database_is_never_written()
    {
        string aux = Path.Combine(dir, "aux.db");
        using (var create = new SqliteConnection($"Data Source={aux};Pooling=False")) create.Open();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"ATTACH DATABASE '{aux}' AS aux; CREATE TABLE aux.t(id INTEGER); CREATE TABLE main.t(id INTEGER)";
            cmd.ExecuteNonQuery();
        }
        var locked = profile.WithSchemaReadOnly("aux", true);
        var op = Op();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new DumpImporter(locked, db, op)
            .Run(Dump("INSERT INTO t VALUES (1);\nINSERT INTO aux.t VALUES (2);\nINSERT INTO t VALUES (3);\n"),
                new ImportOptions(ContinueOnError: true), default));
        Assert.Equal("0", Scalar("SELECT count(*) FROM aux.t"));
        Assert.Equal("1", Scalar("SELECT count(*) FROM main.t"));
        Assert.Equal(1, op.Errors);
    }
}
