using Microsoft.Data.Sqlite;
using Xunit;

namespace RowPeek.Tests;

public class TableDdlTests
{
    private static readonly Profile P = new(Guid.NewGuid(), "test", Engine.SQLite, "", 0, "", "", false);
    private static readonly TableName T = new("main", "items");

    [Theory, InlineData("SQLite"), InlineData("MySQL"), InlineData("PostgreSQL")]
    public void Create_and_alter(string engine)
    {
        var p = P with { Engine = Enum.Parse<Engine>(engine) };
        var id = new ColumnInfo("id", "integer", false, null, true, true, null);
        var label = new ColumnInfo("title", "varchar(40)", true, "now()", false, false, null);
        var s = new TableStructure([id, label, new("stamp", "timestamp", true, "CURRENT_TIMESTAMP", false, false, null) { Expression = true }],
            [], [new("parent_fk", KeyKind.Foreign, ["id"], new("main", "parents"), ["id"]) { Delete = "CASCADE" }],
            [new("by_title", KeyKind.UniqueIndex, ["title"]) { Where = engine == "MySQL" ? "" : "id > 0" }]);
        string sql = string.Join(" ", TableDdl.Create(p, T, s));
        foreach (string part in new[] { "PRIMARY KEY", "UNIQUE", "ON DELETE CASCADE", "DEFAULT 'now()'", "DEFAULT CURRENT_TIMESTAMP" })
            Assert.Contains(part, sql);
        if (engine != "MySQL") Assert.Contains("WHERE", sql);
        var before = new TableStructure([id with { OriginalName = "id" }, label with { OriginalName = "title" }], [], [], []);
        string Change(params ColumnInfo[] columns) => string.Join(" ", TableDdl.Alter(p, T, before, before with { Columns = columns }));
        Assert.Contains("ADD COLUMN", Change([.. before.Columns, s.Columns[2] with { Default = null, Expression = false }]));
        Assert.Contains("DROP COLUMN", Change(before.Columns[0]));
        Assert.Contains(engine == "MySQL" ? "CHANGE COLUMN" : "RENAME COLUMN", Change(before.Columns[0], before.Columns[1] with { Name = "caption" }));
        Assert.Throws<FormatException>(() => Change(before.Columns[0], label with { Type = "text); DROP TABLE items; --" }));
    }

