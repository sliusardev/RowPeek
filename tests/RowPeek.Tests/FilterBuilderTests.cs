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
