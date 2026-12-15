using Microsoft.Data.Sqlite;
using Xunit;

namespace RowPeek.Tests;

public class FilterBuilderTests
{
    [Theory, InlineData("SQLite"), InlineData("MySQL"), InlineData("PostgreSQL")]
    public void Every_operator_emits_a_predicate_the_table_parser_accepts(string engine)
    {
        using var db = new Sqlite();
        var profile = db.Profile with { Engine = Enum.Parse<Engine>(engine) };
        foreach (string op in FilterBuilder.Operators(typeof(string)))
        {
            var c = new FilterCondition(false, "first name", op, "O'Brien, ok", "z");
            string sql = FilterBuilder.Where([c], _ => typeof(string));
            Assert.NotEmpty(sql);
            using var command = new SqliteCommand();
            Assert.NotEmpty(TableSql.Predicate(command, profile, sql, ["first name"]));
        }
    }

    [Theory, InlineData(@"a\b"), InlineData("50%"), InlineData("x_y"), InlineData("hey!")]
    public void Contains_matches_wildcards_and_backslashes_literally(string needle)
    {
        using var db = new Sqlite();
        db.Exec(@"CREATE TABLE words(w TEXT); INSERT INTO words VALUES ('a\b'),('ab'),('a\\b'),('50%'),('500'),('x_y'),('xzy'),('hey!'),('hey')");
        using var cmd = db.Db.CreateCommand();
        string where = FilterBuilder.Where([new(false, "w", "contains", needle, "")], _ => typeof(string));
        cmd.CommandText = "SELECT group_concat(w, '|') FROM words WHERE " + TableSql.Predicate(cmd, db.Profile, where, ["w"]);
        Assert.Equal(needle, cmd.ExecuteScalar());
    }

    [Fact]
    public void Postgres_json_xml_and_enums_get_only_operators_that_work_on_them()
    {
        string[] Ops(string sqlType, Engine engine = Engine.PostgreSQL) =>
            FilterBuilder.Operators(FilterBuilder.FilterType(engine, typeof(string), sqlType));
        Assert.Equal(["IS NULL", "IS NOT NULL"], Ops("json"));
        Assert.Equal(["IS NULL", "IS NOT NULL"], Ops("xml"));
        Assert.DoesNotContain("contains", Ops("jsonb"));
        Assert.Contains("=", Ops("jsonb"));
        Assert.DoesNotContain("<", Ops("jsonb"));
        Assert.DoesNotContain("LIKE", Ops("mood"));
        Assert.Contains("<", Ops("public.mood"));
        foreach (string text in new[] { "text", "character varying", "character", "citext", "name" })
            Assert.Contains("contains", Ops(text));
        Assert.Contains("contains", Ops("json", Engine.MySQL));
        Assert.Equal(typeof(int), FilterBuilder.FilterType(Engine.PostgreSQL, typeof(int), "integer"));
    }

    [Fact]
    public void Numeric_and_boolean_filters_validate_input_and_skip_empty_rows()
    {
        var conditions = new FilterCondition[] {
            new(false, "n", "=", "", ""), new(true, "n", "BETWEEN", "1,2", "5"),
            new(true, "ok", "=", "TRUE", "") };
        Assert.Equal("n BETWEEN 1.2 AND 5 OR ok = TRUE", FilterBuilder.Where(conditions, c => c == "n" ? typeof(double) : typeof(bool)));
        Assert.Throws<FormatException>(() => FilterBuilder.Where([new(false,"n","=","nan","")], _ => typeof(double)));
        Assert.DoesNotContain("contains", FilterBuilder.Operators(typeof(int)));
    }
}
