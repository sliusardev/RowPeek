using System.Globalization;
using MySqlConnector;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class SqlLiteralTests
{
    private static readonly Profile My = new(Guid.NewGuid(), "m", Engine.MySQL, "h", 3306, "u", "d", false);
    private static readonly Profile Pg = My with { Engine = Engine.PostgreSQL };
    private static readonly Profile Lite = My with { Engine = Engine.SQLite };

    [Fact]
    public void Numbers_are_culture_invariant()
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("uk-UA");
        try
        {
            Assert.Equal("NULL", SqlLiteral.Format(Engine.MySQL, DBNull.Value));
            Assert.Equal("NULL", SqlLiteral.Format(Engine.SQLite, null));
            Assert.Equal("-42", SqlLiteral.Format(Engine.MySQL, -42L));
            Assert.Equal("18446744073709551615", SqlLiteral.Format(Engine.MySQL, ulong.MaxValue));
            Assert.Equal("1234.5", SqlLiteral.Format(Engine.MySQL, 1234.5m));
            Assert.Equal("0.1", SqlLiteral.Format(Engine.SQLite, 0.1));
            Assert.Equal("1.5", SqlLiteral.Format(Engine.MySQL, 1.5f));
            Assert.Equal("NULL", SqlLiteral.Format(Engine.MySQL, double.NaN));
            Assert.Equal("'NaN'", SqlLiteral.Format(Engine.PostgreSQL, double.NaN));
            Assert.Equal("'-Infinity'", SqlLiteral.Format(Engine.PostgreSQL, double.NegativeInfinity));
            Assert.Equal("1", SqlLiteral.Format(Engine.MySQL, true));
            Assert.Equal("FALSE", SqlLiteral.Format(Engine.PostgreSQL, false));
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void Strings_are_escaped_per_engine()
    {
        Assert.Equal("'it\\'s \\\\ \\n\\r\\0\\Z ok'", SqlLiteral.Format(Engine.MySQL, "it's \\ \n\r\0\x1a ok"));
        Assert.Equal("'it''s \\ x'", SqlLiteral.Format(Engine.PostgreSQL, "it's \\ x"));
        Assert.Equal("'Привіт 👋 ''q'''", SqlLiteral.Format(Engine.SQLite, "Привіт 👋 'q'"));
    }

    [Fact]
    public void Binary_values_are_hex()
    {
        byte[] bytes = [0, 1, 255];
        Assert.Equal("0x0001FF", SqlLiteral.Format(Engine.MySQL, bytes));
        Assert.Equal("''", SqlLiteral.Format(Engine.MySQL, Array.Empty<byte>()));
        Assert.Equal("'\\x0001FF'::bytea", SqlLiteral.Format(Engine.PostgreSQL, bytes));
        Assert.Equal("X'0001FF'", SqlLiteral.Format(Engine.SQLite, bytes));
    }

    [Fact]
    public void Dates_and_times_use_iso_text()
    {
        var at = new DateTime(2024, 1, 2, 3, 4, 5);
        Assert.Equal("'2024-01-02 03:04:05'", SqlLiteral.Format(Engine.MySQL, at));
        Assert.Equal("'2024-01-02 03:04:05.123456'", SqlLiteral.Format(Engine.MySQL, at.AddTicks(1_234_560)));
        Assert.Equal("'2024-01-02 03:04:05.5'", SqlLiteral.Format(Engine.SQLite, at.AddMilliseconds(500)));
        Assert.Equal("'2024-01-02 03:04:05+02:00'", SqlLiteral.Format(Engine.PostgreSQL, new DateTimeOffset(at, TimeSpan.FromHours(2))));
        Assert.Equal("'2024-01-02'", SqlLiteral.Format(Engine.MySQL, new DateOnly(2024, 1, 2)));
        Assert.Equal("'-26:30:00'", SqlLiteral.Format(Engine.MySQL, TimeSpan.FromHours(-26.5)));
        Assert.Equal("'838:59:59'", SqlLiteral.Format(Engine.MySQL, new TimeSpan(838, 59, 59)));
        Assert.Equal("'0000-00-00 00:00:00'", SqlLiteral.Format(Engine.MySQL, new MySqlDateTime(0, 0, 0, 0, 0, 0, 0)));
        Assert.Equal("'2024-01-02 03:04:05'", SqlLiteral.Format(Engine.MySQL, new MySqlDateTime(at)));
    }

    [Fact]
    public void Invalid_mysql_dates_keep_microseconds()
    {
        Assert.Equal("'2024-00-15 10:00:00.123456'", SqlLiteral.Format(Engine.MySQL, new MySqlDateTime(2024, 0, 15, 10, 0, 0, 123456)));
        Assert.Equal("'2024-00-15 10:00:00.5'", SqlLiteral.Format(Engine.MySQL, new MySqlDateTime(2024, 0, 15, 10, 0, 0, 500000)));
    }

    [Fact]
    public void Sqlite_reals_keep_infinity_and_their_storage_class()
    {
        Assert.Equal("9e999", SqlLiteral.Format(Engine.SQLite, double.PositiveInfinity));
        Assert.Equal("-9e999", SqlLiteral.Format(Engine.SQLite, double.NegativeInfinity));
        Assert.Equal("NULL", SqlLiteral.Format(Engine.SQLite, double.NaN));
        Assert.Equal("2.0", SqlLiteral.Format(Engine.SQLite, 2.0));
        Assert.Equal("-3.0", SqlLiteral.Format(Engine.SQLite, -3.0));
        Assert.Equal("1E+300", SqlLiteral.Format(Engine.SQLite, 1e300));
        Assert.Equal("2", SqlLiteral.Format(Engine.MySQL, 2.0));
    }

    [Fact]
    public void Postgres_text_values_keep_numbers_bare()
    {
        Assert.Equal("NULL", SqlLiteral.Postgres(null, true));
        Assert.Equal("42", SqlLiteral.Postgres("42", true));
        Assert.Equal("-1.5e-3", SqlLiteral.Postgres("-1.5e-3", true));
        Assert.Equal("'NaN'", SqlLiteral.Postgres("NaN", true));
        Assert.Equal("'42'", SqlLiteral.Postgres("42", false));
        Assert.Equal("'{1,2}'", SqlLiteral.Postgres("{1,2}", false));
        Assert.Equal("'it''s'", SqlLiteral.Postgres("it's", false));
    }

    [Fact]
    public void Insert_heads_follow_the_engine_and_style()
    {
        Assert.Equal("INSERT IGNORE INTO `t` (`a`, `b c`) VALUES", InsertBatch.Head(My, "`t`", ["a", "b c"], InsertStyle.IgnoreDuplicates, false));
        Assert.Equal("INSERT OR IGNORE INTO \"t\" (\"a\") VALUES", InsertBatch.Head(Lite, "\"t\"", ["a"], InsertStyle.IgnoreDuplicates, false));
        Assert.Equal("INSERT INTO \"t\" (\"id\") OVERRIDING SYSTEM VALUE VALUES", InsertBatch.Head(Pg, "\"t\"", ["id"], InsertStyle.Plain, true));
        Assert.Equal(" ON CONFLICT DO NOTHING", InsertBatch.Tail(Pg, InsertStyle.IgnoreDuplicates));
        Assert.Equal("", InsertBatch.Tail(My, InsertStyle.IgnoreDuplicates));
    }

    [Fact]
    public void Batches_split_by_rows_and_size()
    {
        var batch = new InsertBatch("H", " T", maxRows: 2);
        Assert.Null(batch.Add(["1", "'a'"]));
        Assert.Equal("H\n(1, 'a'),\n(2, 'b') T;\n", batch.Add(["2", "'b'"]));
        Assert.Null(batch.Add(["3", "NULL"]));
        Assert.Equal("H\n(3, NULL) T;\n", batch.Flush());
        Assert.Null(batch.Flush());

        var small = new InsertBatch("H", "", maxRows: 1000, maxChars: 10);
        Assert.Equal("H\n('aaaaaaaaaaaa');\n", small.Add(["'aaaaaaaaaaaa'"]));
    }
}
