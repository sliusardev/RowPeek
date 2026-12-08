using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// The console refuses SQL that changes a database marked read-only, and shows the mark beside the database picker.
public class ConsoleGuardTests
{
    [Theory]
    [InlineData("SELECT * FROM t", false)]
    [InlineData("  (SELECT 1) UNION (SELECT 2)", false)]
    [InlineData("SHOW TABLES", false)]
    [InlineData("EXPLAIN DELETE FROM t", false)]
    [InlineData("EXPLAIN ANALYZE DELETE FROM t", true)]
    [InlineData("EXPLAIN ANALYZE SELECT * FROM t", false)]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x", false)]
    [InlineData("WITH x AS (DELETE FROM t RETURNING *) SELECT * FROM x", true)]
    [InlineData("SELECT a INTO @v FROM t", false)]
    [InlineData("SELECT * INTO copy FROM t", true)]
    [InlineData("SELECT 'delete from t' AS note", false)]
    [InlineData("SELECT \"update\" FROM t", false)]
    [InlineData("PRAGMA table_info(t)", false)]
    [InlineData("PRAGMA user_version = 3", true)]
    [InlineData("BEGIN", false)]
    [InlineData("SET search_path TO app", false)]
    [InlineData("INSERT INTO t VALUES (1)", true)]
    [InlineData("update t set a = 1", true)]
    [InlineData("REPLACE INTO t VALUES (1)", true)]
    [InlineData("CREATE TABLE t(a int)", true)]
    [InlineData("TRUNCATE t", true)]
    [InlineData("CALL do_things()", true)]
    [InlineData("VACUUM", true)]
    public void Statements_that_may_change_data(string sql, bool changes) =>
        Assert.Equal(changes, ConsoleGuard.Changes(sql, Engine.PostgreSQL));

    private static Profile Marked(Engine engine, params string[] schemas) =>
        new(Guid.NewGuid(), "p", engine, "h", 1, "u", engine == Engine.SQLite ? ":memory:" : "", false, ReadOnlySchemas: schemas);

    private static async Task<string?> Target(Profile p, string sql, string? current = null) =>
        (await ConsoleGuard.ReadOnlyTarget(p, sql, current, CancellationToken.None))?.Schema;

    [Theory]
    [InlineData("UPDATE t SET a = 1", "prod", "prod")]
    [InlineData("UPDATE t SET a = 1", "dev", null)]
    [InlineData("UPDATE prod.t SET a = 1", "dev", "prod")]
    [InlineData("UPDATE `PROD`.t SET a = 1", "dev", "PROD")]       // MySQL database names ignore case on Windows and macOS
    [InlineData("SELECT * FROM prod.t", "dev", null)]
    [InlineData("SELECT * FROM t", "prod", null)]
    [InlineData("USE prod; DELETE FROM t", "dev", "prod")]
    [InlineData("USE dev; DELETE FROM t", "prod", null)]
    [InlineData("UPDATE dev.t SET a = 'prod.x' -- prod.t\n", "dev", null)]
    [InlineData("INSERT INTO dev.t SELECT * FROM prod.t", "dev", null)]   // copying out of a marked database is fine
    [InlineData("INSERT INTO prod.t SELECT * FROM dev.t", "dev", "prod")]
    [InlineData("INSERT INTO t SELECT * FROM dev.t", "prod", "prod")]
    [InlineData("DELETE dev.t FROM dev.t JOIN prod.p ON p.id = t.id", "dev", "prod")] // multi-table forms: every database named counts
    [InlineData("SELECT a INTO @v FROM prod.t", "dev", null)]
    [InlineData("DELIMITER ;;\nCREATE PROCEDURE p() BEGIN SELECT 1; END;;\nDELIMITER ;", "prod", "prod")]
    public async Task MySQL_targets(string sql, string current, string? refused) =>
        Assert.Equal(refused, await Target(Marked(Engine.MySQL, "prod"), sql, current));

    [Fact]
    public async Task MySQL_without_a_chosen_database_uses_the_profile_database()
    {
        var p = Marked(Engine.MySQL, "prod") with { Database = "prod" };
        Assert.Equal("prod", await Target(p, "DELETE FROM t"));
        Assert.Null(await Target(Marked(Engine.MySQL, "prod"), "DELETE FROM t"));
    }

