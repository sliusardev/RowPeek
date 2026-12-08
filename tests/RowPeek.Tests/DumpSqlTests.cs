using System.Text;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpSqlTests
{
    private static Engine E(string name) => name switch { "mysql" => Engine.MySQL, "postgresql" => Engine.PostgreSQL, _ => Engine.SQLite };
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

    [Theory]
    [InlineData("SET time_zone = '+00:00'", "mysql", true)]
    [InlineData("/*!40103 SET TIME_ZONE='+00:00' */", "mysql", true)]
    [InlineData("/*!40101 SET NAMES utf8mb4 */", "mysql", true)]
    [InlineData("/*!40014 SET @OLD_FOREIGN_KEY_CHECKS=@@FOREIGN_KEY_CHECKS, FOREIGN_KEY_CHECKS=0 */", "mysql", false)]
    [InlineData("SET FOREIGN_KEY_CHECKS=0", "mysql", false)]
    [InlineData("USE `shop`", "mysql", false)]
    [InlineData("SETTINGS()", "mysql", false)]
    [InlineData("INSERT INTO t VALUES ('SET x')", "mysql", false)]
    [InlineData("/*!40101 SELECT 1 */", "mysql", false)]
    [InlineData("SET client_encoding = 'UTF8'", "postgresql", true)]
    [InlineData("set standard_conforming_strings = on", "postgresql", true)]
    [InlineData("SET session_replication_role = replica", "postgresql", false)]
    [InlineData("/*!40103 SET TIME_ZONE='+00:00' */", "postgresql", false)]
    [InlineData("SET x = 1", "sqlite", false)]
    public void Session_sets_are_recognised(string sql, string engine, bool expected) =>
        Assert.Equal(expected, DumpSql.IsSessionSet(S(sql), E(engine)));

    [Theory]
    [InlineData("SET search_path = public, pg_catalog", true)]
    [InlineData("set SESSION search_path TO x", true)]
    [InlineData("SELECT pg_catalog.set_config('search_path', '', false)", true)]
    [InlineData("SELECT set_config( 'search_path' , 'a', false)", true)]
    [InlineData("SET client_encoding = 'UTF8'", false)]
    [InlineData("INSERT INTO t VALUES ('SET search_path')", false)]
    public void Search_path_changes_are_recognised(string sql, bool expected)
    {
        Assert.Equal(expected, DumpSql.SetsSearchPath(S(sql), Engine.PostgreSQL));
        Assert.False(DumpSql.SetsSearchPath(S(sql), Engine.MySQL));
    }

    [Theory]
    [InlineData("/*!40101 SET NAMES utf8mb4 */", "mysql", "utf8mb4", true)]
    [InlineData("SET NAMES 'utf8'", "mysql", "utf8", true)]
    [InlineData("SET CHARACTER SET utf8mb3", "mysql", "utf8mb3", true)]
    [InlineData("/*!40101 SET NAMES latin1 */", "mysql", "latin1", false)]
    [InlineData("SET NAMES cp1251 COLLATE cp1251_general_ci", "mysql", "cp1251", false)]
    [InlineData("SET CHARACTER SET koi8u", "mysql", "koi8u", false)]
    [InlineData("/*!40101 SET CHARACTER_SET_CLIENT=@OLD_CHARACTER_SET_CLIENT */", "mysql", null, true)]
    [InlineData("SET NAMES DEFAULT", "mysql", null, true)]
    [InlineData("SET client_encoding = 'UTF8'", "postgresql", "UTF8", true)]
    [InlineData("SET client_encoding TO 'utf-8'", "postgresql", "utf-8", true)]
    [InlineData("SET client_encoding = 'WIN1251'", "postgresql", "WIN1251", false)]
    [InlineData("SET client_encoding = LATIN1", "postgresql", "LATIN1", false)]
    [InlineData("SET NAMES latin1", "postgresql", null, true)]
    public void Declared_encodings_are_found(string sql, string engine, string? encoding, bool utf8)
    {
        Assert.Equal(encoding, DumpSql.DeclaredEncoding(S(sql), E(engine)));
        if (encoding != null) Assert.Equal(utf8, DumpSql.IsUtf8(encoding, E(engine)));
    }

    [Fact]
    public async Task Scan_reports_progress_inside_a_long_copy()
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        try
        {
            var sql = new StringBuilder("COPY a FROM stdin;\n");
            for (int i = 0; i < 20_000; i++) sql.Append(i).Append('\n');
            sql.Append("\\.\n");
            File.WriteAllText(file, sql.ToString(), new UTF8Encoding(false));
            var progress = new List<double>();
            var pg = await DumpSql.Scan(file, Engine.PostgreSQL, progress.Add, default);
            Assert.Equal(20_000L, pg.Single().Rows);
            Assert.True(progress.Count >= 5, $"{progress.Count} progress reports");
        }
        finally { File.Delete(file); }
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

    [Fact]
    public void Switched_schemas_come_from_use_and_search_path()
    {
        Assert.Equal(["shop"], DumpSql.SwitchedSchemas(S("USE `shop`"), Engine.MySQL));
        Assert.Equal(["Shop"], DumpSql.SwitchedSchemas(S("USE Shop"), Engine.MySQL));
        Assert.Equal(["app", "Odd One", "public"], DumpSql.SwitchedSchemas(S("SET search_path TO App, \"Odd One\", public"), Engine.PostgreSQL));
        Assert.Equal(["app"], DumpSql.SwitchedSchemas(S("SET search_path = 'app'"), Engine.PostgreSQL));
        Assert.Equal(["app", "public"], DumpSql.SwitchedSchemas(S("SELECT pg_catalog.set_config('search_path', 'app, public', false)"), Engine.PostgreSQL));
        Assert.Empty(DumpSql.SwitchedSchemas(S("SELECT pg_catalog.set_config('search_path', '', false)"), Engine.PostgreSQL));
        Assert.Empty(DumpSql.SwitchedSchemas(S("INSERT INTO t VALUES (1)"), Engine.MySQL));
    }
}
