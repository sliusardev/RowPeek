using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpExporterTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("rowpeek-export-").FullName;
    private readonly Profile source;
    private readonly SqliteConnection db;

    private static readonly TableName Odd = new("main", "odd name"), Child = new("main", "child");

    public DumpExporterTests()
    {
        string file = Path.Combine(dir, "source.db");
        using (var create = new SqliteConnection($"Data Source={file};Pooling=False")) create.Open();
        source = new Profile(Guid.NewGuid(), "src", Engine.SQLite, "", 0, "", file, false);
        db = (SqliteConnection)source.CreateConnection(bulk: true);
        db.Open();
        Exec(db, """
            CREATE TABLE "odd name" (id INTEGER PRIMARY KEY, "first name" TEXT, price REAL, data BLOB, note TEXT,
              total REAL GENERATED ALWAYS AS (price * 2) VIRTUAL);
            INSERT INTO "odd name" ("first name", price, data, note) VALUES ('Привіт 👋', 1.5, X'0001FF', 'it''s' || char(10) || 'multi\path');
            INSERT INTO "odd name" ("first name", price, data, note) VALUES (NULL, NULL, NULL, NULL);
            CREATE TABLE child (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES "odd name"(id));
            INSERT INTO child (pid) VALUES (1), (2), (1);
            CREATE INDEX child_pid ON child(pid);
            CREATE TABLE log (msg TEXT);
            CREATE TRIGGER child_log AFTER INSERT ON child BEGIN INSERT INTO log VALUES (CASE WHEN NEW.pid = 1 THEN 'one' ELSE 'other' END); END;
            CREATE VIEW cheap AS SELECT id, "first name" FROM "odd name" WHERE price < 10;
            """);
    }

    public void Dispose()
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(dir, true);
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "<null>";
    }

    /// Every row of every table as SQLite quote() text, in rowid order.
    private static List<string> Snapshot(SqliteConnection c)
    {
        var rows = new List<string>();
        foreach (var table in new[] { "odd name", "child", "log" })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM \"{table}\" ORDER BY 1";
            using var r = cmd.ExecuteReader();
            var cols = Enumerable.Range(0, r.FieldCount).Select(r.GetName).ToList();
            r.Close();
            cmd.CommandText = $"SELECT {string.Join(" || '|' || ", cols.Select(n => $"quote(\"{n}\")"))} FROM \"{table}\" ORDER BY 1";
            using var q = cmd.ExecuteReader();
            while (q.Read()) rows.Add(table + ":" + q.GetString(0));
        }
        return rows;
    }

    private static LogOperation Op() => new OperationLog().Start("export", "t");

    private (Profile P, SqliteConnection Db) Target(string name = "target.db")
    {
        string file = Path.Combine(dir, name);
        using (var create = new SqliteConnection($"Data Source={file};Pooling=False")) create.Open();
        var p = new Profile(Guid.NewGuid(), "dst", Engine.SQLite, "", 0, "", file, false);
        var c = (SqliteConnection)p.CreateConnection(bulk: true);
        c.Open();
        return (p, c);
    }

    private static async Task Import(Profile p, SqliteConnection c, string file)
    {
        var result = await new DumpImporter(p, c, Op()).Run(file, new ImportOptions(), default);
        Assert.Equal(0, result.Failed);
    }

    private static string Read(string file)
    {
        using Stream raw = File.OpenRead(file);
        using Stream s = file.EndsWith(".gz") ? new GZipStream(raw, CompressionMode.Decompress) : raw;
        return new StreamReader(s, Encoding.UTF8).ReadToEnd();
    }

    private static readonly IReadOnlyList<TableName> All = [Odd, Child, new("main", "log")];

    [Fact]
    public async Task Round_trip_keeps_every_value()
    {
        string file = Path.Combine(dir, "dump.sql");
        var written = await new DumpExporter(source, db, Op()).Run(file, new ExportOptions(All, ExtrasSchemas: ["main"]), default);
        Assert.Equal([file], written);
        Assert.NotEqual(0xEF, File.ReadAllBytes(file)[0]);

        var (p, target) = Target();
        using (target)
        {
            await Import(p, target, file);
            Assert.Equal(Snapshot(db), Snapshot(target));
            Assert.Equal("1", Scalar(target, "SELECT count(*) FROM sqlite_schema WHERE type = 'index' AND name = 'child_pid'"));
            Assert.Equal("1", Scalar(target, "SELECT count(*) FROM sqlite_schema WHERE type = 'trigger' AND name = 'child_log'"));
            Assert.Equal("1", Scalar(target, "SELECT count(*) FROM cheap"));
            Assert.Equal("3", Scalar(target, "SELECT total FROM \"odd name\" WHERE id = 1"));
            // The trigger exists after the data, so the import did not fire it again.
            Assert.Equal(Scalar(db, "SELECT count(*) FROM log"), Scalar(target, "SELECT count(*) FROM log"));
            Exec(target, "INSERT INTO child (pid) VALUES (1)");
            Assert.Equal("1", Scalar(target, "SELECT count(*) FROM log"));
        }
    }

    [Fact]
    public async Task Export_over_an_existing_copy_replaces_it()
    {
        string file = Path.Combine(dir, "dump.sql");
        await new DumpExporter(source, db, Op()).Run(file, new ExportOptions(All, ExtrasSchemas: ["main"]), default);
        var (p, target) = Target();
        using (target)
        {
            await Import(p, target, file);
            await Import(p, target, file);
            Assert.Equal(Snapshot(db), Snapshot(target));
        }
    }

    [Fact]
    public async Task Structure_only_and_data_only()
    {
        string structure = Path.Combine(dir, "s.sql"), data = Path.Combine(dir, "d.sql");
        await new DumpExporter(source, db, Op()).Run(structure, new ExportOptions(All, ExportContent.StructureOnly, ExtrasSchemas: ["main"]), default);
        await new DumpExporter(source, db, Op()).Run(data, new ExportOptions(All, ExportContent.DataOnly, ExtrasSchemas: ["main"]), default);
        string s = File.ReadAllText(structure), d = File.ReadAllText(data);
        Assert.DoesNotContain(" VALUES\n(", s);
        Assert.Contains("CREATE TABLE", s);
        Assert.DoesNotContain("CREATE", d);
        Assert.DoesNotContain("DROP", d);
        Assert.Contains(" VALUES\n(", d);

        var (p, target) = Target();
        using (target)
        {
            await Import(p, target, structure);
            Assert.Equal("0", Scalar(target, "SELECT count(*) FROM \"odd name\""));
            await Import(p, target, data);
            Assert.Equal(Snapshot(db).Where(r => !r.StartsWith("log:")), Snapshot(target).Where(r => !r.StartsWith("log:")));
        }
    }

    [Fact]
    public async Task Rows_per_insert_splits_statements()
    {
        Exec(db, "INSERT INTO child (pid) VALUES (1), (2)");
        string file = Path.Combine(dir, "c.sql");
        await new DumpExporter(source, db, Op()).Run(file, new ExportOptions([Child], ExportContent.DataOnly, RowsPerInsert: 2), default);
        string text = File.ReadAllText(file);
        Assert.Equal(3, CountOf(text, "INSERT INTO"));

        await new DumpExporter(source, db, Op()).Run(file, new ExportOptions([Child], ExportContent.DataOnly, Insert: InsertStyle.IgnoreDuplicates), default);
        Assert.Equal(1, CountOf(File.ReadAllText(file), "INSERT OR IGNORE INTO"));
    }

    private static int CountOf(string text, string what) => (text.Length - text.Replace(what, "").Length) / what.Length;

    [Fact]
    public async Task File_per_table_and_gzip()
    {
        string folder = Path.Combine(dir, "out");
        Directory.CreateDirectory(folder);
        var written = await new DumpExporter(source, db, Op()).Run(folder,
            new ExportOptions(All, FilePerTable: true, Compress: true, ExtrasSchemas: ["main"]), default);
        Assert.Equal(["main.odd name.sql.gz", "main.child.sql.gz", "main.log.sql.gz", "_objects.sql.gz"], written.Select(Path.GetFileName));
        Assert.All(written, f => Assert.True(File.Exists(f)));

        var (p, target) = Target();
        using (target)
        {
            foreach (var f in written) await Import(p, target, f);
            Assert.Equal(Snapshot(db), Snapshot(target));
            Assert.Equal("1", Scalar(target, "SELECT count(*) FROM cheap"));
        }
    }

    [Fact]
    public async Task Single_compressed_file_gets_gz()
    {
        string file = Path.Combine(dir, "one.sql");
        var written = await new DumpExporter(source, db, Op()).Run(file, new ExportOptions(All, Compress: true), default);
        Assert.Equal([file + ".gz"], written);
        Assert.StartsWith("-- RowPeek", Read(written[0]));
    }

    [Fact]
    public async Task Stop_preserves_an_existing_export()
    {
        string file = Path.Combine(dir, "existing.sql");
        File.WriteAllText(file, "previous export");
        using var cts = new CancellationTokenSource();
        var exporter = new DumpExporter(source, db, Op()) { AfterRow = n => cts.Cancel() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exporter.Run(file, new ExportOptions(All), cts.Token));
        Assert.Equal("previous export", File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    [Fact]
    public async Task Stop_deletes_partial_files()
    {
        string file = Path.Combine(dir, "stop.sql");
        using var cts = new CancellationTokenSource();
        var exporter = new DumpExporter(source, db, Op()) { AfterRow = n => { if (n == 2) cts.Cancel(); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exporter.Run(file, new ExportOptions(All), cts.Token));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Header_and_log()
    {
        string file = Path.Combine(dir, "h.sql");
        var op = Op();
        await new DumpExporter(source, db, op).Run(file, new ExportOptions(All), default);
        var lines = File.ReadAllLines(file);
        Assert.StartsWith("-- RowPeek", lines[0]);
        Assert.Contains("source.db", lines[1]);
        Assert.Contains(op.Entries(), e => e.Kind == LogKind.Info && e.Text == Lang.T("{0}: {1:N0} rows", "odd name", 2L));
        Assert.Equal(1, op.Progress);
        Assert.Contains("3", op.Summary);
    }

    [Fact]
    public async Task Sqlite_tables_with_one_name_in_two_schemas_are_refused()
    {
        string other = Path.Combine(dir, "other.db");
        using (var create = new SqliteConnection($"Data Source={other};Pooling=False")) create.Open();
        Exec(db, $"ATTACH DATABASE '{other}' AS aux; CREATE TABLE aux.child (id INTEGER)");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DumpExporter(source, db, Op()).Run(Path.Combine(dir, "x.sql"), new ExportOptions([Child, new("aux", "child")]), default));
        Exec(db, "DETACH DATABASE aux");
    }

    [Fact]
    public async Task Virtual_table_shadow_tables_are_left_out()
    {
        Exec(db, "CREATE VIRTUAL TABLE docs USING fts5(body); INSERT INTO docs VALUES ('hello world'), ('bye now');");
        var tables = (await source.Tables(db, default)).Where(t => t.Table.StartsWith("docs")).ToList();
        Assert.Contains(tables, t => t.Table == "docs_data"); // the explorer lists them; the export must not copy them
        string file = Path.Combine(dir, "fts.sql");
        await new DumpExporter(source, db, Op()).Run(file, new ExportOptions(tables), default);
        Assert.DoesNotContain("docs_data", File.ReadAllText(file));

        var (p, target) = Target();
        using (target)
        {
            await Import(p, target, file);
            await Import(p, target, file); // DROP TABLE docs drops its shadow tables too
            Assert.Equal("1", Scalar(target, "SELECT count(*) FROM docs WHERE docs MATCH 'hello'"));
            Assert.Equal("2", Scalar(target, "SELECT count(*) FROM docs"));
        }
    }

    [Fact]
    public async Task Autoincrement_counters_are_kept()
    {
        Exec(db, "CREATE TABLE auto (id INTEGER PRIMARY KEY AUTOINCREMENT, v TEXT); INSERT INTO auto (v) VALUES ('a'), ('b'), ('c'); DELETE FROM auto WHERE id = 3;");
        string file = Path.Combine(dir, "auto.sql");
        await new DumpExporter(source, db, Op()).Run(file, new ExportOptions([new("main", "auto")]), default);

        var (p, target) = Target();
        using (target)
        {
            await Import(p, target, file);
            await Import(p, target, file);
            Exec(target, "INSERT INTO auto (v) VALUES ('d')");
            Assert.Equal("4", Scalar(target, "SELECT max(id) FROM auto"));
            Assert.Equal("1", Scalar(target, "SELECT count(*) FROM sqlite_sequence WHERE name = 'auto'"));
        }
    }
}
