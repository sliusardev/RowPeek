using System.Data.Common;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// Live-server tests; run with ROWPEEK_ENGINES=1. Connection settings:
/// ROWPEEK_MYSQL_HOST/PORT/USER/PASSWORD (MySQL, MariaDB, Percona) and ROWPEEK_PG_HOST/PORT/USER/PASSWORD/DATABASE.
/// A scratch database/schema named rowpeek_check is created and dropped by each test.
[Xunit.Sdk.XunitTestCaseDiscoverer("Avalonia.Headless.XUnit.AvaloniaTheoryDiscoverer", "Avalonia.Headless.XUnit")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class EngineTheoryAttribute : TheoryAttribute
{
    public EngineTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("ROWPEEK_ENGINES") != "1")
            Skip = "Set ROWPEEK_ENGINES=1 to run against live MySQL/PostgreSQL servers.";
    }
}

public partial class EngineTests
{
    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Catalog_objects(string engine)
    {
        using var s = new Server(engine);
        string N(string name) => s.Table(name);
        s.Exec($"CREATE TABLE {N("base")} (id int PRIMARY KEY)");
        s.Exec($"CREATE VIEW {N("v")} AS SELECT * FROM {N("base")}");
        var kinds = new List<string> { "triggers", "procedures", "functions", "views" };
        if (s.MySql)
        {
            s.Exec($"CREATE FUNCTION {N("f")}(a int) RETURNS int DETERMINISTIC RETURN a");
            s.Exec($"CREATE PROCEDURE {N("p")}() SELECT 1");
            s.Exec($"CREATE TRIGGER {N("tr")} BEFORE INSERT ON {N("base")} FOR EACH ROW SET NEW.id = 1");
        }
        else
        {
            if (s.Scalar("SELECT count(*) FROM pg_available_extensions WHERE name='pgcrypto'") == "1")
                s.Exec($"CREATE EXTENSION IF NOT EXISTS pgcrypto WITH SCHEMA {Scratch}");
            s.Exec($"CREATE FUNCTION {N("f")}() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$");
            s.Exec($"CREATE TRIGGER tr BEFORE INSERT ON {N("base")} FOR EACH ROW EXECUTE FUNCTION {N("f")}()");
            s.Exec($"CREATE PROCEDURE {N("p")}() LANGUAGE sql AS $$ SELECT 1 $$");
            s.Exec($"CREATE MATERIALIZED VIEW {N("mv")} AS SELECT 1 AS id");
            s.Exec($"CREATE SEQUENCE {N("seq")}");
            kinds.AddRange(["materialized views", "sequences"]);
        }
        var counts = await SchemaObjects.Counts(s.Db, s.Profile, Scratch, default);
        Assert.All(kinds, kind => Assert.Equal(1, counts[kind]));
        // All schemas in one query read the same counts; a schema without objects gets an empty set.
        const string empty = "rowpeek_check_e";
        s.Exec($"CREATE SCHEMA {empty}");
        try
        {
            var all = await SchemaObjects.Counts(s.Db, s.Profile, [s.MySql ? Scratch.ToUpperInvariant() : Scratch, empty], default);
            Assert.Equal(counts.OrderBy(c => c.Key), all[Scratch].OrderBy(c => c.Key));
            Assert.Empty(all[empty]);
        }
        finally { s.Exec($"DROP SCHEMA {empty}"); }
        using var ui = new Ui();
        var page = new DataPage(s.Profile, s.Db, new(Scratch, "v"), ui.Work) { IsView = true, Locked = true };
        await page.Load(0, default);
        page.Locked = false;
        Assert.True(page.Locked);
        var extras = await SchemaObjects.ForConsole(s.Db, s.Profile, Scratch, DumpExtras.None, default);
        if (!s.MySql)
        {
            Assert.Equal(2, extras.Routines.Count);
            Assert.Single(extras.Triggers);
        }
        foreach (var kind in kinds)
        {
            var obj = Assert.Single(await SchemaObjects.List(s.Db, s.Profile, Scratch, kind, default));
            Assert.Contains(obj.Name, await SchemaObjects.Ddl(s.Db, s.Profile, obj, default));
            if (kind == "materialized views") s.Exec(SchemaObjects.RefreshSql(s.Profile, obj));
            if (kind == "sequences")
            {
                s.Exec(SchemaObjects.ResetSql(s.Profile, obj, 42));
                Assert.Equal("42", s.Scalar($"SELECT nextval('{Scratch}.seq')"));
                Assert.Contains("last_value = 42", await SchemaObjects.Ddl(s.Db, s.Profile, obj, default));
            }
            s.Exec(SchemaObjects.DropSql(s.Profile, obj));
        }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Imported_profile_reconnects_with_session_password(string engine)
    {
        using var server = new Server(engine);
        var json = ConnectionTransfer.Export([server.Profile], true);
        var profile = ConnectionTransfer.Plan(json, []).Items.Single().Profile;
        Assert.Empty(profile.Password);
        profile.Password = server.Profile.Password;
        using var db = profile.CreateConnection();
        await profile.Open(db, default);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Copied_url_reconnects_with_session_password(string engine)
    {
        using var server = new Server(engine);
        var d = new ProfileDialog(null);
        d.ApplyUrl(ConnectionUrl.Format(server.Profile));
        var profile = d.Read(false)!;
        profile.Password = server.Profile.Password;
        using var db = profile.CreateConnection();
        await profile.Open(db, default);
        d.Close();
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Split_console_keeps_table_visible(string engine)
    {
        using var server = new Server(engine);
        server.Exec($"CREATE TABLE {server.Table("split_view")}(id INT PRIMARY KEY)");
        var window = new MainWindow();
        window.Show();
        var session = window.AddSession(server.Profile);
        session.Database = server.Db;
        try
        {
            await window.OpenTable(session, new(Scratch, "split_view"));
            var table = Assert.IsType<DataPage>(window.tabs.SelectedContent);
            var console = Assert.IsType<ConsolePage>(window.NewConsole(session, null, "SELECT 1"));
            // The test owns the connection. Do not dispose it while the console is reading the catalog.
            await console.InitialCompletions;
            window.SplitTab((TabItem)window.tabs.SelectedItem!, false);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(table.IsAttachedToVisualTree());
            Assert.Same(console, window.tabs.SelectedContent);
            Assert.True(console!.IsAttachedToVisualTree());
        }
        finally
        {
            session.Database = null;
            window.Close();
        }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Console_hints_quote_names_and_skip_system_schemas(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        s.Exec($"CREATE TABLE {s.Table("Orders Log")}(id INT PRIMARY KEY, {s.Profile.Quote("Total")} INT, plain_col INT)");
        var page = new ConsolePage(s.Profile, s.Db, null, ui.Work);
        ui.Window.Content = page;
        await page.InitialCompletions;
        await ui.Idle();
        Assert.Null(ui.Failure);
        var hints = page.Hints;
        string table = hints.Keys.Single(k => k.Equals("Orders Log", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(s.Profile.Quote(table), hints[table]);
        Assert.Equal($"{Scratch}.{s.Profile.Quote(table)}", hints[$"{Scratch}.{table}"]);
        Assert.Equal(engine == "postgresql" ? "\"Total\"" : "Total", hints["Total"]); // PostgreSQL folds bare names to lower case
        Assert.Equal("plain_col", hints["plain_col"]);
        Assert.DoesNotContain(hints.Keys, k => k.StartsWith("information_schema.", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("pg_catalog.", StringComparison.OrdinalIgnoreCase) || k.StartsWith("mysql.", StringComparison.OrdinalIgnoreCase));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Saved_query_runs_on_remembered_database(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        var page = new ConsolePage(s.Profile, s.Db, null, ui.Work, schemas: ["other", Scratch], schema: "other");
        ui.Window.Content = page;
        await ui.Idle();
        await page.UseSaved(new(SavedQueriesTests.Sample(s.Profile.Id) with { Sql = "SELECT 42", Database = Scratch }, true, false));
        Assert.Null(ui.Failure);
        Assert.Equal(Scratch, page.Database);
        Assert.Equal("42", page.results.Shown!.Rows.Single()[0]?.ToString());
        var missing = SavedQueriesTests.Sample(s.Profile.Id) with { Sql = "SELECT 99", Database = "missing_schema" };
        await page.UseSaved(new(missing, true, false));
        Assert.Equal("42", page.results.Shown!.Rows.Single()[0]?.ToString());
        Assert.Null(page.Database);
        var fresh = new ConsolePage(s.Profile, s.Db, null, ui.Work, text: missing.Sql,
            schemas: [Scratch], schema: missing.Database, source: missing);
        ui.Window.Content = fresh;
        await ui.Idle();
        Assert.Null(fresh.Database);
        await ui.Click(fresh.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        Assert.Null(fresh.results.Shown);
        await fresh.RunSaved();
        Assert.Null(fresh.results.Shown);
        fresh.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Items.Contains(Scratch)).SelectedItem = Scratch;
        await ui.Click(fresh.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        Assert.Equal("99", fresh.results.Shown!.Rows.Single()[0]?.ToString());
        Assert.Null(ui.Failure);
    }

    private const string Scratch = "rowpeek_check";

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Built_date_range_matches_expected_rows(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string table = s.Table("date_range");
        s.Exec($"CREATE TABLE {table}(id INT PRIMARY KEY, d DATE); INSERT INTO {table} VALUES (1,'2024-01-01'),(2,'2024-10-10')");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "date_range");
        Assert.DoesNotContain("contains", FilterBuilder.Operators(typeof(int)));
        page.where.Text = FilterBuilder.Where([new(false, "d", "BETWEEN", "2024-01-01", "2024-03-01")], _ => typeof(DateTime));
        await page.ApplyFilters();
        Assert.Null(ui.Failure);
        Assert.Equal("1", Assert.Single(page.Rows())[0].Value);
    }
    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Duplicate_and_copy_insert_round_trip_on_server(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string table = s.Table("copy_rows");
        string identity = s.MySql ? "INT AUTO_INCREMENT" : "INT GENERATED BY DEFAULT AS IDENTITY";
        string serial = s.MySql ? "" : ", serial_value SERIAL";
        s.Exec($"CREATE TABLE {table}(id {identity} PRIMARY KEY, title VARCHAR(80){serial})");
        s.Exec($"INSERT INTO {table}(title) VALUES ('original')");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "copy_rows");
        await page.DuplicateRows([page.Rows().Single()], default);
        var duplicate = page.Rows().Single(r => r.Inserted);
        Assert.True(duplicate[0].IsDefault);
        if (!s.MySql) Assert.True(duplicate[2].IsDefault);
        duplicate[1].Set("copied");
        await page.Submit();
        Assert.Null(ui.Failure);
        page.Grid().SelectedIndex = 1;
        string sql = Assert.IsType<string>(await page.CopyText("SQL INSERT"));
        s.Exec($"DELETE FROM {table} WHERE id=2");
        s.Exec(sql);
        Assert.Equal("copied", s.Scalar($"SELECT title FROM {table} WHERE id=2"));
    }
    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Production_write_requires_confirmation_before_execution(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string table = s.Table("guarded");
        s.Exec($"CREATE TABLE {table}(n INT); INSERT INTO {table} VALUES (1)");
        bool allow = false;
        var page = new ConsolePage(s.Profile with { Tier = DeploymentTier.Production }, s.Db, null, ui.Work,
            text: $"DELETE FROM {table}") { ConfirmRun = _ => Task.FromResult(allow) };
        ui.Window.Content = page;
        await ui.Idle();
        var run = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run"));
        await ui.Click(run);
        Assert.Equal("1", s.Scalar($"SELECT COUNT(*) FROM {table}"));
        allow = true;
        await ui.Click(run);
        Assert.Null(ui.Failure);
        Assert.Equal("0", s.Scalar($"SELECT COUNT(*) FROM {table}"));
    }
    [EngineTheory, InlineData("postgresql")]
    public async Task A_type_created_in_the_console_can_be_read_right_away(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string type = $"{s.Profile.Quote(Scratch)}.feeling", table = s.Table("felt");
        var page = new ConsolePage(s.Profile, s.Db, null, ui.Work,
            text: $"CREATE TYPE {type} AS ENUM ('calm', 'glad'); CREATE TABLE {table}(id int PRIMARY KEY, f {type}); INSERT INTO {table} VALUES (1, 'glad')");
        ui.Window.Content = page; await ui.Idle();
        var run = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll"));
        await ui.Click(run);
        Assert.Null(ui.Failure);
        var data = await ui.Open(s.Profile, s.Db, Scratch, "felt");
        Assert.Null(ui.Failure);
        Assert.Equal("glad", data.Rows()[0][1].Display);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Console_runs_the_routine_under_the_caret(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string routine = s.Table("caret_routine");
        string sql = s.MySql ? $"DELIMITER ;;\nCREATE PROCEDURE {routine}() BEGIN SELECT 32; END;;\nDELIMITER ;"
            : $"CREATE FUNCTION {routine}() RETURNS integer AS $$ BEGIN RETURN 32; END; $$ LANGUAGE plpgsql;";
        var page = new ConsolePage(s.Profile, s.Db, null, ui.Work, text: "SELECT 1;\n" + sql);
        ui.Window.Content = page; await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        editor.CaretOffset = editor.Text.IndexOf("32", StringComparison.Ordinal);
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        Assert.Null(ui.Failure);
        Assert.Equal("32", s.Scalar(s.MySql ? $"CALL {routine}()" : $"SELECT {routine}()"));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public void Formatted_sql_gives_the_same_result_on_the_server(string engine)
    {
        using var s = new Server(engine);
        string t = s.Table("fmt");
        s.Exec($"CREATE TABLE {t}(id INT PRIMARY KEY, label TEXT, n INT)");
        s.Exec($"INSERT INTO {t} VALUES(1,'a;b',10),(2,'--x',20),(3,'it''s',30),(4,'zzz',-5)");
        var kind = s.MySql ? Engine.MySQL : Engine.PostgreSQL;
        foreach (var sql in new[]
        {
            $"select count(*) from {t} x left join {t} y on y.id=x.id and y.n>-1 where x.label in ('a;b','--x','it''s') and (x.n between 5 and 25 or x.label like 'it%') and x.id in (select id from {t} where n>=-1) -- tail\n",
            $"with a as (select id,n from {t} where n>0) select sum(case when a.n>10 then 1 else 0 end)+count(*) from a order by 1 limit 1",
            $"select count(*) from (select label from {t} group by label having count(*)>=1) q where label<>'it''s'"
        })
        {
            string? formatted = SqlFormatter.Format(sql, kind);
            Assert.NotNull(formatted);
            Assert.NotEqual(sql, formatted);
            Assert.Equal(s.Scalar(sql), s.Scalar(formatted));
        }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Full_export_streams_fifty_thousand_rows_to_csv_and_json(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string t = s.Table("big");
        s.Exec(s.MySql
            ? $"CREATE TABLE {t}(id INT PRIMARY KEY, label VARCHAR(100), amount DECIMAL(10,2), born DATE, data BLOB)"
            : $"CREATE TABLE {t}(id INT PRIMARY KEY, label VARCHAR(100), amount numeric(10,2), born DATE, data bytea)");
        const string digits = "(SELECT 0 AS d UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9)";
        string born = s.MySql ? "DATE_ADD('2020-01-01', INTERVAL i % 365 DAY)" : "DATE '2020-01-01' + CAST(i % 365 AS INT)";
        string data = s.MySql ? "UNHEX('00FF10')" : "decode('00FF10', 'hex')";
        s.Exec($"INSERT INTO {t} SELECT i, CASE WHEN i % 7 = 0 THEN NULL ELSE CONCAT('Рядок ', i) END, i * 1.25, {born}, CASE WHEN i % 5 = 0 THEN NULL ELSE {data} END "
            + $"FROM (SELECT a.d + b.d * 10 + c.d * 100 + e.d * 1000 + f.d * 10000 + 1 AS i FROM {digits} a, {digits} b, {digits} c, {digits} e, {digits} f) x WHERE i <= 50000");
        Assert.Equal("50000", s.Scalar($"SELECT COUNT(*) FROM {t}"));
        var page = await ui.Open(s.Profile, s.Db, Scratch, "big");
        string csvFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rowpeek-big-" + Guid.NewGuid() + ".csv");
        string jsonFile = System.IO.Path.ChangeExtension(csvFile, ".json");
        try
        {
            page.AskExport = d => { d.path.Text = csvFile; return Task.FromResult(d.Request); };
            await page.ExportAll();
            await ui.Idle();
            Assert.Null(ui.Failure);
            var lines = File.ReadAllLines(csvFile);
            Assert.Equal(50001, lines.Length);
            Assert.Equal("id,label,amount,born,data", lines[0]);
            Assert.StartsWith("1,Рядок 1,1.25,", lines[1]);
            Assert.EndsWith(",0x00FF10", lines[1]);
            Assert.StartsWith("7,,8.75,", lines[7]); // NULL label
            Assert.EndsWith(",", lines[5]);            // NULL data
            Assert.StartsWith("50000,Рядок 50000,62500.00,", lines[^1]);

            page.AskExport = d => { d.format.SelectedIndex = (int)ExportFormat.Json; d.path.Text = jsonFile; return Task.FromResult(d.Request); };
            await page.ExportAll();
            await ui.Idle();
            Assert.Null(ui.Failure);
            var rows = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(jsonFile)).RootElement;
            Assert.Equal(50000, rows.GetArrayLength());
            Assert.Equal("Рядок 1", rows[0].GetProperty("label").GetString());
            Assert.Equal(1.25m, rows[0].GetProperty("amount").GetDecimal());
            Assert.Equal("0x00FF10", rows[0].GetProperty("data").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, rows[6].GetProperty("label").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, rows[4].GetProperty("data").ValueKind);

            // a console result cut at 100 rows is read again whole, and as a stream
            var console = new ConsolePage(s.Profile, s.Db, null, ui.Work, schemas: [Scratch], schema: Scratch);
            ui.Window.Content = console; await ui.Idle();
            console.GetVisualDescendants().OfType<TextEditor>().First().Text = "SELECT id, label FROM big ORDER BY id";
            await ui.Click(console.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
            Assert.Null(ui.Failure);
            Assert.True(console.results.Shown!.More);
            string text = await console.ExportTo(ui, ExportFormat.Csv);
            Assert.Equal(50001, text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        }
        finally { File.Delete(csvFile); File.Delete(jsonFile); }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Row_form_stages_and_saves_text(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string t = s.Table("records");
        s.Exec($"CREATE TABLE {t}(id INT PRIMARY KEY, label TEXT); INSERT INTO {t} VALUES(1,'old')");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "records");
        bool open = UiSettings.RowFormOpen, value = UiSettings.ValueOpen;
        try
        {
            page.Grid().SelectedIndex = 0;
            page.showForm.IsChecked = true;
            await ui.Idle();
            var field = page.form.GetVisualDescendants().OfType<TextBox>().Single(b => Equals(b.Tag, 1));
            field.Focus();
            field.Text = "new label";
            page.form.filter.Focus();
            await page.Submit();
            Assert.Null(ui.Failure);
            Assert.Equal("new label", s.Scalar($"SELECT label FROM {t}"));
            Assert.Equal(0, page.Grid().SelectedIndex);
        }
        finally { UiSettings.SaveRowForm(open, UiSettings.RowFormWidth); UiSettings.SaveValuePanel(value, UiSettings.ValueWidth); }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Preview_sql_matches_save(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string t = s.Table("preview");
        string seed = $"INSERT INTO {t} VALUES (1,'before','2024-02-29',12,'[]')";
        s.Exec($"CREATE TABLE {t} (id INT PRIMARY KEY, label TEXT, d DATE, n INT, j JSON); {seed}");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "preview");
        var row = page.Rows().Single();
        row[1].Set(@"O'Brien\x"); row[2].Set("2026-12-08"); row[3].Set("27"); row[4].Set("[2]");
        string? sql = null;
        page.ConfirmChanges = (_, preview) => { sql = preview.Full; return Task.FromResult(true); };
        await page.Submit();
        Assert.Null(ui.Failure);
        string[] Snapshot() => new[] { "label", "d", "n", "j" }.Select(c => s.Scalar($"SELECT {c} FROM {t}")).ToArray();
        var expected = Snapshot();
        s.Exec($"DELETE FROM {t}; {seed}");
        s.Exec(Assert.IsType<string>(sql));
        Assert.Equal(expected, Snapshot());
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Csv_import_converts_server_types_and_recovers_the_transaction(string engine)
    {
        using var s = new Server(engine);
        string table = s.Table("typed_csv");
        bool pg = engine == "postgresql";
        s.Exec($"CREATE TABLE {table}(i INT PRIMARY KEY, n NUMERIC(8,2), b BOOLEAN, d DATE, ts TIMESTAMP, j {(pg ? "JSONB" : "JSON")}, u {(pg ? "UUID" : "CHAR(36)")}, label TEXT)");
        string path = Path.GetTempFileName();
        try
        {
            string[] names = ["i", "n", "b", "d", "ts", "j", "u", "label"];
            string Row(string i, string b) => $"{i};1.25;{b};2026-12-09;2026-12-09 10:11:12;[1];2752c24c-d6d1-4eaf-989b-ae57f962ec18;Київ";
            File.WriteAllLines(path, [string.Join(';', names), Row("1", pg ? "true" : "1"), Row(pg ? "oops" : "1", "1"), Row("2", pg ? "t" : "0")]);
            var options = new CsvImportOptions(new(System.Text.Encoding.UTF8, ';', '"', true, 0),
                names.Select((name, i) => new CsvMapping(name, i)).ToArray(), true, null, false, 1000, true);
            var op = new LogOperation("csv", "test");
            Assert.Equal(new CsvImportResult(2, 1), await new CsvImporter(s.Profile, s.Db, op).Run(path, new(Scratch, "typed_csv"), options, default));
            Assert.Contains(op.Entries(), e => e.Line == 3);
            Assert.Equal("Київ", s.Scalar($"SELECT label FROM {table} WHERE i=2 AND n=1.25"));
        }
        finally { File.Delete(path); }
    }

    private static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    private static Profile Admin(string engine) => engine == "mysql"
        ? new Profile(Guid.NewGuid(), "mysql", Engine.MySQL, Env("ROWPEEK_MYSQL_HOST", "127.0.0.1"), int.Parse(Env("ROWPEEK_MYSQL_PORT", "3306")),
            Env("ROWPEEK_MYSQL_USER", "root"), "", false) { Password = Env("ROWPEEK_MYSQL_PASSWORD", "") }
        : new Profile(Guid.NewGuid(), "pg", Engine.PostgreSQL, Env("ROWPEEK_PG_HOST", "127.0.0.1"), int.Parse(Env("ROWPEEK_PG_PORT", "5432")),
            Env("ROWPEEK_PG_USER", "postgres"), Env("ROWPEEK_PG_DATABASE", "postgres"), false) { Password = Env("ROWPEEK_PG_PASSWORD", "") };

    private sealed class Server : IDisposable
    {
        public DbConnection Admin { get; }
        public Profile Profile { get; }
        public DbConnection Db { get; }
        public bool MySql { get; }
        public string Table(string name) => $"{Profile.Quote(Scratch)}.{Profile.Quote(name)}";

        public Server(string engine)
        {
            var admin = Admin(engine);
            MySql = admin.Engine == Engine.MySQL;
            Admin = admin.CreateConnection();
            Admin.Open();
            Exec(MySql ? $"DROP DATABASE IF EXISTS {Scratch}" : $"DROP SCHEMA IF EXISTS {Scratch} CASCADE");
            Exec(MySql ? $"CREATE DATABASE {Scratch}" : $"CREATE SCHEMA {Scratch}");
            // MySQL: the database name differs in case on purpose (lower_case_table_names on Windows/macOS).
            Profile = MySql ? admin with { Database = Scratch.ToUpperInvariant() } : admin;
            Profile.Password = admin.Password;
            Db = Profile.CreateConnection();
            Db.Open();
        }

        public void Exec(string sql)
        {
            using var cmd = Admin.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public string Scalar(string sql)
        {
            using var cmd = Admin.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar() switch
            {
                null => "<none>", DBNull => "<NULL>", bool b => b ? "1" : "0", DateTime d => d.ToString("yyyy-MM-dd"),
                MySqlConnector.MySqlDateTime m => m.IsValidDateTime ? m.GetDateTime().ToString("yyyy-MM-dd") : "0000-00-00",
                var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!
            };
        }

        public void Dispose()
        {
            Db.Dispose();
            Exec(MySql ? $"DROP DATABASE IF EXISTS {Scratch}" : $"DROP SCHEMA IF EXISTS {Scratch} CASCADE");
            Admin.Dispose();
        }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Explain_and_analyze_leave_data_unchanged(string engine)
    {
        using var s = new Server(engine);
        string t = s.Table("items");
        s.Exec($"CREATE TABLE {t}(id INT PRIMARY KEY, n INT)");
        s.Exec($"INSERT INTO {t} VALUES(1,2)");
        foreach (string column in new[] { "id", "n" })
            foreach (bool analyze in new[] { false, true })
            {
                var plan = await QueryPlan.Explain(s.Db, s.Profile, $"SELECT * FROM {t} WHERE {column}=1", analyze, default);
                Assert.NotEmpty(plan.Text);
            }
        string update = engine == "mysql" ? $"UPDATE {t} a JOIN {t} b ON a.id=b.id SET a.n=9" : $"UPDATE {t} SET n=9";
        await QueryPlan.Explain(s.Db, s.Profile, update, true, default);
        Assert.Equal("2", s.Scalar($"SELECT n FROM {t}"));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Analyze_refuses_to_touch_a_transaction_opened_in_the_console(string engine)
    {
        using var s = new Server(engine);
        string t = s.Table("items");
        s.Exec($"CREATE TABLE {t}(id INT PRIMARY KEY, n INT)");
        s.Exec($"INSERT INTO {t} VALUES(1,2)");
        object? OnConsole(string sql)
        {
            using var cmd = s.Db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }
        OnConsole(engine == "mysql" ? "START TRANSACTION" : "BEGIN");
        OnConsole($"UPDATE {t} SET n=5");
        // Beginning our own transaction would commit (MySQL) or our rollback would discard (PostgreSQL) the user's work.
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueryPlan.Explain(s.Db, s.Profile, $"SELECT * FROM {t}", true, default));
        Assert.Equal("5", Convert.ToString(OnConsole($"SELECT n FROM {t}")));
        OnConsole("ROLLBACK");
        Assert.Equal("2", Convert.ToString(OnConsole($"SELECT n FROM {t}")));
        // Plain EXPLAIN runs nothing, so it stays available inside the transaction.
        OnConsole(engine == "mysql" ? "START TRANSACTION" : "BEGIN");
        Assert.NotEmpty((await QueryPlan.Explain(s.Db, s.Profile, $"SELECT * FROM {t}", false, default)).Text);
        OnConsole("ROLLBACK");
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Console_updates_base_columns_by_key(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string t = s.Table("items");
        s.Exec($"CREATE TABLE {t}(id INT PRIMARY KEY, title VARCHAR(20), data JSON)");
        s.Exec($"INSERT INTO {t} VALUES(1,'before','[1]')");
        var page = new ConsolePage(s.Profile, s.Db, null, ui.Work, text: $"SELECT id,title AS label,data FROM {t} WHERE id=1");
        ui.Window.Content = page;
        await ui.Idle();
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        Assert.Null(ui.Failure);
        var result = Assert.IsType<DataPage>(page.ResultEditor);
        result.ConfirmChanges = (_, _) => Task.FromResult(true);
        result.Rows()[0][1].Set("after");
        result.Rows()[0][2].Set("[2]");
        await result.Submit();
        Assert.Null(ui.Failure);
        Assert.Equal("after", page.ResultEditor!.Rows()[0][1].Display);
        Assert.Equal("[2]", s.Scalar($"SELECT data FROM {t}"));
        await page.UseHistory(new(new(DateTimeOffset.Now, s.Profile.Id, s.Profile.Name, null,
            $"SELECT a.id,b.title FROM {t} a, {t} b", 0, 1, QueryOutcome.Succeeded), true));
        Assert.Null(ui.Failure);
        Assert.Null(page.ResultEditor);
        await page.UseHistory(new(new(DateTimeOffset.Now, s.Profile.Id, s.Profile.Name, null,
            $"SELECT a.*, b.title FROM {t} a JOIN {t} b ON a.id=b.id", 0, 1, QueryOutcome.Succeeded), true));
        Assert.Null(ui.Failure);
        Assert.Null(page.ResultEditor);
        if (s.MySql)
        {
            // STRAIGHT_JOIN is a join too: the title shown next to id 1 belongs to row 2.
            await page.UseHistory(new(new(DateTimeOffset.Now, s.Profile.Id, s.Profile.Name, null,
                $"SELECT a.id, b.title FROM {t} a STRAIGHT_JOIN {t} b ON b.id=a.id", 0, 1, QueryOutcome.Succeeded), true));
            Assert.Null(ui.Failure);
            Assert.Null(page.ResultEditor);
            // System tables have keys, but editing mysql.user from a result grid is never intended.
            await page.UseHistory(new(new(DateTimeOffset.Now, s.Profile.Id, s.Profile.Name, null,
                "SELECT Host, User FROM mysql.user", 0, 1, QueryOutcome.Succeeded), true));
            Assert.Null(ui.Failure);
            Assert.Null(page.ResultEditor);
        }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Wide_numeric_cells_keep_their_full_text(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string t = s.Table("numbers");
        const string exact = "12345678901234567890123456789012345.123456789012345678901234567891";
        s.Exec($"CREATE TABLE {t}(id INT PRIMARY KEY, n DECIMAL(65,30)); INSERT INTO {t} VALUES (1,{exact})");
        if (!s.MySql) s.Exec($"INSERT INTO {t} VALUES (2,'NaN')");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "numbers");
        Assert.Equal(exact, page.Rows()[0][1].Display);
        if (!s.MySql) Assert.Equal("NaN", page.Rows()[1][1].Display);
        var console = new ConsolePage(s.Profile, s.Db, null, ui.Work, text: $"SELECT n FROM {t} ORDER BY id");
        ui.Window.Content = console;
        await ui.Idle();
        await ui.Click(console.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        Assert.Null(ui.Failure);
        Assert.Equal(exact, console.Grid().ItemsSource.Cast<string?[]>().First()[0]);
    }

    [EngineTheory, InlineData("postgresql")]
    public async Task Postgres_edits_columns_without_equality(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string t = s.Table("documents");
        s.Exec($"CREATE TABLE {t}(id INT PRIMARY KEY, j json, x xml, pt point); INSERT INTO {t} VALUES (1,'[]','<a/>','(1,2)')");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "documents");
        var row = Assert.Single(page.Rows());
        row[1].Set("[1]");
        row[2].Set("<b/>");
        row[3].Set("(2,3)");
        await ui.Click(page.save);
        Assert.Null(ui.Failure);
        Assert.Equal("[1]|<b/>|(2,3)", s.Scalar($"SELECT j::text || '|' || x::text || '|' || pt::text FROM {t}"));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Single_precision_columns_can_be_edited_and_filtered(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string t = s.Table("measures");
        string type = engine == "mysql" ? "FLOAT" : "real";
        s.Exec($"CREATE TABLE {t}(id INT PRIMARY KEY, f {type}, note VARCHAR(10)); INSERT INTO {t} VALUES (1, 0.1, 'a'), (2, 0.2, 'b')");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "measures");
        int f = page.Column("f");
        page.where.Text = "f = " + page.FilterLiteral(page.Rows()[0][f].Original, f);
        await page.ApplyFilters(); await ui.Idle();
        var row = Assert.Single(page.Rows());
        row[f].Set("0.5");
        await ui.Click(page.save);
        Assert.Null(ui.Failure);
        Assert.Equal("0.5", s.Scalar($"SELECT f FROM {t} WHERE id = 1"));
    }

    [EngineTheory, InlineData("postgresql")]
    public async Task Postgres_arrays_hstore_and_bit_strings_show_as_postgres_text(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        s.Exec("CREATE EXTENSION IF NOT EXISTS hstore");
        ((Npgsql.NpgsqlConnection)s.Db).ReloadTypes();
        string t = s.Table("shapes");
        s.Exec($$$"""
            CREATE TABLE {{{t}}}(id INT PRIMARY KEY, n int[], w text[], m int[][], h hstore, b varbit);
            INSERT INTO {{{t}}} VALUES (1, '{1,2}', ARRAY['a b', NULL, 'q"x', ''], '{{1,2},{3,4}}', 'k=>v, z=>NULL', B'0101');
            INSERT INTO {{{t}}} VALUES (2, '{3}', '{c}', NULL, NULL, B'1');
            """);
        var page = await ui.Open(s.Profile, s.Db, Scratch, "shapes");
        var row = page.Rows()[0];
        Assert.Equal("{1,2}", row[1].Display);
        Assert.Equal("{\"a b\",NULL,\"q\\\"x\",\"\"}", row[2].Display);
        Assert.Equal("{{1,2},{3,4}}", row[3].Display);
        Assert.Contains("\"k\"=>\"v\"", row[4].Display);
        Assert.Contains("\"z\"=>NULL", row[4].Display);
        Assert.Equal("0101", row[5].Display);
        page.where.Text = "n = " + page.FilterLiteral(row[1].Original, 1) + " AND w = " + page.FilterLiteral(row[2].Original, 2)
            + " AND h = " + page.FilterLiteral(row[4].Original, 4) + " AND b = " + page.FilterLiteral(row[5].Original, 5);
        await page.ApplyFilters(); await ui.Idle();
        row = Assert.Single(page.Rows());
        row[1].Set("{7,8}");
        row[2].Set("{d}");
        row[4].Set("k=>w");
        row[5].Set("11");
        await ui.Click(page.save);
        Assert.Null(ui.Failure);
        Assert.Equal("{7,8}|{d}|\"k\"=>\"w\"|11", s.Scalar($"SELECT n::text || '|' || w::text || '|' || h::text || '|' || b::text FROM {t} WHERE id = 1"));
    }

    private static Server Stock(string engine)
    {
        var s = new Server(engine);
        string boolType = s.MySql ? "TINYINT(1)" : "BOOLEAN", yes = s.MySql ? "1" : "TRUE", no = s.MySql ? "0" : "FALSE";
        s.Exec($"""
            CREATE TABLE {s.Table("stock")}(site INT NOT NULL, sku INT NOT NULL, title VARCHAR(40) NULL, active {boolType} NOT NULL DEFAULT {yes},
              note VARCHAR(20) NOT NULL DEFAULT 'n/a', created DATE NULL, {s.Profile.Quote("first name")} VARCHAR(20) NULL, PRIMARY KEY(site, sku))
            """);
        s.Exec($"INSERT INTO {s.Table("stock")}(site,sku,title,active,created,{s.Profile.Quote("first name")}) VALUES"
            + $"(1,1,'Alpha',{yes},'2020-01-05','Zed'),(2,1,'Bravo',{no},'2021-02-06','Amy'),(3,2,'Charlie',{yes},'2022-03-07','Bob')");
        return s;
    }

    private static TableRow Site(DataPage page, int site) => page.Rows().Single(r => Convert.ToInt32(r[0].Original) == site);

    [EngineTheory, InlineData("mysql")]
    public async Task MySql_grid_reads_char36_and_tinyint_as_stored(string engine)
    {
        using var s = new Server(engine);
        using var ui = new Ui();
        s.Exec($"CREATE TABLE {s.Table("raw_values")}(label CHAR(36), amount TINYINT(1))");
        s.Exec($"INSERT INTO {s.Table("raw_values")} VALUES ('plain text',5)");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "raw_values");
        var row = Assert.Single(page.Rows());
        Assert.Equal("plain text", row[0].Display);
        Assert.Equal("5", row[1].Display);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Edit_table_structure(string engine)
    {
        using var s = new Server(engine);
        var t = new TableName(Scratch, "draft");
        var p = s.Profile;
        var model = new TableStructure([new("id", "int", false, null, true, true, null),
            new("title", "varchar(40)", true, "it's ok", false, false, "note"),
            new("obsolete", "int", true, null, false, false, null)], [], [], []);
        await TableDdl.Execute(s.Db, p, TableDdl.Create(p, t, model), default);
        var name = s.Table("draft");
        s.Exec($"INSERT INTO {name}(title) VALUES ('saved')");
        var b = await TableStructure.Load(s.Db, p, t, default);
        var a = b with
        {
            Columns = [b.Columns[0], b.Columns[1] with { Name = "caption", Type = "varchar(90)", Nullable = false },
                new("parent", "int", true, null, false, false, null)],
            Indexes = [.. b.Indexes, new("by_caption", KeyKind.UniqueIndex, ["caption DESC"]) { Where = s.MySql ? "" : "id > 0" }],
            ForeignKeys = [new("ref_parent", KeyKind.Foreign, ["parent"], t, ["id"]) { Delete = "CASCADE" }]
        };
        var ddl = TableDdl.Alter(p, t, b, a);
        if (s.MySql) Assert.Single(ddl);
        await TableDdl.Execute(s.Db, p, ddl, default);
        var result = await TableStructure.Load(s.Db, p, t, default);
        Assert.Equal(["id", "caption", "parent"], result.Columns.Select(c => c.Name));
        Assert.Equal("note", result.Columns[1].Comment);
        Assert.False(result.Columns[1].Nullable);
        Assert.Equal("CASCADE", Assert.Single(result.ForeignKeys).Delete);
        var index = Assert.Single(result.Indexes, k => k.Name == "by_caption");
        if (!s.MySql)
        {
            Assert.Contains("id", index.Where);
            Assert.Equal("caption DESC", Assert.Single(index.Columns));
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => TableDdl.Execute(s.Db, p,
                [$"ALTER TABLE {name} DROP COLUMN caption", $"ALTER TABLE {name} ADD COLUMN id int"], default));
        }
        Assert.Equal("saved", s.Scalar($"SELECT caption FROM {name}"));
        s.Exec($"INSERT INTO {name}(parent) VALUES (1)");
        Assert.Equal("it's ok", s.Scalar($"SELECT caption FROM {name} WHERE parent=1"));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Structure_edits_keep_expression_defaults_and_renew_foreign_keys(string engine)
    {
        using var s = new Server(engine);
        var p = s.Profile;
        var t = new TableName(Scratch, "kept");
        s.Exec($"CREATE TABLE {s.Table("parent")}(id int PRIMARY KEY)");
        string uuid = s.MySql ? "varchar(36) DEFAULT (uuid())" : "text DEFAULT gen_random_uuid()::text";
        s.Exec($"CREATE TABLE {s.Table("kept")}(id int PRIMARY KEY, u {uuid}, pid int, CONSTRAINT fk_kept FOREIGN KEY (pid) REFERENCES {s.Table("parent")}(id))");
        var b = await TableStructure.Load(s.Db, p, t, default);
        await TableDdl.Execute(s.Db, p, TableDdl.Alter(p, t, b, b with
        {
            Columns = b.Columns.Select(c => c.Name == "u" ? c with { Comment = "token" } : c).ToList(),
            ForeignKeys = [b.ForeignKeys[0] with { Delete = "CASCADE" }]
        }), default);
        var result = await TableStructure.Load(s.Db, p, t, default);
        Assert.Equal("token", result.Columns[1].Comment);
        Assert.Contains("uuid", result.Columns[1].Default);
        Assert.Equal("CASCADE", Assert.Single(result.ForeignKeys).Delete);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Structure_edits_keep_bit_and_binary_defaults(string engine)
    {
        using var s = new Server(engine);
        var p = s.Profile;
        var t = new TableName(Scratch, "bits");
        string name = s.Table("bits");
        s.Exec(s.MySql
            ? $"CREATE TABLE {name}(id int PRIMARY KEY, a bit(3) DEFAULT b'101', b varbinary(4) DEFAULT 'ab', c varchar(9) DEFAULT '0x12')"
            : $"CREATE TABLE {name}(id int PRIMARY KEY, a bit(3) DEFAULT B'101', b bytea DEFAULT '\\x6162', c varchar(9) DEFAULT '0x12')");
        var b = await TableStructure.Load(s.Db, p, t, default);
        // Touch every column so each definition is written again.
        await TableDdl.Execute(s.Db, p, TableDdl.Alter(p, t, b, b with { Columns = b.Columns.Select(c => c with { Comment = "x" }).ToList() }), default);
        s.Exec($"INSERT INTO {name}(id) VALUES (1)");
        Assert.Equal("5", s.Scalar(s.MySql ? $"SELECT a + 0 FROM {name}" : $"SELECT a::int FROM {name}"));
        Assert.Equal("ab", s.Scalar(s.MySql ? $"SELECT CAST(b AS char) FROM {name}" : $"SELECT convert_from(b, 'UTF8') FROM {name}"));
        Assert.Equal("0x12", s.Scalar($"SELECT c FROM {name}"));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Renamed_indexes_keep_prefixes_and_expressions(string engine)
    {
        using var s = new Server(engine);
        var p = s.Profile;
        var t = new TableName(Scratch, "parts");
        string name = s.Table("parts");
        s.Exec($"CREATE TABLE {name}(id int PRIMARY KEY, title varchar(80), code varchar(20))");
        s.Exec(s.MySql
            ? $"CREATE INDEX ix_parts ON {name} (title(10), code DESC)"
            : $"CREATE INDEX ix_parts ON {name} (lower(title), code DESC)");
        if (!s.MySql)
        {
            s.Exec($"CREATE INDEX ix_pattern ON {name} (code text_pattern_ops)");
            // A collation the column or expression derives is not an explicit one; only the explicit one is fixed.
            s.Exec($"ALTER TABLE {name} ADD tag varchar(20) COLLATE \"C\"");
            s.Exec($"CREATE INDEX ix_tag_lower ON {name} (lower(tag))");
            s.Exec($"CREATE INDEX ix_tag ON {name} (tag) WHERE code COLLATE \"C\" > 'a'");
            s.Exec($"CREATE INDEX ix_code_c ON {name} (code COLLATE \"C\")");
        }
        if (s.MySql && !s.Db.ServerVersion.Contains("MariaDB") && !s.Db.ServerVersion.StartsWith("5."))
            s.Exec($"CREATE INDEX ix_expr ON {name} ((lower(code)))");
        var b = await TableStructure.Load(s.Db, p, t, default);
        var before = b.Indexes.Where(k => k.Name != "PRIMARY" && !k.Name.EndsWith("_pkey")).ToList();
        Assert.Equal(s.MySql ? ["title(10)", "code DESC"] : ["(lower(title::text))", "code DESC"],
            Assert.Single(before, k => k.Name == "ix_parts").Columns);
        if (!s.MySql)
        {
            Assert.True(Assert.Single(before, k => k.Name == "ix_pattern").Fixed);
            Assert.True(Assert.Single(before, k => k.Name == "ix_code_c").Fixed);
            Assert.False(Assert.Single(before, k => k.Name == "ix_tag_lower").Fixed);
            Assert.False(Assert.Single(before, k => k.Name == "ix_tag").Fixed);
        }
        var renamed = b with { Indexes = b.Indexes.Select(k => k.Fixed || k.Kind == KeyKind.UniqueIndex ? k : k with { Name = k.Name + "_2" }).ToList() };
        await TableDdl.Execute(s.Db, p, TableDdl.Alter(p, t, b, renamed), default);
        var after = (await TableStructure.Load(s.Db, p, t, default)).Indexes;
        foreach (var k in before.Where(k => !k.Fixed && k.Kind != KeyKind.UniqueIndex))
            Assert.Equal(k.Columns, Assert.Single(after, x => x.Name == k.Name + "_2").Columns);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Table_structure_for_the_explorer(string engine)
    {
        using var s = new Server(engine);
        string auto = s.MySql ? "INT AUTO_INCREMENT" : "INT GENERATED BY DEFAULT AS IDENTITY";
        s.Exec($"CREATE TABLE {s.Table("people")}(id {auto} PRIMARY KEY, email VARCHAR(80) NOT NULL, CONSTRAINT people_email_uq UNIQUE (email))");
        s.Exec($"""
            CREATE TABLE {s.Table("tickets")}(id {auto} PRIMARY KEY, owner INT NOT NULL, status VARCHAR(10) DEFAULT 'open',
              CONSTRAINT tickets_owner_fk FOREIGN KEY (owner) REFERENCES {s.Table("people")}(id))
            """);
        s.Exec($"CREATE INDEX tickets_status ON {s.Table("tickets")}(status, owner)");

        var t = await TableStructure.Load(s.Db, s.Profile, new TableName(Scratch, "tickets"), default);
        Assert.Equal(["id", "owner", "status"], t.Columns.Select(c => c.Name));
        Assert.True(t.Columns[0].PrimaryKey && t.Columns[0].AutoIncrement && !t.Columns[0].Nullable);
        Assert.True(t.Columns[1].ForeignKey);
        Assert.StartsWith("varchar(10)", t.Columns[2].Type, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("open", t.Columns[2].Default);
        Assert.True(t.Columns[2].Nullable);
        var fk = Assert.Single(t.ForeignKeys);
        Assert.Equal(("tickets_owner_fk", new TableName(Scratch, "people")), (fk.Name, fk.Target));
        Assert.Equal(["owner"], fk.Columns);
        Assert.Equal(["id"], fk.TargetColumns);
        Assert.Equal(["id"], t.Keys.Single(k => k.Kind == KeyKind.Primary).Columns);
        Assert.Equal(["status", "owner"], t.Indexes.Single(i => i.Name == "tickets_status").Columns);

        var names = await TableStructure.ColumnNames(s.Db, s.Profile, [new TableName(Scratch, "people"), new TableName(Scratch, "tickets")], default);
        Assert.Equal(["id", "owner", "status"], names[new TableName(Scratch, "tickets")]);
        Assert.Equal(["id", "email"], names[new TableName(Scratch, "people")]);
        Assert.Equal(2, names.Count);

        var people = await TableStructure.Load(s.Db, s.Profile, new TableName(Scratch, "people"), default);
        Assert.Equal(["email"], people.Keys.Single(k => k.Kind == KeyKind.Unique).Columns);
        Assert.Contains(people.Indexes, i => i.Kind == KeyKind.UniqueIndex && i.Columns.SequenceEqual(["email"]));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task A_read_only_connection_cannot_change_data_even_from_SQL(string engine)
    {
        using var s = Stock(engine);
        var p = s.Profile with { ReadOnly = true };
        using var db = p.CreateConnection();
        await p.Open(db, default);
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {s.Table("stock")}";
        Assert.Equal(3L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        cmd.CommandText = $"UPDATE {s.Table("stock")} SET title = 'x'";
        await Assert.ThrowsAnyAsync<DbException>(() => cmd.ExecuteNonQueryAsync());
        cmd.CommandText = $"DROP TABLE {s.Table("stock")}";
        await Assert.ThrowsAnyAsync<DbException>(() => cmd.ExecuteNonQueryAsync());
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task A_read_only_console_cannot_make_its_session_writable(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        var p = s.Profile with { ReadOnly = true };
        p.Password = s.Profile.Password;
        using var db = p.CreateConnection();
        await p.Open(db, default);
        string update = $"UPDATE {s.Table("stock")} SET title = 'x'";
        string unlock = s.MySql ? "SET SESSION TRANSACTION READ WRITE" : "SET default_transaction_read_only = off";
        var console = new ConsolePage(p, db, null, ui.Work, text: unlock + ";\n" + update);
        ui.Window.Content = console;
        await ui.Idle();
        var run = console.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll"));
        await ui.Click(run);
        Assert.NotNull(ui.Failure);
        // Even when the session was made writable some other way, the next run starts read-only again.
        using (var cmd = db.CreateCommand()) { cmd.CommandText = unlock; await cmd.ExecuteNonQueryAsync(); }
        ui.Failure = null;
        console.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First().Text = update;
        await ui.Click(run);
        Assert.NotNull(ui.Failure);
        Assert.Equal("0", s.Scalar($"SELECT COUNT(*) FROM {s.Table("stock")} WHERE title = 'x'"));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Explorer_keys_and_types(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        Assert.Contains(new TableName(Scratch, "stock"), await s.Profile.Tables(s.Db, default));
        var page = await ui.Open(s.Profile, s.Db, Scratch, "stock");
        Assert.False(page.Grid().IsReadOnly);
        Assert.Equal(Lang.T("{0}–{1} of {2:N0}", 1, 3, 3L), page.count.Text);
        Assert.Equal("2020-01-05", Site(page, 1)[page.Column("created")].Display);
        Assert.Contains(Site(page, 1)[page.Column("active")].Display, new[] { "true", "1" });
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public void Built_contains_filter_matches_wildcards_and_backslashes_literally(string engine)
    {
        using var s = new Server(engine);
        string words = s.Table("words");
        s.Exec($"CREATE TABLE {words}(w varchar(20))");
        foreach (string w in new[] { @"a\b", "ab", "50%", "500", "x_y", "xzy", "hey!", "hey" })
        {
            using var insert = s.Db.CreateCommand();
            insert.CommandText = $"INSERT INTO {words} VALUES ({TableSql.Parameter(insert, w).ParameterName})";
            insert.ExecuteNonQuery();
        }
        foreach (string needle in new[] { @"a\b", "50%", "x_y", "hey!" })
        {
            using var cmd = s.Db.CreateCommand();
            string where = FilterBuilder.Where([new(false, "w", "contains", needle, "")], _ => typeof(string));
            cmd.CommandText = $"SELECT w FROM {words} WHERE " + TableSql.Predicate(cmd, s.Profile, where, ["w"]);
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(needle, reader.GetString(0));
            Assert.False(reader.Read());
        }
    }

    [EngineTheory, InlineData("mysql")]
    public async Task MySql_executable_comments_make_a_result_read_only(string engine)
    {
        using var s = new Server(engine);
        string a = s.Table("ca"), b = s.Table("cb");
        s.Exec($"CREATE TABLE {a}(id int PRIMARY KEY, v int)");
        s.Exec($"CREATE TABLE {b}(id int PRIMARY KEY)");
        s.Exec($"INSERT INTO {a} VALUES (1, 1)");
        s.Exec($"INSERT INTO {b} VALUES (1)");
        async Task<EditableSource?> Source(string sql)
        {
            using var cmd = s.Db.CreateCommand();
            cmd.CommandText = sql;
            ResultSet set;
            await using (var reader = await cmd.ExecuteReaderAsync()) set = await ResultGrid.Read(reader, default, metadata: true);
            return (await ResultSource.Find(s.Db, s.Profile, set, sql, default)).Source;
        }
        Assert.NotNull(await Source($"SELECT {a}.* FROM {a}"));
        Assert.Null(await Source($"SELECT {a}.* FROM {a} /*!40000JOIN {b} ON {b}.id = {a}.id*/"));
        Assert.Null(await Source($"SELECT {a}.* FROM {a} /*! WHERE v = 1 */"));
    }

    [EngineTheory, InlineData("postgresql")]
    public async Task Postgres_filter_offers_only_operators_its_types_accept(string engine)
    {
        using var s = new Server(engine);
        string table = s.Table("typed");
        s.Exec($"DROP TYPE IF EXISTS {s.Profile.Quote(Scratch)}.mood CASCADE");
        s.Exec($"CREATE TYPE {s.Profile.Quote(Scratch)}.mood AS ENUM ('sad', 'ok', 'happy')");
        s.Exec($"CREATE TABLE {table}(j json, b jsonb, x xml, m {s.Profile.Quote(Scratch)}.mood, t text)");
        // The enum is newer than the connection: the console and the tree refresh reload the types the same way.
        await TableSql.ReloadTypes(s.Db, default);
        s.Exec($$"""INSERT INTO {{table}} VALUES ('{"a":1}', '{"a":1}', '<a/>', 'ok', 'plain'), (NULL, '{"a":2}', NULL, 'happy', NULL)""");
        string[] names = ["j", "b", "x", "m", "t"];
        Type[] filterTypes;
        using (var read = s.Db.CreateCommand())
        {
            read.CommandText = $"SELECT * FROM {table}";
            using var reader = read.ExecuteReader();
            filterTypes = names.Select((_, i) => FilterBuilder.FilterType(Engine.PostgreSQL, reader.GetFieldType(i), reader.GetDataTypeName(i))).ToArray();
        }
        Assert.Equal(typeof(FilterBuilder.Opaque), filterTypes[0]);
        Assert.Equal(typeof(FilterBuilder.Equatable), filterTypes[1]);
        Assert.Equal(typeof(FilterBuilder.Opaque), filterTypes[2]);
        Assert.DoesNotContain("LIKE", FilterBuilder.Operators(filterTypes[3]));
        Assert.Equal(typeof(string), filterTypes[4]);
        // Every operator offered for every column runs.
        for (int i = 0; i < names.Length; i++)
            foreach (string op in FilterBuilder.Operators(filterTypes[i]))
            {
                string value = names[i] switch { "b" => """{"a":1}""", "m" => "ok", _ => "plain" };
                string where = FilterBuilder.Where([new(false, names[i], op, value, value)], _ => filterTypes[i]);
                using var cmd = s.Db.CreateCommand();
                cmd.CommandText = $"SELECT count(*) FROM {table} WHERE " + TableSql.Predicate(cmd, s.Profile, where, names);
                cmd.ExecuteScalar();
            }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Filters_functions_and_sorting(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        var page = await ui.Open(s.Profile, s.Db, Scratch, "stock");
        page.where.Text = "lower(title) = 'bravo' AND created < now() AND active = FALSE";
        await page.ApplyFilters(); await ui.Idle();
        Assert.Null(ui.Failure);
        Assert.Equal(2, Convert.ToInt32(Assert.Single(page.Rows())[0].Original));
        page.where.Text = "substring(title, 1, 2) = 'Ch' OR trim(title) = 'Alpha'";
        await page.ApplyFilters(); await ui.Idle();
        Assert.Equal(2, page.Rows().Count);
        page.where.Text = ""; page.orderBy.Text = "\"first name\" DESC";
        await page.ApplyFilters(); await ui.Idle();
        await ui.Click(page.refresh);
        Assert.Null(ui.Failure);
        Assert.Equal("Zed", page.Rows()[0][page.Column("first name")].Text);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Updates_nulls_booleans_and_dates(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        var page = await ui.Open(s.Profile, s.Db, Scratch, "stock");
        Site(page, 2)[page.Column("title")].Set("Beta");
        Site(page, 2)[page.Column("active")].Set("true");
        Site(page, 2)[page.Column("created")].Set("2024-12-31");
        Site(page, 3)[page.Column("title")].Set(null);
        Site(page, 1)[page.Column("title")].Set("");
        await ui.Click(page.save);
        Assert.Null(ui.Failure);
        string t = s.Table("stock");
        Assert.Equal("Beta", s.Scalar($"SELECT title FROM {t} WHERE site=2"));
        Assert.Equal("1", s.Scalar($"SELECT active FROM {t} WHERE site=2"));
        Assert.Equal("2024-12-31", s.Scalar($"SELECT created FROM {t} WHERE site=2"));
        Assert.Equal("<NULL>", s.Scalar($"SELECT title FROM {t} WHERE site=3"));
        Assert.Equal("", s.Scalar($"SELECT title FROM {t} WHERE site=1"));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Conflict_rolls_back_everything(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        var page = await ui.Open(s.Profile, s.Db, Scratch, "stock");
        Site(page, 1)[page.Column("title")].Set("One");
        Site(page, 2)[page.Column("title")].Set("Two");
        s.Exec($"UPDATE {s.Table("stock")} SET title='External' WHERE site=2");
        await ui.Click(page.save);
        Assert.NotNull(ui.Failure);
        Assert.Equal("Alpha", s.Scalar($"SELECT title FROM {s.Table("stock")} WHERE site=1"));
        Assert.True(page.HasChanges);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Insert_keeps_defaults_and_delete_removes(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        var page = await ui.Open(s.Profile, s.Db, Scratch, "stock");
        await ui.Click(page.addRow);
        var row = page.Rows()[^1];
        row[0].Set("9"); row[1].Set("9"); row[page.Column("title")].Set("Nine");
        await ui.Click(page.save);
        Assert.Null(ui.Failure);
        string t = s.Table("stock");
        Assert.Equal("n/a", s.Scalar($"SELECT note FROM {t} WHERE site=9"));
        Assert.Equal("1", s.Scalar($"SELECT active FROM {t} WHERE site=9"));
        page.Grid().SelectedItem = Site(page, 9);
        await ui.Click(page.removeRow);
        await ui.Click(page.save);
        Assert.Equal("3", s.Scalar($"SELECT count(*) FROM {t}"));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Console_result_sets(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        var page = new ConsolePage(s.Profile, s.Db, null, ui.Work);
        ui.Window.Content = page; await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        var run = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll"));
        var results = page.GetVisualDescendants().OfType<DataGrid>().Single();
        if (s.MySql)
        {
            editor.Text = """
                SET @amount=4;
                DELIMITER ;;
                CREATE PROCEDURE rowpeek_amount() BEGIN SELECT @amount + 1 AS amount; END;;
                DELIMITER ;
                CALL rowpeek_amount();
                """;
            await ui.Click(run);
            Assert.Null(ui.Failure);
            Assert.Equal("amount", ((TextBlock)results.Columns.Single().Header!).Text);
        }
        editor.Text = $"SELECT 1 AS a; SELECT title AS b FROM {s.Table("stock")} ORDER BY site;";
        await ui.Click(run);
        Assert.Null(ui.Failure);
        Assert.Equal("b", ((TextBlock)results.Columns.Single().Header!).Text);
        editor.Text = $"UPDATE {s.Table("stock")} SET note = 'x' WHERE site = 1";
        await ui.Click(run);
        Assert.Empty(results.Columns);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task The_console_runs_unqualified_SQL_in_the_chosen_database(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        // The profile names no default database (MySQL) / schema on the search path (PostgreSQL) for rowpeek_check.
        var page = new ConsolePage(s.Profile, s.Db, null, ui.Work, schemas: ["other", Scratch], schema: Scratch);
        ui.Window.Content = page; await ui.Idle();
        Assert.Equal(Scratch, page.Database);
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        var run = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run"));
        var results = page.GetVisualDescendants().OfType<DataGrid>().Single();
        editor.Text = "SELECT COUNT(*) AS n FROM stock";
        await ui.Click(run);
        Assert.Null(ui.Failure);
        Assert.Equal("n", ((TextBlock)results.Columns.Single().Header!).Text);

        if (engine == "mysql")
        {
            // A USE in the script moves the picker; switching back is just picking again.
            s.Exec("CREATE DATABASE IF NOT EXISTS rowpeek_other");
            try
            {
                page.database.ItemsSource = new List<string> { "rowpeek_other", Scratch };
                page.database.SelectedItem = Scratch;
                editor.Text = "USE rowpeek_other; SELECT 1 AS x";
                await ui.Click(run);
                Assert.Null(ui.Failure);
                Assert.Equal("rowpeek_other", page.Database);
            }
            finally { s.Exec("DROP DATABASE rowpeek_other"); }
        }
    }

    [EngineTheory, InlineData("mysql")]
    public async Task MyIsam_is_flagged_and_conflicts_are_caught_before_writing(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string t = s.Table("legacy");
        s.Exec($"CREATE TABLE {t}(id INT PRIMARY KEY, title VARCHAR(20), d DATE NULL) ENGINE=MyISAM");
        s.Exec("SET SESSION sql_mode = ''");
        s.Exec($"INSERT INTO {t} VALUES(1,'a','0000-00-00'),(2,'b','2020-01-01')");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "legacy");
        Assert.Equal("0000-00-00", page.Rows()[0][2].Display);
        Assert.Equal(Lang.T("No transactions · changes cannot be rolled back"), page.state.Text);
        page.Rows()[0][1].Set("A1");
        page.Rows()[1][1].Set("B1");
        s.Exec($"UPDATE {t} SET title='external' WHERE id=2");
        await ui.Click(page.save);
        Assert.NotNull(ui.Failure);
        Assert.Equal("a", s.Scalar($"SELECT title FROM {t} WHERE id=1"));
    }

    private static string DropExtra(bool mysql, string name) => mysql ? $"DROP DATABASE IF EXISTS {name}" : $"DROP SCHEMA IF EXISTS {name} CASCADE";

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Schema_create_drop_and_listing(string engine)
    {
        using var server = new Server(engine);
        var admin = Admin(engine);
        const string extra = "rowpeek_check_extra";
        server.Exec(DropExtra(server.MySql, extra));
        try
        {
            var op = new OperationLog().Start("create", engine);
            await SchemaOps.Execute(server.Admin, [SchemaOps.CreateSchema(admin, extra)], op, default);
            var names = await admin.Schemas(server.Admin, default); // empty schema must be listed
            Assert.Contains(extra, names);
            Assert.DoesNotContain(names, n => SchemaOps.IsProtected(admin.Engine, n));
            if (server.MySql) Assert.Equal([Scratch.ToUpperInvariant()], (await server.Profile.Schemas(server.Db, default)).Select(n => n.ToUpperInvariant()));
            server.Exec($"CREATE TABLE {admin.Quote(extra)}.{admin.Quote("t")}(id INT PRIMARY KEY)");
            await SchemaOps.Execute(server.Admin, [SchemaOps.DropSchema(admin, extra, cascade: true)], op, default);
            Assert.DoesNotContain(extra, await admin.Schemas(server.Admin, default));
            Assert.Equal(2, op.Statements);
        }
        finally { server.Exec(DropExtra(server.MySql, extra)); }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Truncate_resets_identity_and_cascade_drops_dependants(string engine)
    {
        using var server = new Server(engine);
        var p = server.Profile;
        string serial = server.MySql ? "INT AUTO_INCREMENT PRIMARY KEY" : "SERIAL PRIMARY KEY";
        server.Exec($"CREATE TABLE {server.Table("items")}(id {serial}, name VARCHAR(20))");
        server.Exec($"INSERT INTO {server.Table("items")}(name) VALUES ('a'),('b')");
        var items = new TableName(Scratch, "items");
        var rows = await SchemaOps.Rows(server.Db, p, items, default);
        Assert.True(rows.Any);
        Assert.NotEqual(0L, rows.Estimate); // never 0 for a non-empty table, whatever the statistics say
        var op = new OperationLog().Start("truncate", engine);
        await SchemaOps.Execute(server.Db, [SchemaOps.Truncate(p, items, restartIdentity: true)], op, default);
        var empty = await SchemaOps.Rows(server.Db, p, items, default);
        Assert.False(empty.Any);
        Assert.Equal(0L, empty.Estimate);
        server.Exec($"INSERT INTO {server.Table("items")}(name) VALUES ('c')");
        Assert.Equal("1", server.Scalar($"SELECT MAX(id) FROM {server.Table("items")}"));
        if (!server.MySql)
        {
            server.Exec($"CREATE VIEW {server.Table("v")} AS SELECT * FROM {server.Table("items")}");
            await Assert.ThrowsAnyAsync<Exception>(() => SchemaOps.Execute(server.Db, [SchemaOps.DropTable(p, items, false)], op, default));
            Assert.Equal(1, op.Errors);
            await SchemaOps.Execute(server.Db, [SchemaOps.DropTable(p, items, true)], op, default);
        }
        else await SchemaOps.Execute(server.Db, [SchemaOps.DropTable(p, items, false)], op, default);
        Assert.DoesNotContain(await p.Tables(server.Db, default), t => t.Table == "items");
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Tables_linked_by_foreign_keys_are_emptied_and_dropped_together(string engine)
    {
        using var server = new Server(engine);
        var p = server.Profile;
        server.Exec($"CREATE TABLE {server.Table("parent")}(id INT PRIMARY KEY)");
        server.Exec($"CREATE TABLE {server.Table("child")}(id INT PRIMARY KEY, parent_id INT REFERENCES {server.Table("parent")}(id))");
        if (server.MySql) server.Exec($"ALTER TABLE {server.Table("child")} ADD FOREIGN KEY (parent_id) REFERENCES {server.Table("parent")}(id)");
        server.Exec($"INSERT INTO {server.Table("parent")} VALUES (1)");
        server.Exec($"INSERT INTO {server.Table("child")} VALUES (1, 1)");
        TableName[] both = [new(Scratch, "parent"), new(Scratch, "child")]; // parent first: the order that fails one by one
        var op = new OperationLog().Start("clear", engine);
        await SchemaOps.Execute(server.Db, SchemaOps.Truncate(p, both, false), op, default);
        Assert.Equal("0", server.Scalar($"SELECT COUNT(*) FROM {server.Table("child")}"));
        if (server.MySql)
        {
            // A failure in the middle still turns the checks back on for the session.
            await Assert.ThrowsAnyAsync<Exception>(() => SchemaOps.Execute(server.Db,
                SchemaOps.DropTables(p, [new(Scratch, "missing"), both[0]], false), op, default));
            using var check = server.Db.CreateCommand();
            check.CommandText = "SELECT @@FOREIGN_KEY_CHECKS";
            Assert.Equal(1L, Convert.ToInt64(check.ExecuteScalar()));
        }
        await SchemaOps.Execute(server.Db, SchemaOps.DropTables(p, both, false), op, default);
        Assert.DoesNotContain(await p.Tables(server.Db, default), t => t.Schema.Equals(Scratch, StringComparison.OrdinalIgnoreCase));
    }

    [EngineTheory]
    [InlineData("mysql")]
    [InlineData("postgresql")]
    public async Task Dump_import_handles_engine_syntax(string engine)
    {
        using var server = new Server(engine);
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        string[] lines = server.MySql
            ? [
                "/*!40101 SET @OLD_CHARACTER_SET_CLIENT=@@CHARACTER_SET_CLIENT */;",
                "/*!40101 SET NAMES utf8mb4 */;",
                "USE `somewhere_else`;",
                "CREATE TABLE `parent` (`id` int PRIMARY KEY);",
                "CREATE TABLE `child` (`pid` int, `note` text, FOREIGN KEY (`pid`) REFERENCES `parent` (`id`));",
                "INSERT INTO `child` VALUES (1, 'it\\'s; fine');",
                "DELIMITER ;;",
                "CREATE TRIGGER `child_note` BEFORE INSERT ON `child` FOR EACH ROW BEGIN SET NEW.note = UPPER(NEW.note); SET NEW.pid = NEW.pid; END ;;",
                "DELIMITER ;",
                "INSERT INTO `parent` VALUES (1);"
            ]
            : [
                "\\restrict abc",
                "SELECT pg_catalog.set_config('search_path', 'rowpeek_check', false);",
                "CREATE TABLE parent (id int PRIMARY KEY);",
                "CREATE TABLE child (pid int REFERENCES parent (id), note text);",
                "CREATE FUNCTION shout(t text) RETURNS text AS $$ BEGIN RETURN upper(t); END; $$ LANGUAGE plpgsql;",
                "COPY child (pid, note) FROM stdin;",
                "1\tit's; fine",
                "1\t\\N",
                "\\.",
                "INSERT INTO parent VALUES (1);",
                "\\unrestrict abc"
            ];
        File.WriteAllText(file, string.Join("\n", lines) + "\n");
        try
        {
            var op = new OperationLog().Start("import", "t");
            using var bulk = server.Profile.CreateConnection(bulk: true);
            await bulk.OpenAsync();
            var result = await new DumpImporter(server.Profile, bulk, op)
                .Run(file, new ImportOptions(Schema: Scratch, DisableForeignKeys: true), default);
            Assert.Equal(0, result.Failed);
            Assert.Equal(server.MySql ? 1L : 2L, long.Parse(server.Scalar($"SELECT count(*) FROM {server.Table("child")}")));
            Assert.Contains(op.Entries(), e => e.Text.StartsWith(server.MySql ? "CREATE TRIGGER" : "CREATE FUNCTION"));
        }
        finally { File.Delete(file); }
    }

    /// Runs a dump on a fresh bulk connection; <paramref name="prepare"/> sets that connection up first.
    private static async Task<(ImportResult Result, LogOperation Op)> Import(Server server, IEnumerable<string> lines, ImportOptions options,
        Action<DbConnection>? prepare = null, Func<CancellationTokenSource, Action<long>>? afterCopyRow = null)
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        File.WriteAllText(file, string.Join("\n", lines) + "\n");
        try
        {
            var op = new OperationLog().Start("import", "t");
            using var bulk = server.Profile.CreateConnection(bulk: true);
            await bulk.OpenAsync();
            prepare?.Invoke(bulk);
            using var cts = new CancellationTokenSource();
            var importer = new DumpImporter(server.Profile, bulk, op) { AfterCopyRow = afterCopyRow?.Invoke(cts) };
            return (await importer.Run(file, options, cts.Token), op);
        }
        finally { File.Delete(file); }
    }

    [EngineTheory]
    [InlineData("postgresql")]
    public async Task Cancelled_copy_leaves_no_rows(string engine)
    {
        using var server = new Server(engine);
        server.Exec($"CREATE TABLE {server.Table("big")} (id int)");
        var lines = new List<string> { $"COPY {Scratch}.big (id) FROM stdin;" };
        for (int i = 0; i < 5000; i++) lines.Add(i.ToString());
        lines.Add("\\.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Import(server, lines, new ImportOptions(),
            afterCopyRow: cts => n => { if (n == 1000) cts.Cancel(); }));
        Assert.Equal("0", server.Scalar($"SELECT count(*) FROM {server.Table("big")}"));
    }

    [EngineTheory]
    [InlineData("mysql")]
    public async Task Data_only_import_keeps_the_dump_time_zone(string engine)
    {
        using var server = new Server(engine);
        server.Exec($"CREATE TABLE {server.Table("target")} (id int, ts TIMESTAMP NULL)");
        var (result, _) = await Import(server, [
                "/*!40103 SET @OLD_TIME_ZONE=@@TIME_ZONE */;",
                "/*!40103 SET TIME_ZONE='+00:00' */;",
                "/*!40014 SET @OLD_FOREIGN_KEY_CHECKS=@@FOREIGN_KEY_CHECKS, FOREIGN_KEY_CHECKS=0 */;",
                "CREATE TABLE `src` (`id` int, `ts` timestamp NULL);",
                "INSERT INTO `src` VALUES (1,'2020-01-01 00:00:00');",
                "INSERT INTO `other` VALUES (2);"
            ],
            new ImportOptions(ImportMode.DataOnly, SourceTable: "src", TargetTable: new TableName(Scratch, "target")),
            prepare: db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SET time_zone = '+05:00'";
                cmd.ExecuteNonQuery();
            });
        Assert.Equal(new ImportResult(3, 3, 0), result);
        server.Exec("SET time_zone = '+00:00'");
        Assert.Equal("2020-01-01 00:00:00", server.Scalar($"SELECT DATE_FORMAT(ts, '%Y-%m-%d %H:%i:%s') FROM {server.Table("target")}"));
    }

    [EngineTheory]
    [InlineData("postgresql")]
    public async Task Chosen_schema_warns_about_the_dump_search_path_and_schemas(string engine)
    {
        using var server = new Server(engine);
        const string chosen = "rowpeek_other";
        server.Exec($"DROP SCHEMA IF EXISTS {chosen} CASCADE");
        server.Exec($"CREATE SCHEMA {chosen}");
        try
        {
            var (result, op) = await Import(server, [
                    "SELECT pg_catalog.set_config('search_path', '', false);",
                    "SET search_path = public;",
                    $"CREATE TABLE {Scratch}.t (id int);",
                    $"INSERT INTO {Scratch}.t VALUES (1);",
                    $"INSERT INTO {Scratch}.t VALUES (2);",
                    "CREATE TABLE plain (id int);"
                ],
                new ImportOptions(Schema: chosen));
            Assert.Equal(new ImportResult(4, 2, 0), result);
            Assert.Single(op.Entries(), e => e.Kind == LogKind.Warning && e.Text.Contains("search_path"));
            Assert.Single(op.Entries(), e => e.Kind == LogKind.Warning && e.Text.Contains(Scratch) && e.Text.Contains(chosen));
            Assert.Equal("2", server.Scalar($"SELECT count(*) FROM {server.Table("t")}"));
            Assert.Equal("1", server.Scalar($"SELECT count(*) FROM pg_tables WHERE schemaname = '{chosen}' AND tablename = 'plain'"));
        }
        finally
        {
            server.Exec($"DROP SCHEMA IF EXISTS {chosen} CASCADE");
            server.Exec("DROP TABLE IF EXISTS public.plain");
        }
    }

    [EngineTheory]
    [InlineData("mysql")]
    [InlineData("postgresql")]
    public async Task Dumps_that_are_not_utf8_are_refused(string engine)
    {
        using var server = new Server(engine);
        string[] lines = server.MySql
            ? ["/*!40101 SET NAMES latin1 */;", "CREATE TABLE `a` (`id` int);"]
            : ["SET client_encoding = 'WIN1251';", "CREATE TABLE a (id int);"];
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => Import(server, lines, new ImportOptions(Schema: Scratch)));
        Assert.Contains(server.MySql ? "latin1" : "WIN1251", ex.Message);
        Assert.Equal("0", server.Scalar(server.MySql
            ? $"SELECT count(*) FROM information_schema.tables WHERE table_schema = '{Scratch}'"
            : $"SELECT count(*) FROM pg_tables WHERE schemaname = '{Scratch}'"));
    }

    [EngineTheory]
    [InlineData("mysql")]
    public async Task MySql_structure_for_export(string engine)
    {
        using var server = new Server(engine);
        server.Exec($"CREATE TABLE {server.Table("parent")} (id int PRIMARY KEY)");
        server.Exec($"CREATE TABLE {server.Table("child")} (id int AUTO_INCREMENT PRIMARY KEY, pid int, qty int, twice int AS (qty * 2) STORED, created datetime DEFAULT CURRENT_TIMESTAMP, FOREIGN KEY (pid) REFERENCES {server.Table("parent")} (id))");
        server.Exec($"CREATE VIEW {server.Table("v_child")} AS SELECT id FROM {server.Table("child")}");
        server.Exec($"CREATE VIEW {server.Table("a_on_view")} AS SELECT id FROM {server.Table("v_child")}");
        server.Exec($"CREATE PROCEDURE {server.Table("p_count")}() BEGIN SELECT COUNT(*) FROM child; END");
        server.Exec($"CREATE TRIGGER {server.Table("t_child")} BEFORE INSERT ON {server.Table("child")} FOR EACH ROW SET NEW.qty = IFNULL(NEW.qty, 0)");
        using var db = server.Profile.CreateConnection(bulk: true);
        await db.OpenAsync();
        await DumpStructure.Prepare(db, server.Profile, Scratch, default);

        var t = await DumpStructure.Table(db, server.Profile, new TableName(Scratch, "child"), false, default);
        Assert.StartsWith("CREATE TABLE `child`", Assert.Single(t.Create));
        Assert.Equal([false, false, false, true, false], t.Columns.Select(c => c.Generated));
        var q = await DumpStructure.Table(db, server.Profile, new TableName(Scratch, "child"), true, default);
        Assert.StartsWith("CREATE TABLE `rowpeek_check`.`child`", Assert.Single(q.Create));

        var extras = await DumpStructure.Extras(db, server.Profile, Scratch, false, default);
        Assert.Equal(["`v_child`", "`a_on_view`"], extras.Views.Select(v => v.Name));
        Assert.All(extras.Views, v => Assert.DoesNotContain("DEFINER=", v.Sql));
        Assert.DoesNotContain("rowpeek_check", extras.Views[0].Sql);
        var proc = Assert.Single(extras.Routines);
        Assert.Equal("PROCEDURE", proc.Kind);
        Assert.StartsWith("CREATE PROCEDURE", proc.Sql);
        Assert.StartsWith("CREATE TRIGGER", Assert.Single(extras.Triggers).Sql);
    }

    [EngineTheory]
    [InlineData("postgresql")]
    public async Task PostgreSql_structure_rebuilds_the_schema(string engine)
    {
        using var server = new Server(engine);
        string T(string n) => server.Table(n);
        server.Exec("CREATE TYPE rowpeek_check.mood AS ENUM ('sad', 'ok', 'it''s fine')");
        server.Exec($"CREATE TABLE {T("parent")} (id serial PRIMARY KEY, code text UNIQUE)");
        server.Exec($"CREATE TABLE {T("child")} (id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY, pid int REFERENCES {T("parent")} (id), qty int NOT NULL DEFAULT 1 CHECK (qty > 0), twice int GENERATED ALWAYS AS (qty * 2) STORED, mood rowpeek_check.mood, price numeric(10,2))");
        server.Exec($"CREATE INDEX child_qty ON {T("child")} (qty)");
        server.Exec($"CREATE VIEW {T("v_child")} AS SELECT id, qty FROM {T("child")}");
        server.Exec($"CREATE MATERIALIZED VIEW {T("m_child")} AS SELECT count(*) AS n FROM {T("child")}");

        using var db = server.Profile.CreateConnection(bulk: true);
        await db.OpenAsync();
        await DumpStructure.Prepare(db, server.Profile, Scratch, default);
        var extras = await DumpStructure.Extras(db, server.Profile, Scratch, false, default);
        var parent = await DumpStructure.Table(db, server.Profile, new TableName(Scratch, "parent"), false, default);
        var child = await DumpStructure.Table(db, server.Profile, new TableName(Scratch, "child"), false, default);

        Assert.DoesNotContain("rowpeek_check.", string.Join("\n", child.Create.Concat(child.AfterData).Concat(child.ForeignKeys)));
        Assert.StartsWith("CREATE SEQUENCE IF NOT EXISTS", parent.Create[0]);
        Assert.Equal([false, false, false, true, false, false], child.Columns.Select(c => c.Generated));
        Assert.True(child.Columns[0].IdentityAlways);
        Assert.True(child.Columns.Single(c => c.Name == "price").Numeric);
        Assert.Single(child.ForeignKeys);
        Assert.Single(extras.Types);
        Assert.Equal(["VIEW", "MATERIALIZED VIEW"], extras.Views.Select(v => v.Kind));

        server.Exec("DROP SCHEMA rowpeek_check CASCADE");
        server.Exec("CREATE SCHEMA rowpeek_check");
        var script = extras.Types.Select(x => x.Sql).Concat(parent.Create).Concat(child.Create).Concat(parent.AfterData).Concat(child.AfterData)
            .Concat(parent.SyncSequences).Concat(child.SyncSequences).Concat(child.ForeignKeys).Concat(extras.Views.Select(v => v.Sql));
        foreach (var sql in script)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
        server.Exec("INSERT INTO rowpeek_check.parent (code) VALUES ('a')");
        server.Exec("INSERT INTO rowpeek_check.child (pid, mood) VALUES (1, 'it''s fine')");
        Assert.Equal(2L, Convert.ToInt64(server.Scalar("SELECT twice FROM rowpeek_check.child")));
        Assert.Equal(1L, Convert.ToInt64(server.Scalar("SELECT count(*) FROM pg_indexes WHERE schemaname = 'rowpeek_check' AND indexname = 'child_qty'")));
        Assert.Equal(1L, Convert.ToInt64(server.Scalar("SELECT count(*) FROM pg_matviews WHERE schemaname = 'rowpeek_check' AND matviewname = 'm_child'")));
        Assert.ThrowsAny<Exception>(() => server.Exec("INSERT INTO rowpeek_check.child (pid) VALUES (99)"));
    }

    /// Every row of a table as literals, ordered by the first column: PostgreSQL col::text, MySQL SqlLiteral of each value.
    private static async Task<List<string>> Snapshot(DbConnection db, Profile p, string table)
    {
        var rows = new List<string>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {p.Quote(Scratch)}.{p.Quote(table)} WHERE 1 = 0";
        List<string> columns;
        using (var probe = await cmd.ExecuteReaderAsync()) columns = Enumerable.Range(0, probe.FieldCount).Select(probe.GetName).ToList();
        bool pg = p.Engine == Engine.PostgreSQL;
        cmd.CommandText = $"SELECT {string.Join(", ", columns.Select(c => pg ? p.Quote(c) + "::text" : p.Quote(c)))} FROM {p.Quote(Scratch)}.{p.Quote(table)} ORDER BY 1";
        using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            rows.Add(string.Join(" | ", Enumerable.Range(0, r.FieldCount).Select(i =>
                r.IsDBNull(i) ? "NULL"
                : pg ? r.GetString(i)
                : r.GetDataTypeName(i).Contains("DECIMAL") ? ((MySqlConnector.MySqlDataReader)r).GetMySqlDecimal(i).ToString()
                : SqlLiteral.Format(Engine.MySQL, r.GetValue(i)))));
        return rows;
    }

    [EngineTheory]
    [InlineData("mysql")]
    [InlineData("postgresql")]
    public async Task Export_import_round_trip(string engine)
    {
        using var server = new Server(engine);
        string T(string n) => server.Table(n);
        string[] names;
        if (server.MySql)
        {
            server.Exec("SET SESSION sql_mode = 'NO_AUTO_VALUE_ON_ZERO'");
            server.Exec($"""
                CREATE TABLE {T("odd t")} (id INT AUTO_INCREMENT PRIMARY KEY, name VARCHAR(100), note TEXT NULL, amount DECIMAL(30,10),
                  ratio DOUBLE, at DATETIME(6), day DATE, span TIME, data BLOB, flag TINYINT(1), doc JSON, bits BIT(3),
                  twice INT AS (CHAR_LENGTH(name)) STORED, `first name` VARCHAR(20))
                """);
            server.Exec($$"""
                INSERT INTO {{T("odd t")}} (id, name, note, amount, ratio, at, day, span, data, flag, doc, bits, `first name`) VALUES
                (0, 'zero id', NULL, 0, 0, NULL, NULL, NULL, NULL, 0, NULL, NULL, NULL),
                (1, 'Привіт 👋 it''s a \\ back\nslash', 'multi\r\nline', 12345678901234567890.0123456789, 1.2345678901234567e300,
                 '2024-02-29 13:14:15.123456', '0000-00-00', '-12:34:56.5', 0x00011A1AFF, 1, '{"a": [1, "x\\"y"]}', b'101', 'Zed'),
                (2, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL)
                """);
            server.Exec($"CREATE TABLE {T("child")} (id INT PRIMARY KEY, pid INT, FOREIGN KEY (pid) REFERENCES {T("odd t")} (id))");
            server.Exec($"INSERT INTO {T("child")} VALUES (1, 1), (2, 0)");
            server.Exec($"CREATE VIEW {T("v_child")} AS SELECT id FROM {T("child")}");
            server.Exec($"CREATE PROCEDURE {T("p_count")}() BEGIN SELECT COUNT(*) FROM child; SELECT 1; END");
            server.Exec($"CREATE TRIGGER {T("t_child")} BEFORE INSERT ON {T("child")} FOR EACH ROW SET NEW.pid = IFNULL(NEW.pid, 0)");
            names = ["child", "odd t"]; // child first: needs FOREIGN_KEY_CHECKS=0 from the file itself
        }
        else
        {
            server.Exec($"CREATE TYPE {Scratch}.mood AS ENUM ('sad', 'it''s ok')");
            server.Exec($"""
                CREATE TABLE {T("Mixed Case")} (id serial PRIMARY KEY, ident int GENERATED ALWAYS AS IDENTITY, txt text, b bytea, n numeric,
                  d double precision, flag boolean, ts timestamptz, iv interval, arr int[], j jsonb, u uuid, m {Scratch}.mood,
                  twice int GENERATED ALWAYS AS (id * 2) STORED)
                """);
            server.Exec($$"""
                INSERT INTO {{T("Mixed Case")}} (txt, b, n, d, flag, ts, iv, arr, j, u, m) VALUES
                (E'back\\slash it''s 👋\nline', '\x001aff', 12345678901234567890.0123456789, 'NaN', true, '2024-02-29 13:14:15.123456+02',
                 '1 year 2 days -03:00:00', '{1,NULL,3}', '{"a": "x\"y"}', '7f1b7a3c-1111-4222-8333-944445555666', 'it''s ok'),
                (NULL, NULL, NULL, '-Infinity', false, NULL, NULL, NULL, NULL, NULL, NULL),
                (NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL)
                """);
            server.Exec($"CREATE TABLE {T("child")} (id int PRIMARY KEY, pid int REFERENCES {T("Mixed Case")} (id))");
            server.Exec($"INSERT INTO {T("child")} VALUES (1, 1), (2, 2)");
            server.Exec($"CREATE INDEX child_pid ON {T("child")} (pid)");
            server.Exec($"CREATE VIEW {T("v_child")} AS SELECT id FROM {T("child")}");
            names = ["child", "Mixed Case"];
        }

        var before = new List<string>();
        foreach (string n in names) before.AddRange(await Snapshot(server.Admin, server.Profile, n));
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        try
        {
            var op = new OperationLog().Start("export", "t");
            using (var bulk = server.Profile.CreateConnection(bulk: true))
            {
                await bulk.OpenAsync();
                await new DumpExporter(server.Profile, bulk, op).Run(file,
                    new ExportOptions(names.Select(n => new TableName(Scratch, n)).ToList(), RowsPerInsert: 2, ExtrasSchemas: [Scratch]), default);
            }
            Assert.DoesNotContain(op.Entries(), e => e.Kind is LogKind.Warning or LogKind.Error);

            server.Exec(server.MySql ? $"DROP DATABASE {Scratch}" : $"DROP SCHEMA {Scratch} CASCADE");
            server.Exec(server.MySql ? $"CREATE DATABASE {Scratch}" : $"CREATE SCHEMA {Scratch}");
            var (result, importOp) = await ImportFile(server, file, new ImportOptions(Schema: Scratch, DisableForeignKeys: false));
            Assert.True(result.Failed == 0, string.Join("\n", importOp.Entries().Where(e => e.Kind == LogKind.Error).Select(e => e.Text)));

            var after = new List<string>();
            foreach (string n in names) after.AddRange(await Snapshot(server.Admin, server.Profile, n));
            Assert.Equal(before, after);
            if (server.MySql)
            {
                Assert.Equal("1", server.Scalar($"SELECT count(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{Scratch}'"));
                Assert.Equal("1", server.Scalar($"SELECT count(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = '{Scratch}'"));
                Assert.Equal("2", server.Scalar($"SELECT count(*) FROM {T("v_child")}"));
                server.Exec($"INSERT INTO {T("odd t")} (name) VALUES ('next')");
            }
            else
            {
                Assert.Equal("2", server.Scalar($"SELECT count(*) FROM {T("v_child")}"));
                Assert.Equal("1", server.Scalar($"SELECT count(*) FROM pg_indexes WHERE schemaname = '{Scratch}' AND indexname = 'child_pid'"));
                server.Exec($"INSERT INTO {T("Mixed Case")} (txt) VALUES ('next')"); // sequences were moved past the copied ids
                Assert.Equal("4", server.Scalar($"SELECT max(ident) FROM {T("Mixed Case")}"));
                Assert.ThrowsAny<Exception>(() => server.Exec($"INSERT INTO {T("child")} VALUES (9, 99)"));
            }
        }
        finally { File.Delete(file); }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Import_refuses_to_switch_into_a_read_only_database(string engine)
    {
        using var server = new Server(engine);
        const string locked = "rowpeek_locked";
        string drop = server.MySql ? $"DROP DATABASE IF EXISTS {locked}" : $"DROP SCHEMA IF EXISTS {locked} CASCADE";
        server.Exec(drop);
        server.Exec(server.MySql ? $"CREATE DATABASE {locked}" : $"CREATE SCHEMA {locked}");
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        try
        {
            server.Exec($"CREATE TABLE {locked}.t(id INT)");
            string change = server.MySql ? $"USE {locked}" : $"SET search_path TO {locked}";
            File.WriteAllText(file, $"{change};\nINSERT INTO t VALUES (1);\n");
            var op = new OperationLog().Start("import", "t");
            var profile = server.Profile.WithSchemaReadOnly(locked, true);
            profile.Password = server.Profile.Password;
            using var bulk = profile.CreateConnection(bulk: true);
            await bulk.OpenAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DumpImporter(profile, bulk, op).Run(file, new ImportOptions(IgnoreUse: false), default));
            Assert.Equal("0", server.Scalar($"SELECT COUNT(*) FROM {locked}.t"));
        }
        finally { File.Delete(file); server.Exec(drop); }
    }

    private static async Task<(ImportResult Result, LogOperation Op)> ImportFile(Server server, string file, ImportOptions options)
    {
        var op = new OperationLog().Start("import", "t");
        using var bulk = server.Profile.CreateConnection(bulk: true);
        await bulk.OpenAsync();
        return (await new DumpImporter(server.Profile, bulk, op).Run(file, options, default), op);
    }

    /// Exports <paramref name="tables"/> (and the schema objects of <paramref name="extras"/>) on a bulk connection that
    /// <paramref name="prepare"/> may set up first; returns the file and the export log.
    private static async Task<(string File, LogOperation Op)> ExportFile(Profile profile, IReadOnlyList<TableName> tables, IReadOnlyList<string> extras,
        string? prepare = null)
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        var op = new OperationLog().Start("export", "t");
        using var bulk = profile.CreateConnection(bulk: true);
        await bulk.OpenAsync();
        if (prepare != null)
        {
            using var cmd = bulk.CreateCommand();
            cmd.CommandText = prepare;
            await cmd.ExecuteNonQueryAsync();
        }
        await new DumpExporter(profile, bulk, op).Run(file, new ExportOptions(tables, RowsPerInsert: 2, ExtrasSchemas: extras), default);
        return (file, op);
    }

    private static string Errors(LogOperation op) => string.Join("\n", op.Entries().Where(e => e.Kind == LogKind.Error).Select(e => $"line {e.Line}: {e.Text}"));

    [EngineTheory]
    [InlineData("mysql")]
    public async Task MySql_export_keeps_raw_values_object_order_and_sql_modes(string engine)
    {
        using var server = new Server(engine);
        string T(string n) => server.Table(n);
        server.Exec($"CREATE TABLE {T("raw")} (id INT PRIMARY KEY, flag TINYINT(1), g CHAR(36))");
        server.Exec($"INSERT INTO {T("raw")} VALUES (1, 5, 'ABCDEF00-1111-2222-3333-444455556666'), (2, -1, 'not-a-guid'), (3, 1, NULL)");
        server.Exec($"CREATE TABLE {T("other")} (id INT)");
        server.Exec($"CREATE TRIGGER {T("tr_other")} BEFORE INSERT ON {T("other")} FOR EACH ROW SET NEW.id = 1");
        server.Exec($"CREATE FUNCTION {T("seven")}() RETURNS INT DETERMINISTIC RETURN 7");
        server.Exec($"CREATE VIEW {T("a_calls")} AS SELECT {T("seven")}() AS x");          // a view that calls a function
        server.Exec($"CREATE VIEW {T("total")} AS SELECT id, flag AS summary FROM {T("raw")}"); // alias equal to another view's name
        server.Exec($"CREATE VIEW {T("summary")} AS SELECT id AS total FROM {T("total")}");
        server.Exec("SET SESSION sql_mode = 'ANSI_QUOTES'");
        server.Exec($"CREATE PROCEDURE {T("p_ansi")}() SELECT \"id\" FROM raw");
        server.Exec("SET SESSION sql_mode = DEFAULT");
        string mode = server.Scalar($"SELECT SQL_MODE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{Scratch}' AND ROUTINE_NAME = 'p_ansi'");

        var (file, op) = await ExportFile(server.Profile, [new(Scratch, "raw")], [Scratch]);
        try
        {
            Assert.DoesNotContain(op.Entries(), e => e.Kind is LogKind.Warning or LogKind.Error);
            Assert.DoesNotContain("tr_other", File.ReadAllText(file)); // its table is not exported
            server.Exec($"DROP DATABASE {Scratch}");
            server.Exec($"CREATE DATABASE {Scratch}");
            var (result, importOp) = await ImportFile(server, file, new ImportOptions(Schema: Scratch));
            Assert.True(result.Failed == 0, Errors(importOp));

            Assert.Equal("5,-1,1", server.Scalar($"SELECT GROUP_CONCAT(flag ORDER BY id) FROM {T("raw")}"));
            Assert.Equal("ABCDEF00-1111-2222-3333-444455556666|not-a-guid", server.Scalar($"SELECT GROUP_CONCAT(g ORDER BY id SEPARATOR '|') FROM {T("raw")}"));
            Assert.Equal("7", server.Scalar($"SELECT x FROM {T("a_calls")}"));
            Assert.Equal("3", server.Scalar($"SELECT count(*) FROM {T("summary")}"));
            Assert.Equal(mode, server.Scalar($"SELECT SQL_MODE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{Scratch}' AND ROUTINE_NAME = 'p_ansi'"));
            Assert.Contains("ANSI_QUOTES", mode);
            Assert.Equal("0", server.Scalar($"SELECT count(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = '{Scratch}'"));
        }
        finally { File.Delete(file); }
    }

    [EngineTheory]
    [InlineData("mysql")]
    public async Task MySql_export_of_several_databases_keeps_objects_in_their_database(string engine)
    {
        const string second = Scratch + "_2";
        using var server = new Server(engine);
        server.Exec($"DROP DATABASE IF EXISTS {second}");
        server.Exec($"CREATE DATABASE {second}");
        string file = "";
        try
        {
            foreach (string db in new[] { Scratch, second })
            {
                server.Exec($"CREATE TABLE {db}.t (id INT)");
                server.Exec($"INSERT INTO {db}.t VALUES (1)");
                server.Exec($"CREATE VIEW {db}.v_{db} AS SELECT id FROM {db}.t");
                server.Exec($"CREATE PROCEDURE {db}.p_{db}() SELECT COUNT(*) FROM t");
                server.Exec($"CREATE TRIGGER {db}.tr_{db} BEFORE INSERT ON {db}.t FOR EACH ROW SET NEW.id = NEW.id + 1");
            }
            var admin = Admin(engine); // no database: several databases in one file
            (file, var op) = await ExportFile(admin, [new(Scratch, "t"), new(second, "t")], [Scratch, second]);
            Assert.DoesNotContain(op.Entries(), e => e.Kind is LogKind.Warning or LogKind.Error);
            Assert.DoesNotContain("\nUSE ", File.ReadAllText(file));
            server.Exec($"DROP DATABASE {second}");
            server.Exec($"DROP DATABASE {Scratch}");
            server.Exec($"CREATE DATABASE {Scratch}");
            var (result, importOp) = await ImportFile(server, file, new ImportOptions(Schema: Scratch)); // USE is skipped by default
            Assert.True(result.Failed == 0, Errors(importOp));
            foreach (string db in new[] { Scratch, second })
            {
                Assert.Equal($"v_{db}", server.Scalar($"SELECT GROUP_CONCAT(TABLE_NAME) FROM information_schema.VIEWS WHERE TABLE_SCHEMA = '{db}'"));
                Assert.Equal($"p_{db}", server.Scalar($"SELECT GROUP_CONCAT(ROUTINE_NAME) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{db}'"));
                Assert.Equal($"tr_{db}", server.Scalar($"SELECT GROUP_CONCAT(TRIGGER_NAME) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = '{db}'"));
                server.Exec($"INSERT INTO {db}.t VALUES (5)");
                Assert.Equal("1,6", server.Scalar($"SELECT GROUP_CONCAT(id ORDER BY id) FROM {db}.t"));
            }
        }
        finally
        {
            if (file.Length > 0) File.Delete(file);
            server.Exec($"DROP DATABASE IF EXISTS {second}");
        }
    }

    [EngineTheory]
    [InlineData("postgresql")]
    public async Task PostgreSql_export_keeps_partitions_types_sequences_and_session_independent_text(string engine)
    {
        using var server = new Server(engine);
        string T(string n) => server.Table(n);
        server.Exec($"""
            CREATE TABLE {T("vals")} (id int PRIMARY KEY, d date, f float8, iv interval, ts timestamptz);
            INSERT INTO {T("vals")} VALUES (1, '2024-01-02', 0.1::float8 + 0.2::float8, '-1 year 2 days -03:00:00', '2024-02-29 13:14:15.5+02');
            CREATE TABLE {T("meas")} (id int, at date, v int, PRIMARY KEY (id, at)) PARTITION BY RANGE (at);
            CREATE TABLE {T("meas_2023")} PARTITION OF {T("meas")} FOR VALUES FROM ('2023-01-01') TO ('2024-01-01');
            CREATE TABLE {T("meas_2024")} PARTITION OF {T("meas")} FOR VALUES FROM ('2024-01-01') TO ('2025-01-01');
            CREATE INDEX meas_v ON {T("meas")} (v);
            INSERT INTO {T("meas")} VALUES (1, '2023-05-01', 10), (2, '2023-06-01', 20), (3, '2024-05-01', 30);
            CREATE TABLE {T("par")} (id int, name text);
            CREATE TABLE {T("chi")} (extra int) INHERITS ({T("par")});
            INSERT INTO {T("par")} VALUES (1, 'parent');
            INSERT INTO {T("chi")} VALUES (2, 'child', 9);
            CREATE TABLE {T("nv")} (x int);
            INSERT INTO {T("nv")} VALUES (-5);
            ALTER TABLE {T("nv")} ADD CONSTRAINT pos CHECK (x > 0) NOT VALID;
            CREATE SEQUENCE {T("shared_seq")} START WITH 100;
            CREATE TABLE {T("s")} (id int DEFAULT nextval('{Scratch}.shared_seq'), note text);
            INSERT INTO {T("s")} (note) VALUES ('a'), ('b');
            CREATE DOMAIN {T("posint")} AS int CHECK (VALUE > 0);
            CREATE TYPE {T("pair")} AS (a {Scratch}.posint, b text);
            CREATE TYPE {T("floatrange")} AS RANGE (subtype = float8, subtype_diff = float8mi);
            CREATE TABLE {T("dt")} (v {Scratch}.posint, p {Scratch}.pair, r {Scratch}.floatrange);
            INSERT INTO {T("dt")} VALUES (3, ROW(4, 'x'), '[1.5,2.5)');
            CREATE TABLE {T("idt")} (id int GENERATED ALWAYS AS IDENTITY (START WITH 1000), v text);
            CREATE TABLE {T("col")} (t text COLLATE "C");
            INSERT INTO {T("col")} VALUES ('b'), ('B'), ('a');
            CREATE VIEW {T("v1")} AS SELECT 1 AS x;
            CREATE VIEW {T("v2")} AS SELECT id FROM {T("vals")};
            CREATE OR REPLACE VIEW {T("v1")} AS SELECT id AS x FROM {T("v2")};
            """);
        var tables = (await server.Profile.Tables(server.Db, default)).Where(t => t.Schema == Scratch).ToList();
        var names = tables.Select(t => t.Table).ToList();
        Assert.Contains("meas_2024", names);
        var before = new List<string>();
        foreach (string n in names) before.AddRange(await Snapshot(server.Admin, server.Profile, n));

        // The export session's own settings must not leak into the text of the values.
        var (file, op) = await ExportFile(server.Profile, tables, [Scratch],
            "SET DateStyle = 'SQL, DMY'; SET extra_float_digits = 0; SET IntervalStyle = 'sql_standard'; SET TimeZone = 'Asia/Kolkata'");
        try
        {
            Assert.DoesNotContain(op.Entries(), e => e.Kind is LogKind.Warning or LogKind.Error);
            server.Exec($"DROP SCHEMA {Scratch} CASCADE");
            server.Exec($"CREATE SCHEMA {Scratch}");
            var (result, importOp) = await ImportFile(server, file, new ImportOptions(Schema: Scratch));
            Assert.True(result.Failed == 0, Errors(importOp));

            var after = new List<string>();
            foreach (string n in names) after.AddRange(await Snapshot(server.Admin, server.Profile, n));
            Assert.Equal(before, after); // no rows doubled through partitions or inheritance, dates and floats unchanged
            Assert.Equal("0.30000000000000004", server.Scalar($"SELECT f::text FROM {T("vals")}"));
            Assert.Equal("2024-01-02", server.Scalar($"SELECT d FROM {T("vals")}"));
            Assert.Equal("p", server.Scalar($"SELECT relkind::text FROM pg_class WHERE oid = '{Scratch}.meas'::regclass"));
            Assert.Equal("1", server.Scalar($"SELECT count(*) FROM pg_inherits WHERE inhrelid = '{Scratch}.meas_2024'::regclass"));
            Assert.Equal("1", server.Scalar($"SELECT count(*) FROM pg_inherits WHERE inhrelid = '{Scratch}.chi'::regclass"));
            Assert.Equal("1", server.Scalar($"SELECT count(*) FROM ONLY {T("par")}"));
            Assert.Equal("3", server.Scalar($"SELECT count(*) FROM pg_indexes WHERE schemaname = '{Scratch}' AND indexdef LIKE '%(v)%'"));
            Assert.ThrowsAny<Exception>(() => server.Exec($"INSERT INTO {T("nv")} VALUES (-1)"));
            Assert.Equal("f", server.Scalar($"SELECT convalidated::text FROM pg_constraint WHERE conname = 'pos'").Substring(0, 1));
            server.Exec($"INSERT INTO {T("s")} (note) VALUES ('c')");
            Assert.Equal("102", server.Scalar($"SELECT max(id) FROM {T("s")}"));
            server.Exec($"INSERT INTO {T("idt")} (v) VALUES ('first')");
            Assert.Equal("1000", server.Scalar($"SELECT id FROM {T("idt")}"));
            Assert.Equal("C", server.Scalar($"SELECT collation_name FROM information_schema.columns WHERE table_schema = '{Scratch}' AND table_name = 'col'"));
            Assert.ThrowsAny<Exception>(() => server.Exec($"INSERT INTO {T("dt")} (v) VALUES (-1)"));
            Assert.Equal("1", server.Scalar($"SELECT count(*) FROM {T("v1")}"));
        }
        finally { File.Delete(file); }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task The_console_query_timeout_stops_a_long_query(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        await ConnectionOptionsTests.The_query_timeout_stops_a_long_query(ui, s.Profile, s.Db, s.MySql ? "SELECT SLEEP(5)" : "SELECT pg_sleep(5)");
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Driver_parameters_take_effect(string engine)
    {
        var admin = Admin(engine);
        var p = admin with
        {
            DriverParameters = engine == "mysql"
                ? new Dictionary<string, string> { ["Keepalive"] = "30", ["Connection Lifetime"] = "60" }
                : new Dictionary<string, string> { ["Application Name"] = "rowpeek_check" }
        };
        p.Password = admin.Password;
        using var db = p.CreateConnection();
        await p.Open(db, CancellationToken.None);
        using var cmd = db.CreateCommand();
        cmd.CommandText = engine == "mysql" ? "SELECT 1" : "SELECT current_setting('application_name')";
        Assert.Equal(engine == "mysql" ? "1" : "rowpeek_check", Convert.ToString(await cmd.ExecuteScalarAsync()));
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task An_unreachable_server_fails_at_the_connection_timeout(string engine)
    {
        // 10.255.255.1 is not routed on a typical network, so the connection attempt waits for an answer that never comes.
        var p = Admin(engine) with { Host = "10.255.255.1", ConnectTimeout = 2 };
        using var db = p.CreateConnection();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<Exception>(() => p.Open(db, CancellationToken.None));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"took {clock.Elapsed}");
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task The_console_refuses_changes_to_a_database_marked_read_only(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        var marked = s.Profile.WithSchemaReadOnly(Scratch, true);
        marked.Password = s.Profile.Password;
        var page = new ConsolePage(marked, s.Db, null, ui.Work, schemas: ["other", Scratch], schema: Scratch);
        ui.Window.Content = page; await ui.Idle();
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Lang.T("Read-only") && t.IsVisible);
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        var run = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll"));
        string before = s.Scalar($"SELECT COUNT(*) FROM {s.Table("stock")}");

        foreach (var sql in new[] { "DELETE FROM stock", $"DELETE FROM {s.Table("stock")}", "SELECT 1; UPDATE stock SET note = 'x'" })
        {
            ui.Failure = null;
            editor.Text = sql;
            await ui.Click(run);
            Assert.IsType<InvalidOperationException>(ui.Failure);
        }
        Assert.Equal(before, s.Scalar($"SELECT COUNT(*) FROM {s.Table("stock")}"));
        Assert.Equal("0", s.Scalar($"SELECT COUNT(*) FROM {s.Table("stock")} WHERE note = 'x'"));

        ui.Failure = null;
        editor.Text = "SELECT COUNT(*) AS n FROM stock";
        await ui.Click(run);
        Assert.Null(ui.Failure);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task The_console_history_keeps_the_database_and_runs_there_again(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        var history = QueryHistoryTests.Fresh();
        var page = new ConsolePage(s.Profile, s.Db, null, ui.Work, schemas: ["other", Scratch], schema: Scratch, history: history);
        ui.Window.Content = page; await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        var run = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run"));
        editor.Text = "SELECT COUNT(*) AS n FROM stock";
        await ui.Click(run);
        Assert.Null(ui.Failure);
        var r = Assert.Single(history.Load());
        Assert.Equal(Scratch, r.Database);
        Assert.Equal(s.Profile.Id, r.ConnectionId);
        Assert.Equal(1, r.Rows);

        page.database.SelectedItem = "other";
        await page.UseHistory(new HistoryChoice(r, true));
        await ui.Idle();
        Assert.Null(ui.Failure);
        Assert.Equal(Scratch, page.Database);
        Assert.Equal(2, history.Load().Count);
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Console_insert_export_loads_back_into_a_copy_of_the_table(string engine)
    {
        using var s = Stock(engine); using var ui = new Ui();
        s.Exec($"INSERT INTO {s.Table("stock")}(site,sku,title,active,created) VALUES (4,1,NULL,{(s.MySql ? "0" : "FALSE")},NULL)");
        var page = new ConsolePage(s.Profile, s.Db, null, ui.Work, schemas: [Scratch], schema: Scratch);
        ui.Window.Content = page; await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        var run = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run"));
        editor.Text = "SELECT * FROM stock ORDER BY site";
        await ui.Click(run);
        Assert.Null(ui.Failure);
        string before = string.Join(";", page.results.Shown!.Rows.Select(r => string.Join("|", r)));
        string insert = await page.ExportTo(ui, ExportFormat.Insert);
        Assert.Equal(4, insert.Split("INSERT INTO", StringSplitOptions.RemoveEmptyEntries).Length);

        s.Exec($"CREATE TABLE {s.Table("stock_copy")} AS SELECT * FROM {s.Table("stock")} WHERE 1 = 0");
        editor.Text = insert.Replace("INSERT INTO stock ", "INSERT INTO stock_copy ");
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll")));
        Assert.Null(ui.Failure);
        editor.Text = "SELECT * FROM stock_copy ORDER BY site";
        await ui.Click(run);
        Assert.Equal(before, string.Join(";", page.results.Shown!.Rows.Select(r => string.Join("|", r))));
    }
    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Value_panel_formats_json_shows_blobs_and_saves_an_edit(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string t = s.Table("docs");
        string png = Convert.ToHexString(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="));
        s.Exec(s.MySql
            ? $"CREATE TABLE {t}(id INT PRIMARY KEY, j JSON, b BLOB); INSERT INTO {t} VALUES (1, '{{\"a\":1,\"list\":[1,2]}}', X'{png}')"
            : $"CREATE TABLE {t}(id INT PRIMARY KEY, j jsonb, b bytea); INSERT INTO {t} VALUES (1, '{{\"a\":1,\"list\":[1,2]}}', '\\x{png}')");
        var page = await ui.Open(s.Profile, s.Db, Scratch, "docs");
        try
        {
            page.showValue.IsChecked = true;
            var row = Assert.Single(page.Rows());
            page.Grid().SelectedItem = row;
            page.Grid().CurrentColumn = page.Grid().Columns[page.Column("b")];
            page.ShowValue();
            Assert.Equal(ValueMode.Image, page.value.Mode);
            Assert.False(page.value.Editable);

            page.Grid().CurrentColumn = page.Grid().Columns[page.Column("j")];
            page.ShowValue();
            Assert.Equal(ValueMode.Json, page.value.Mode);
            Assert.Contains("\n  \"a\": 1,", page.value.editor.Text);
            page.value.editor.Text = "{\n  \"a\": 2,\n  \"назва\": \"ї\"\n}";
            page.value.Commit();
            await ui.Click(page.save);
            Assert.Null(ui.Failure);
            Assert.Equal("2|ї", Convert.ToString(s.Scalar(s.MySql
                ? $"SELECT CONCAT(JSON_EXTRACT(j, '$.a'), '|', JSON_UNQUOTE(JSON_EXTRACT(j, '$.\"назва\"'))) FROM {t}"
                : $"SELECT (j->>'a') || '|' || (j->>'назва') FROM {t}")));
        }
        finally { page.showValue.IsChecked = false; }
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Foreign_key_navigation_finds_parent_and_child_rows_on_composite_keys(string engine)
    {
        using var s = new Server(engine); using var ui = new Ui();
        string parent = s.Table("batch"), child = s.Table("item"), self = s.Table("node");
        s.Exec($"""
            CREATE TABLE {parent}(code VARCHAR(10), n INT, label VARCHAR(20), PRIMARY KEY(code, n));
            CREATE TABLE {child}(id INT PRIMARY KEY, batch_code VARCHAR(10), batch_n INT,
              CONSTRAINT item_batch FOREIGN KEY (batch_code, batch_n) REFERENCES {parent}(code, n));
            CREATE TABLE {self}(id INT PRIMARY KEY, up INT, FOREIGN KEY (up) REFERENCES {self}(id));
            INSERT INTO {parent} VALUES ('it''s', 1, 'first'), ('it''s', 2, 'second'), ('b', 1, 'third');
            INSERT INTO {child} VALUES (1, 'it''s', 2), (2, 'it''s', 2), (3, 'b', 1), (4, NULL, NULL);
            """);
        var links = await ForeignLinks.Load(s.Db, s.Profile, new TableName(Scratch, "item"), default);
        var link = Assert.Single(links);
        Assert.Equal(["batch_code", "batch_n"], link.ChildColumns);
        Assert.Equal(["code", "n"], link.ParentColumns);
        Assert.Equal(new TableName(Scratch, "batch"), link.Parent);
        Assert.Equal(new TableName(Scratch, "item"), link.Child);
        Assert.Equal("item_batch", Assert.Single(await ForeignLinks.Load(s.Db, s.Profile, new TableName(Scratch, "batch"), default)).Name);
        var loop = Assert.Single(await ForeignLinks.Load(s.Db, s.Profile, new TableName(Scratch, "node"), default));
        Assert.Equal(loop.Child, loop.Parent);

        var items = await ui.Open(s.Profile, s.Db, Scratch, "item");
        var rows = items.Rows();
        items.Grid().SelectedItem = rows[0];
        items.Grid().CurrentColumn = items.Grid().Columns[items.Column("batch_n")];
        Assert.Equal("item_batch", items.CurrentParentLink()?.Name);
        string? up = items.ParentFilter(link, rows[0]);
        Assert.Equal("code = 'it''s' AND n = 2", up);
        Assert.Null(items.ParentFilter(link, rows[3]));

        var batches = await ui.Open(s.Profile, s.Db, Scratch, "batch");
        await batches.Show(up!, default);
        await ui.Idle();
        Assert.Null(ui.Failure);
        Assert.Equal(["second"], batches.Rows().Select(r => r[2].Text));

        string? down = batches.ChildFilter(Assert.Single(batches.Incoming()), batches.Rows()[0]);
        Assert.Equal("batch_code = 'it''s' AND batch_n = 2", down);
        items = await ui.Open(s.Profile, s.Db, Scratch, "item");
        await items.Show(down!, default);
        await ui.Idle();
        Assert.Equal([1, 2], items.Rows().Select(r => Convert.ToInt32(r[0].Original)));
    }
}
