using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpStructureTests
{
    private static readonly Profile Lite = new(Guid.NewGuid(), "lite", Engine.SQLite, "", 0, "", ":memory:", false);

    private static SqliteConnection Db(string sql)
    {
        var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
        return db;
    }

    [Fact]
    public async Task Sqlite_table_has_ddl_indexes_triggers_and_generated_columns()
    {
        using var db = Db("""
            CREATE TABLE "order items" (id INTEGER PRIMARY KEY, qty INTEGER, price REAL, total REAL GENERATED ALWAYS AS (qty * price) VIRTUAL);
            CREATE INDEX ix_qty ON "order items"(qty);
            CREATE TABLE log (msg TEXT);
            CREATE TRIGGER tr AFTER INSERT ON "order items" BEGIN INSERT INTO log VALUES ('x'); END;
            CREATE VIEW big AS SELECT * FROM "order items" WHERE qty > 10;
            CREATE TRIGGER big_insert INSTEAD OF INSERT ON big BEGIN SELECT 1; END;
            """);
        var t = await DumpStructure.Table(db, Lite, new TableName("main", "order items"), false, default);
        Assert.StartsWith("CREATE TABLE \"order items\"", Assert.Single(t.Create));
        Assert.Equal(["id", "qty", "price", "total"], t.Columns.Select(c => c.Name));
        Assert.Equal([false, false, false, true], t.Columns.Select(c => c.Generated));
        Assert.Contains(t.AfterData, s => s.StartsWith("CREATE INDEX ix_qty"));
        Assert.Contains(t.AfterData, s => s.StartsWith("CREATE TRIGGER tr"));
        Assert.Empty(t.ForeignKeys);
        Assert.Empty(t.SyncSequences);

        var extras = await DumpStructure.Extras(db, Lite, "main", false, default);
        var view = Assert.Single(extras.Views);
        Assert.Equal(("VIEW", "\"big\""), (view.Kind, view.Name));
        Assert.StartsWith("CREATE VIEW big", view.Sql);
        Assert.Equal("\"big_insert\"", Assert.Single(extras.Triggers).Name);
    }

    [Fact]
    public void Names_and_drops()
    {
        var my = Lite with { Engine = Engine.MySQL };
        var pg = Lite with { Engine = Engine.PostgreSQL };
        var t = new TableName("shop", "order");
        Assert.Equal("`order`", DumpStructure.NameFor(my, t, false));
        Assert.Equal("`shop`.`order`", DumpStructure.NameFor(my, t, true));
        Assert.Equal("\"order\"", DumpStructure.NameFor(Lite, t, true));
        Assert.Equal("DROP TABLE IF EXISTS \"x\" CASCADE", DumpStructure.Drop(pg, "\"x\""));
        Assert.Equal("DROP TABLE IF EXISTS `x`", DumpStructure.Drop(my, "`x`"));
    }

    [Fact]
    public void Dependency_order_puts_each_item_after_what_it_reads()
    {
        // v1 reads v2, v2 reads t (not in the list), v3 has no dependencies; a cycle keeps the given order.
        var deps = new Dictionary<string, string[]> { ["v1"] = ["v2"], ["v2"] = ["t"], ["v3"] = [] };
        Assert.Equal(["v2", "v1", "v3"], DumpStructure.TopoOrder(["v1", "v2", "v3"], v => v, v => deps[v]));
        var cycle = new Dictionary<string, string[]> { ["a"] = ["b"], ["b"] = ["a"] };
        Assert.Equal(["a", "b"], DumpStructure.TopoOrder(["a", "b"], v => v, v => cycle[v]));
    }

    [Fact]
    public void MySql_view_text_reads_from_tables_not_from_aliases()
    {
        const string total = "CREATE VIEW `total` AS select `t`.`id` AS `id`,`t`.`flag` AS `summary` from `t`";
        const string summary = "CREATE VIEW `summary` AS select `total`.`id` AS `total` from `total`";
        Assert.False(DumpStructure.ReadsFrom(total, "summary"));
        Assert.True(DumpStructure.ReadsFrom(summary, "total"));
        Assert.True(DumpStructure.ReadsFrom("select 1 from (`db`.`a` join `db`.`b` on(1))", "b"));
        Assert.True(DumpStructure.ReadsFrom("select 1 from `db`.`a`", "a"));
    }
}
