using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class SchemaOpsTests
{
    private static Profile P(Engine e) => new(Guid.NewGuid(), "p", e, "h", 1, "u", e == Engine.MySQL ? "" : "db", false);
    private static readonly TableName Users = new("app", "user \"list\"");

    [Theory]
    [InlineData("PostgreSQL", "pg_catalog", true)]
    [InlineData("PostgreSQL", "pg_toast", true)]
    [InlineData("PostgreSQL", "information_schema", true)]
    [InlineData("PostgreSQL", "public", false)]
    [InlineData("PostgreSQL", "pg_temp_3", true)]
    [InlineData("PostgreSQL", "pg_toast_temp_3", true)]
    [InlineData("MySQL", "MySQL", true)]
    [InlineData("MySQL", "performance_schema", true)]
    [InlineData("MySQL", "sys", true)]
    [InlineData("MySQL", "shop", false)]
    [InlineData("SQLite", "main", true)]
    [InlineData("SQLite", "temp", true)]
    [InlineData("SQLite", "aux", false)]
    public void Protected_schemas(string engine, string schema, bool expected) =>
        Assert.Equal(expected, SchemaOps.IsProtected(Enum.Parse<Engine>(engine), schema));

    [Fact]
    public void Create_schema_sql()
    {
        Assert.Equal("CREATE SCHEMA \"new one\"", SchemaOps.CreateSchema(P(Engine.PostgreSQL), "new one"));
        Assert.Equal("CREATE DATABASE `sh``op` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci", SchemaOps.CreateSchema(P(Engine.MySQL), "sh`op"));
        Assert.Equal("CREATE DATABASE `old` CHARACTER SET latin1", SchemaOps.CreateSchema(P(Engine.MySQL), "old", "latin1"));
        Assert.Throws<NotSupportedException>(() => SchemaOps.CreateSchema(P(Engine.SQLite), "x"));
    }

    [Fact]
    public void Attach_quotes_path_and_alias() =>
        Assert.Equal("ATTACH DATABASE 'C:\\it''s.db' AS \"aux\"", SchemaOps.Attach(P(Engine.SQLite), "C:\\it's.db", "aux"));

    [Fact]
    public void Attach_rejects_nul_in_path() =>
        Assert.Throws<ArgumentException>(() => SchemaOps.Attach(P(Engine.SQLite), "a\0b.db", "aux"));

    [Theory]
    [InlineData(true, 0L, null)]
    [InlineData(true, 5L, 5L)]
    [InlineData(false, 0L, 0L)]
    [InlineData(true, null, null)]
    public void Normalize_never_reports_zero_for_non_empty(bool any, long? estimate, long? expected) =>
        Assert.Equal(expected, SchemaOps.Normalize(any, estimate));

    [Fact]
    public void Drop_schema_sql()
    {
        Assert.Equal("DROP SCHEMA \"app\" CASCADE", SchemaOps.DropSchema(P(Engine.PostgreSQL), "app", true));
        Assert.Equal("DROP SCHEMA \"app\"", SchemaOps.DropSchema(P(Engine.PostgreSQL), "app", false));
        Assert.Equal("DROP DATABASE `app`", SchemaOps.DropSchema(P(Engine.MySQL), "app", true));
        Assert.Equal("DETACH DATABASE \"aux\"", SchemaOps.DropSchema(P(Engine.SQLite), "aux", false));
    }

    [Fact]
    public void Table_sql()
    {
        Assert.Equal("DROP TABLE \"app\".\"user \"\"list\"\"\" CASCADE", SchemaOps.DropTable(P(Engine.PostgreSQL), Users, true));
        Assert.Equal("DROP TABLE `app`.`user \"list\"`", SchemaOps.DropTable(P(Engine.MySQL), Users, true));
        Assert.Equal("TRUNCATE \"app\".\"user \"\"list\"\"\" RESTART IDENTITY", SchemaOps.Truncate(P(Engine.PostgreSQL), Users, true));
        Assert.Equal("TRUNCATE TABLE `app`.`user \"list\"`", SchemaOps.Truncate(P(Engine.MySQL), Users, true));
        Assert.Equal("DELETE FROM \"app\".\"user \"\"list\"\"\"", SchemaOps.Truncate(P(Engine.SQLite), Users, false));
    }

    [Fact]
    public async Task Rows_and_execute_on_sqlite()
    {
        using var f = new Sqlite();
        var stock = new TableName("main", "stock");
        Assert.Equal(new SchemaOps.RowInfo(true, 3), await SchemaOps.Rows(f.Db, f.Profile, stock, default));
        var op = new OperationLog().Start("truncate", "fixture");
        await SchemaOps.Execute(f.Db, [SchemaOps.Truncate(f.Profile, stock, false)], op, default);
        Assert.Equal(new SchemaOps.RowInfo(false, 0), await SchemaOps.Rows(f.Db, f.Profile, stock, default));
        var entry = Assert.Single(op.Entries());
        Assert.Equal(LogKind.Statement, entry.Kind);
        Assert.Equal(3, entry.Rows);
    }

    [Fact]
    public async Task Execute_logs_the_failing_statement_and_stops()
    {
        using var f = new Sqlite();
        var op = new OperationLog().Start("drop", "fixture");
        await Assert.ThrowsAnyAsync<Exception>(() => SchemaOps.Execute(f.Db,
            ["DROP TABLE \"main\".\"missing\"", "DROP TABLE \"main\".\"audit\""], op, default));
        Assert.Equal(1, op.Errors);
        Assert.Equal("1", f.Scalar("SELECT count(*) FROM sqlite_schema WHERE name='audit'"));
    }

    [Fact]
    public async Task Sqlite_tables_linked_by_foreign_keys_are_emptied_and_dropped_together()
    {
        using var f = new Sqlite();
        f.Exec("""
            PRAGMA foreign_keys = ON;
            CREATE TABLE parent(id INTEGER PRIMARY KEY);
            CREATE TABLE child(id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent(id));
            INSERT INTO parent VALUES (1); INSERT INTO child VALUES (1, 1);
            """);
        TableName[] both = [new("main", "parent"), new("main", "child")]; // parent first: the order that fails one by one
        var op = new OperationLog().Start("clear", "fixture");
        await SchemaOps.Execute(f.Db, SchemaOps.Truncate(f.Profile, both, false), op, default);
        Assert.Equal("0", f.Scalar("SELECT count(*) FROM child"));
        f.Exec("INSERT INTO parent VALUES (1); INSERT INTO child VALUES (1, 1)");
        // A failure in the middle leaves every table as it was.
        await Assert.ThrowsAnyAsync<Exception>(() => SchemaOps.Execute(f.Db,
            SchemaOps.Truncate(f.Profile, [both[0], new("main", "missing")], false), op, default));
        Assert.Equal("1", f.Scalar("SELECT count(*) FROM parent"));
        await SchemaOps.Execute(f.Db, SchemaOps.DropTables(f.Profile, both, false), op, default);
        Assert.Equal("0", f.Scalar("SELECT count(*) FROM sqlite_schema WHERE name IN ('parent', 'child')"));
    }
}
