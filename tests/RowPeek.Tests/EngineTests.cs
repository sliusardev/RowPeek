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

public class EngineTests
{
    private const string Scratch = "rowpeek_check";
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
        var editor = page.GetVisualDescendants().OfType<TextEditor>().Single();
        var run = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run"));
        var results = page.GetVisualDescendants().OfType<DataGrid>().Single();
        editor.Text = $"SELECT 1 AS a; SELECT title AS b FROM {s.Table("stock")} ORDER BY site;";
        await ui.Click(run);
        Assert.Null(ui.Failure);
        Assert.Equal("b", ((TextBlock)results.Columns.Single().Header!).Text);
        editor.Text = $"UPDATE {s.Table("stock")} SET note = 'x' WHERE site = 1";
        await ui.Click(run);
        Assert.Empty(results.Columns);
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
}
