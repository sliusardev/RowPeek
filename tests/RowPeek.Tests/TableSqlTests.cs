using System.Globalization;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class FilterParserTests
{
    private static readonly Profile Sqlite = new(Guid.NewGuid(), "t", Engine.SQLite, "", 0, "", ":memory:", false);
    private static readonly Profile MySql = new(Guid.NewGuid(), "t", Engine.MySQL, "h", 3306, "u", "d", false);
    private static readonly string[] Columns = ["id", "title", "Created At"];

    private static (string Sql, List<object?> Values) Parse(string input, Profile? profile = null)
    {
        using var cmd = new SqliteCommand();
        string sql = TableSql.Predicate(cmd, profile ?? Sqlite, input, Columns);
        return (sql, cmd.Parameters.Cast<SqliteParameter>().Select(p => p.Value).ToList());
    }

    [Fact]
    public void Quotes_columns_and_binds_string_literals()
    {
        var (sql, values) = Parse("id > 10 AND title = 'O''Brien'");
        Assert.Equal("\"id\" > 10 AND \"title\" = @v0", sql);
        Assert.Equal(["O'Brien"], values);
    }

    [Fact]
    public void Matches_columns_case_insensitively_and_accepts_quoted_names()
    {
        Assert.Equal("\"title\" IS NOT NULL", Parse("TITLE is not null").Sql);
        Assert.Equal("\"Created At\" < CURRENT_DATE", Parse("\"Created At\" < current_date").Sql);
        Assert.Equal("`Created At` = 1", Parse("`Created At` = 1", MySql).Sql);
    }

    [Theory]
    [InlineData("lower(title) = 'x'", "LOWER( \"title\" ) = @v0")]
    [InlineData("now ( ) > id", "NOW( ) > \"id\"")]
    [InlineData("substring(title, 1, 2) = 'ab'", "SUBSTRING( \"title\" , 1 , 2 ) = @v0")]
    public void Allows_whitelisted_functions_glued_to_parenthesis(string input, string expected) =>
        Assert.Equal(expected, Parse(input).Sql);

    [Theory]
    [InlineData("load_extension('x')")]
    [InlineData("pg_sleep(10)")]
    [InlineData("missing = 1")]
    [InlineData("id = 1; DROP TABLE x")]
    [InlineData("id = 1 -- comment")]
    public void Rejects_unknown_identifiers_and_statement_syntax(string input) =>
        Assert.Throws<FormatException>(() => Parse(input));

    [Fact]
    public void Function_name_without_parenthesis_is_a_column_lookup() =>
        Assert.Throws<FormatException>(() => Parse("lower = 1"));
}

public class FormattingTests
{
    [Fact]
    public void Formats_values_invariantly()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("uk-UA");
        try
        {
            Assert.Equal("1.5", TableSql.Format(1.5));
            Assert.Equal("true", TableSql.Format(true));
            Assert.Equal("[3 B]", TableSql.Format(new byte[3]));
            Assert.Equal("2024-02-03 04:05:06", TableSql.Format(new DateTime(2024, 2, 3, 4, 5, 6)));
            Assert.Equal("2024-02-03 04:05:06.5", TableSql.Format(new DateTime(2024, 2, 3, 4, 5, 6, 500)));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void Date_columns_drop_the_time_part()
    {
        var date = TableSql.FormatterFor("DATE");
        Assert.Equal("2024-02-03", date(new DateTime(2024, 2, 3)));
        Assert.Equal("2024-02-03 00:00:00", TableSql.FormatterFor("timestamp")(new DateTime(2024, 2, 3)));
    }

    [Fact]
    public void MySql_zero_dates_are_shown_not_thrown()
    {
        var zero = new MySqlDateTime(0, 0, 0, 0, 0, 0, 0);
        Assert.Equal("0000-00-00 00:00:00", TableSql.Format(zero));
        Assert.Equal("0000-00-00", TableSql.FormatterFor("date")(zero));
        Assert.Equal("2020-01-02", TableSql.FormatterFor("date")(new MySqlDateTime(2020, 1, 2, 0, 0, 0, 0)));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("False", false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public void Boolean_text_converts_for_bool_columns(string text, bool expected) =>
        Assert.Equal(expected, TableSql.ToParameter(text, typeof(bool)));

    [Fact]
    public void Null_and_text_parameters()
    {
        Assert.Equal(DBNull.Value, TableSql.ToParameter(null, typeof(int)));
        Assert.Equal("42", TableSql.ToParameter("42", typeof(int)));
        Assert.Equal("", TableSql.ToParameter("", typeof(string)));
    }

    [Fact]
    public void Numeric_types_are_detected()
    {
        Assert.True(TableSql.IsNumeric(typeof(long)));
        Assert.True(TableSql.IsNumeric(typeof(decimal?)));
        Assert.False(TableSql.IsNumeric(typeof(string)));
        Assert.False(TableSql.IsNumeric(null));
    }
}

public class CellModelTests
{
    [Fact]
    public void Existing_cell_tracks_dirty_state_and_reverts()
    {
        int changes = 0;
        var cell = new TableCell("a", () => changes++);
        Assert.False(cell.Dirty);
        cell.Set("b");
        Assert.True(cell.Dirty);
        cell.Undo();
        Assert.False(cell.Dirty);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Null_and_empty_string_are_different()
    {
        var cell = new TableCell("", () => { });
        Assert.Equal("", cell.Display);
        cell.Set(null);
        Assert.True(cell.Dirty && cell.IsNull);
        Assert.Equal("<null>", cell.Display);
    }

    [Fact]
    public void New_row_cell_keeps_default_until_assigned()
    {
        var cell = new TableCell(DBNull.Value, () => { }, inserted: true);
        Assert.True(cell.IsDefault);
        Assert.Equal("<default>", cell.Display);
        Assert.False(cell.Dirty);
        cell.Set(null);
        Assert.True(cell.Assigned && cell.Dirty);
        Assert.Equal("<null>", cell.Display);
        cell.ResetToDefault();
        Assert.True(cell.IsDefault && !cell.Dirty);
    }

    [Fact]
    public void Row_reports_changes_from_cells_insert_and_delete()
    {
        var row = new TableRow([new TableCell(1L, () => { })], inserted: false);
        Assert.False(row.Changed);
        row.Deleted = true;
        Assert.True(row.Changed);
        Assert.True(new TableRow([], inserted: true).Changed);
    }
}
