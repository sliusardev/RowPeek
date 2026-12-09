using Xunit;

namespace RowPeek.Tests;

public class SqlCaretTests
{
    [Theory]
    [InlineData("SQLite", "SELECT 1;| SELECT 2;", "SELECT 1;")]
    [InlineData("SQLite", "SELECT 1;  | -- note\nSELECT 2;", "SELECT 1;")]
    [InlineData("SQLite", "SELECT 1;\r\n | \r\n SELECT 2;", "SELECT 2;")]
    [InlineData("SQLite", "SELECT 1;\n-- |note\nSELECT 2;", null)]
    [InlineData("SQLite", "SELECT 1;\n  |", null)]
    [InlineData("SQLite", "-- |nothing", null)]
    [InlineData("SQLite", "SELECT 1; SELECT 2|", "SELECT 2")]
    [InlineData("SQLite", "SELECT '🌱'; SELECT [a;|b];", "SELECT [a;b];")]
    [InlineData("SQLite", "SELECT /* multi;\n|line */ 'x;y';", "SELECT /* multi;\nline */ 'x;y';")]
    [InlineData("SQLite", "CREATE TRIGGER t AFTER INSERT ON a BEGIN SELECT 1; SELECT |2; END;", "CREATE TRIGGER t AFTER INSERT ON a BEGIN SELECT 1; SELECT 2; END;")]
    [InlineData("PostgreSQL", "SELECT $q$one;|two$q$;", "SELECT $q$one;two$q$;")]
    [InlineData("PostgreSQL", "\\con|nect scratch\nSELECT 3;", "SELECT 3;")]
    [InlineData("MySQL", "DELIM|ITER ;;\nSELECT ';;';;\nDELIMITER ;", "SELECT ';;'")]
    [InlineData("MySQL", "# comment\nSELECT `semi;|colon`;;", "SELECT `semi;colon`;")]
    public void Locates_source_statement(string engine, string marked, string? expected)
    {
        int caret = marked.IndexOf('|');
        string text = marked.Remove(caret, 1);
        var range = SqlCaret.StatementAt(text, caret, Enum.Parse<Engine>(engine));
        Assert.Equal(expected, range?.Sql(text));
    }
}