    [Fact]
    public async Task Rebuild_preserves_objects_and_rolls_back_failed_copy()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        object? Run(string sql) { cmd.CommandText = sql; return cmd.ExecuteScalar(); }
        Run("""
            PRAGMA foreign_keys=ON;
            CREATE TABLE items(id INTEGER PRIMARY KEY AUTOINCREMENT, title TEXT, amount INT CHECK(amount>0));
            CREATE INDEX ix ON items(title DESC) WHERE amount>0;
            CREATE TRIGGER tr AFTER INSERT ON items BEGIN UPDATE items SET amount=2 WHERE id=new.id; END;
            INSERT INTO items VALUES(1,NULL,1);
            """);
        var s = await TableStructure.Load(db, P, T, default);
        var plan = TableDdl.Alter(P, T, s, s with { Columns = [s.Columns[0], s.Columns[1] with { Type = "varchar(80)", Nullable = false }, s.Columns[2]] });
        Task Apply() => TableDdl.Execute(db, P, plan, default, s, T);
        await Assert.ThrowsAsync<SqliteException>(Apply);
        Assert.Equal(1L, Run("PRAGMA foreign_keys"));
        Run("UPDATE items SET title='saved'");
        await Apply();
        Assert.Equal("saved", Run("SELECT title FROM items"));
        Run("INSERT INTO items(title,amount) VALUES('next',1)");
        Assert.Equal(2L, Run("SELECT amount FROM items WHERE id=2"));
        Assert.Throws<SqliteException>(() => Run("UPDATE items SET amount=0"));
        var loaded = await TableStructure.Load(db, P, T, default);
        Assert.False(loaded.Columns[1].Nullable);
        Assert.Equal("amount>0", Assert.Single(loaded.Indexes).Where);
        await Assert.ThrowsAsync<InvalidOperationException>(Apply);
        Assert.Equal(1L, Run("PRAGMA foreign_keys"));
    }

    [Fact]
    public async Task Sqlite_foreign_key_check_prevents_invalid_rebuild()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        object? Run(string sql) { cmd.CommandText = sql; return cmd.ExecuteScalar(); }
        Run("""
            CREATE TABLE parents(id INTEGER PRIMARY KEY);
            CREATE TABLE items(id INTEGER PRIMARY KEY, parent INTEGER);
            INSERT INTO items VALUES (1,42);
            """);
        var b = await TableStructure.Load(db, P, T, default);
        var a = b with { ForeignKeys = [new("ref_items", KeyKind.Foreign, ["parent"], new("main", "parents"), ["id"]) { Delete = "CASCADE" }] };
        var plan = TableDdl.Alter(P, T, b, a);
        Task Apply() => TableDdl.Execute(db, P, plan, default, b, T);
        await Assert.ThrowsAsync<InvalidOperationException>(Apply);
        Assert.Equal(42L, Run("SELECT parent FROM items"));
        Run("INSERT INTO parents VALUES (42)");
        await Apply();
        var fk = Assert.Single((await TableStructure.Load(db, P, T, default)).ForeignKeys);
        Assert.Equal("ref_items", fk.Name);
        Assert.Equal("CASCADE", fk.Delete);
        Run("DELETE FROM parents");
        Assert.Equal(0L, Run("SELECT count(*) FROM items"));
    }

    [Fact]
    public async Task Sqlite_rebuild_keeps_untyped_values_and_dependent_views()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        object? Run(string sql) { cmd.CommandText = sql; return cmd.ExecuteScalar(); }
        Run("""
            CREATE TABLE items(code, title TEXT);
            INSERT INTO items VALUES('007','a');
            CREATE VIEW codes AS SELECT code, title FROM items;
            """);
        var s = await TableStructure.Load(db, P, T, default);
        var plan = TableDdl.Alter(P, T, s, s with { Columns = [s.Columns[0] with { Nullable = false }, s.Columns[1] with { Name = "caption" }] });
        await TableDdl.Execute(db, P, plan, default, s, T);
        Assert.Equal("text", Run("SELECT typeof(code) FROM items"));
        Assert.Equal("007", Run("SELECT code FROM codes"));
        Assert.Equal("a", Run("SELECT caption FROM codes"));
        Assert.Equal(0L, Run("PRAGMA legacy_alter_table"));
    }

    [Fact]
    public void Mysql_wraps_expression_defaults_and_splits_renewed_foreign_keys()
    {
        var p = P with { Engine = Engine.MySQL };
        var u = new ColumnInfo("u", "varchar(36)", true, "uuid()", false, false, null) { OriginalName = "u", Expression = true };
        var d = new ColumnInfo("d", "datetime", true, "CURRENT_TIMESTAMP", false, false, null) { OriginalName = "d", Expression = true };
        var fk = new KeyInfo("fk1", KeyKind.Foreign, ["u"], new("main", "parents"), ["id"]) { OriginalName = "fk1" };
        var b = new TableStructure([u, d], [], [fk], []);
        string sql = Assert.Single(TableDdl.Alter(p, T, b, b with { Columns = [u with { Comment = "x" }, d with { Comment = "y" }] }));
        Assert.Contains("DEFAULT (uuid())", sql);
        Assert.Contains("DEFAULT CURRENT_TIMESTAMP COMMENT", sql);
        var plan = TableDdl.Alter(p, T, b, b with { ForeignKeys = [fk with { Delete = "CASCADE" }] });
        Assert.Equal(2, plan.Count);
        Assert.Contains("DROP FOREIGN KEY", plan[0]);
        Assert.DoesNotContain("DROP FOREIGN KEY", plan[1]);
    }

    [Fact]
    public void Mysql_modify_preserves_column_attributes()
    {
        var p = P with { Engine = Engine.MySQL };
        var c = new ColumnInfo("name", "varchar(20)", true, "a'b", false, false, "label")
        { OriginalName = "name", Collation = "utf8mb4_bin" };
        var b = new TableStructure([c], [], [], []);
        string sql = Assert.Single(TableDdl.Alter(p, T, b, b with { Columns = [c with { Nullable = false }] }));
        Assert.Contains("MODIFY COLUMN", sql);
        Assert.Contains("COLLATE " + p.Quote(c.Collation), sql);
        Assert.Contains("DEFAULT " + SqlLiteral.Text(Engine.MySQL, c.Default!), sql);
        Assert.Contains("COMMENT 'label'", sql);
    }
}