    [Theory]
    [InlineData("DELETE FROM t", "prod", "prod")]
    [InlineData("DELETE FROM t", null, null)]                         // public
    [InlineData("SET search_path TO prod; DELETE FROM t", "app", "prod")]
    [InlineData("DELETE FROM Prod.t", "app", "prod")]                 // unquoted names fold to lower case
    [InlineData("DELETE FROM \"Prod\".t", "app", null)]               // a different schema
    [InlineData("WITH x AS (DELETE FROM prod.t RETURNING *) SELECT * FROM x", "app", "prod")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM prod.t", "app", "prod")]
    [InlineData("EXPLAIN DELETE FROM prod.t", "app", null)]
    [InlineData("DO $$ BEGIN DELETE FROM t; END $$", "prod", "prod")]
    [InlineData("SELECT $$prod.t$$ AS text", "app", null)]
    [InlineData("SELECT arr[1] FROM prod.t", "app", null)]
    public async Task PostgreSQL_targets(string sql, string? current, string? refused) =>
        Assert.Equal(refused, await Target(Marked(Engine.PostgreSQL, "prod"), sql, current));

    [Theory]
    [InlineData("INSERT INTO aux.notes(body) VALUES ('x')", "aux")]
    [InlineData("INSERT INTO [aux].notes(body) VALUES ('x')", "aux")]
    [InlineData("INSERT INTO notes(body) VALUES ('x')", null)]          // main
    [InlineData("PRAGMA aux.user_version = 3", "aux")]
    [InlineData("PRAGMA aux.table_info(notes)", null)]
    public async Task SQLite_targets(string sql, string? refused) =>
        Assert.Equal(refused, await Target(Marked(Engine.SQLite, "aux"), sql));

    [Fact]
    public async Task A_read_only_connection_is_left_to_the_server_and_no_marks_mean_no_check()
    {
        Assert.Null(await Target(Marked(Engine.MySQL, "prod") with { ReadOnly = true }, "DELETE FROM t", "prod"));
        Assert.Null(await Target(Marked(Engine.MySQL), "DELETE FROM t", "prod"));
    }

    private static TextBlock Badge(ConsolePage page) =>
        page.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == Lang.T("Read-only"));

    [AvaloniaFact]
    public async Task The_console_refuses_changes_to_a_marked_database_and_still_reads_it()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var marked = f.Profile with { ReadOnlySchemas = ["aux"] };
        var (failure, log, _) = await ConnectionOptionsTests.RunConsole(ui, marked, f.Db, "UPDATE aux.notes SET body = 'changed'");
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("aux", failure!.Message);
        Assert.Equal("first", f.Scalar("SELECT body FROM aux.notes"));
        var op = Assert.Single(log.Operations);
        Assert.Equal(OperationState.Failed, op.State);
        Assert.Contains(op.Entries(), e => e.Kind == LogKind.Error && e.Text.Contains("aux"));

        var (read, _, _) = await ConnectionOptionsTests.RunConsole(ui, marked, f.Db, "SELECT body FROM aux.notes");
        Assert.Null(read);
        var (other, _, _) = await ConnectionOptionsTests.RunConsole(ui, marked, f.Db, "UPDATE stock SET title = 'x' WHERE site = 1");
        Assert.Null(other);
        Assert.Equal("x", f.Scalar("SELECT title FROM stock WHERE site = 1"));
    }

    [AvaloniaFact]
    public async Task The_badge_shows_when_unqualified_SQL_lands_in_a_marked_database()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var plain = new ConsolePage(f.Profile with { ReadOnlySchemas = ["aux"] }, f.Db, null, ui.Work);
        ui.Window.Content = plain;
        await ui.Idle();
        Assert.False(Badge(plain).IsVisible); // unqualified names resolve to main
        var locked = new ConsolePage(f.Profile with { ReadOnlySchemas = ["main"] }, f.Db, null, ui.Work);
        ui.Window.Content = locked;
        await ui.Idle();
        Assert.True(Badge(locked).IsVisible);
    }

    [AvaloniaFact]
    public async Task The_badge_follows_the_database_picker()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var p = new Profile(Guid.NewGuid(), "m", Engine.MySQL, "h", 3306, "u", "", false, ReadOnlySchemas: ["prod"]);
        var page = new ConsolePage(p, f.Db, null, ui.Work, schemas: ["dev", "prod"], schema: "dev");
        ui.Window.Content = page;
        await ui.Idle();
        Assert.False(Badge(page).IsVisible);
        page.database.SelectedItem = "prod";
        Assert.True(Badge(page).IsVisible);
    }
}
