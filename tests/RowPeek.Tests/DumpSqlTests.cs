using System.Text;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpSqlTests
{
    private static SqlStatement S(string text, SqlStatementKind kind = SqlStatementKind.Sql) => new(text, 1, kind);

    [Theory]
    [InlineData("INSERT INTO `rqw_users` (`id`) VALUES (1)", null, "rqw_users")]
    [InlineData("INSERT IGNORE INTO `db`.`t` VALUES (1)", "db", "t")]
    [InlineData("insert low_priority ignore into t values (1)", null, "t")]
    [InlineData("REPLACE INTO `a``b` VALUES (1)", null, "a`b")]
    [InlineData("INSERT t VALUES (1)", null, "t")]
    public void MySql_insert_targets(string sql, string? schema, string table)
    {
        var t = DumpSql.Target(S(sql), Engine.MySQL)!;
        Assert.Equal((schema, table), (t.Schema, t.Table));
    }

    [Fact]
    public void PostgreSql_targets_fold_unquoted_names()
    {
        var copy = DumpSql.Target(S("COPY Public.\"Order Items\" (a, b) FROM stdin", SqlStatementKind.Copy), Engine.PostgreSQL)!;
        Assert.Equal(("public", "Order Items"), (copy.Schema, copy.Table));
        Assert.Equal("public.Order Items", copy.Display);
        Assert.Equal("users", DumpSql.Target(S("INSERT INTO Users VALUES (1)"), Engine.PostgreSQL)!.Table);
    }

    [Fact]
    public void Sqlite_insert_or_and_brackets()
    {
        Assert.Equal("my t", DumpSql.Target(S("INSERT OR REPLACE INTO [my t] VALUES (1)"), Engine.SQLite)!.Table);
        Assert.Equal("x", DumpSql.Target(S("INSERT OR IGNORE INTO \"x\" VALUES (1)"), Engine.SQLite)!.Table);
    }

    [Theory]
    [InlineData("CREATE TABLE t (a int)")]
    [InlineData("SELECT * FROM t")]
    [InlineData("COPY t TO '/tmp/x'")]
    [InlineData("DELETE FROM t")]
    public void Other_statements_have_no_target(string sql) => Assert.Null(DumpSql.Target(S(sql), Engine.PostgreSQL));

    [Fact]
    public void Retarget_replaces_only_the_table_name()
    {
        var s = S("INSERT INTO `old`.`src` (`a`) VALUES ('src')");
        var t = DumpSql.Target(s, Engine.MySQL)!;
        Assert.Equal("INSERT INTO `db`.`dst` (`a`) VALUES ('src')", DumpSql.Retarget(s, t, "`db`.`dst`"));
    }

    [Fact]
    public void Use_and_connect_are_recognised()
    {
        Assert.True(DumpSql.IsUse(S("USE `shop`")));
        Assert.True(DumpSql.IsUse(S("use\nshop")));
        Assert.False(DumpSql.IsUse(S("USER_DEFINED()")));
        Assert.True(DumpSql.IsConnect(S("\\connect shop", SqlStatementKind.Meta)));
        Assert.True(DumpSql.IsConnect(S("\\c shop", SqlStatementKind.Meta)));
        Assert.False(DumpSql.IsConnect(S("\\restrict key", SqlStatementKind.Meta)));
    }

    [Fact]
    public async Task Scan_lists_tables_with_data_in_order()
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        try
        {
            File.WriteAllText(file, string.Join("\n",
                "CREATE TABLE b (x int);",
                "INSERT INTO b VALUES (1);",
                "INSERT INTO a VALUES (1);",
                "INSERT INTO B VALUES (2),(3);",
                "COPY a FROM stdin;",
                "1",
                "2",
                "\\.",
                ""), new UTF8Encoding(false));
            var progress = new List<double>();
            var mysql = await DumpSql.Scan(file, Engine.MySQL, progress.Add, default);
            Assert.Equal([("b", 2L, 0L), ("a", 1L, 0L)], mysql.Select(t => (t.Table, t.Statements, t.Rows)));
            Assert.Equal(1.0, progress[^1]);
            var pg = await DumpSql.Scan(file, Engine.PostgreSQL, null, default);
            Assert.Equal([("b", 2L, 0L), ("a", 2L, 2L)], pg.Select(t => (t.Table, t.Statements, t.Rows)));
        }
        finally { File.Delete(file); }
    }
}
