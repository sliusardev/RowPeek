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
    public async Task Sqlite_rebuild_keeps_the_rowid_kind_and_checks_only_related_tables()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        object? Run(string sql) { cmd.CommandText = sql; return cmd.ExecuteScalar(); }
        Run("""
            CREATE TABLE items(id INTEGER PRIMARY KEY, title TEXT);
            CREATE TABLE counted(id INTEGER PRIMARY KEY AUTOINCREMENT, title TEXT);
            PRAGMA foreign_keys=OFF;
            CREATE TABLE elsewhere(id INTEGER PRIMARY KEY, other INTEGER REFERENCES parent_rows(id));
            CREATE TABLE parent_rows(id INTEGER PRIMARY KEY);
            INSERT INTO elsewhere VALUES (1, 99);
            PRAGMA foreign_keys=ON;
            CREATE TABLE children(id INTEGER PRIMARY KEY, item INTEGER REFERENCES items(id), other INTEGER REFERENCES parent_rows(id));
            """);
        foreach (string name in new[] { "items", "counted" })
        {
            var t = new TableName("main", name);
            var s = await TableStructure.Load(db, P, t, default);
            Assert.True(s.Columns[0].AutoIncrement);
            await TableDdl.Execute(db, P, TableDdl.Alter(P, t, s, s with { Columns = [s.Columns[0], s.Columns[1] with { Nullable = false }] }), default, s, t);
            string sql = (string)Run($"SELECT sql FROM sqlite_schema WHERE name='{name}'")!;
            Assert.Equal(name == "counted", sql.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("PRIMARY KEY", sql);
        }
        // The violation in "elsewhere" does not block editing "items"; one in a table that references "items" does,
        // but only when it is against "items".
        Run("PRAGMA foreign_keys=OFF; INSERT INTO children VALUES (1, 42, NULL); PRAGMA foreign_keys=ON");
        var items = await TableStructure.Load(db, P, T, default);
        var plan = TableDdl.Alter(P, T, items, items with { Columns = [items.Columns[0], items.Columns[1] with { Nullable = true }] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => TableDdl.Execute(db, P, plan, default, items, T));
        Run("PRAGMA foreign_keys=OFF; DELETE FROM children; INSERT INTO children VALUES (2, NULL, 77); PRAGMA foreign_keys=ON");
        await TableDdl.Execute(db, P, plan, default, items, T);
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
    public void Mysql_creates_a_table_and_its_indexes_in_one_statement()
    {
        var p = P with { Engine = Engine.MySQL };
        var s = new TableStructure([new("id", "int", false, null, true, true, null), new("title", "text", true, null, false, false, null)], [], [],
            [new("by_title", KeyKind.UniqueIndex, ["title(12)"]), new("words", KeyKind.Index, ["title"]) { Method = "FULLTEXT" }]);
        string sql = Assert.Single(TableDdl.Create(p, T, s));
        Assert.Contains("UNIQUE INDEX `by_title` (`title`(12))", sql);
        Assert.Contains("FULLTEXT INDEX `words` (`title`)", sql);
        Assert.Equal(2, TableDdl.Create(P with { Engine = Engine.PostgreSQL }, T, s with { Indexes = [s.Indexes[1] with { Method = "" }] }).Count);
    }

    [Theory, InlineData("8.0.13", true), InlineData("8.0.36-28", true), InlineData("8.4.3", true), InlineData("9.1.0", true),
     InlineData("8.0.12", false), InlineData("5.7.44-log", false), InlineData("", false)]
    public void Key_expressions_are_read_only_where_mysql_has_them(string version, bool expected) =>
        Assert.Equal(expected, TableStructure.HasKeyExpressions(version));

    [Theory, InlineData("MySQL"), InlineData("PostgreSQL")]
    public void Index_parts_keep_prefixes_expressions_and_quoted_names(string engine)
    {
        var p = P with { Engine = Enum.Parse<Engine>(engine) };
        var s = new TableStructure([new("title", "text", true, null, false, false, null), new("First Name", "text", true, null, false, false, null)], [], [], []);
        var model = s with { Indexes = [new("ix", KeyKind.Index, StructurePage.Split("(coalesce(title, 'a,b')), First Name DESC, title(5)"))] };
        string sql = string.Join(";", TableDdl.Create(p, T, model));
        Assert.Contains("((coalesce(title, 'a,b')))", sql);
        Assert.Contains(p.Quote("First Name") + " DESC", sql);
        // Only MySQL has prefix parts; elsewhere title(5) stays one quoted (and unknown) name.
        Assert.Contains(engine == "MySQL" ? "`title`(5)" : "\"title(5)\"", sql);
        Assert.Throws<FormatException>(() => TableDdl.Create(p, T, s with { Indexes = [new("ix", KeyKind.Index, ["(title); DROP TABLE (x)"])] }));
    }

    [Fact]
    public void A_renamed_partial_index_keeps_the_condition_the_server_wrote()
    {
        var p = P with { Engine = Engine.PostgreSQL };
        var b = new TableStructure([new("code", "text", true, null, false, false, null)], [], [],
            [new("ix", KeyKind.Index, ["code"]) { Where = "((code COLLATE \"C\") > 'a'::text)" }]);
        var renamed = b with { Indexes = [b.Indexes[0] with { Name = "ix_2" }] };
        Assert.Contains("WHERE ((code COLLATE \"C\") > 'a'::text)", string.Join(";", TableDdl.Alter(p, T, b, renamed)));
        // A condition changed in the editor still goes through the filter grammar.
        var typed = b with { Indexes = [b.Indexes[0] with { Where = "code > 'a'; DROP TABLE x" }] };
        Assert.Throws<FormatException>(() => TableDdl.Alter(p, T, b, typed));
        var edited = b with { Indexes = [b.Indexes[0] with { Where = "(code)::text > 'a'" }] };
        Assert.Throws<FormatException>(() => TableDdl.Alter(p, T, b, edited));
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
