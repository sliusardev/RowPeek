using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace RowPeek;

internal enum InsertStyle { Plain, IgnoreDuplicates }

/// Turns values read from a database into SQL literals that the same engine reads back unchanged.
internal static partial class SqlLiteral
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    [GeneratedRegex(@"^-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?$")]
    private static partial Regex PlainNumber();

    public static string Format(Engine engine, object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => engine == Engine.PostgreSQL ? (b ? "TRUE" : "FALSE") : (b ? "1" : "0"),
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToString(value, Invariant)!,
        decimal d => d.ToString(Invariant),
        double d => Floating(engine, d, d.ToString("R", Invariant)),
        float f => Floating(engine, f, f.ToString("R", Invariant)),
        string s => Text(engine, s),
        byte[] bytes => Hex(engine, bytes),
        DateTime dt => Text(engine, DateText(dt)),
        DateTimeOffset dto => Text(engine, DateText(dto.DateTime) + dto.ToString("zzz", Invariant)),
        DateOnly d => Text(engine, d.ToString("yyyy-MM-dd", Invariant)),
        TimeOnly t => Text(engine, TimeText(t.ToTimeSpan())),
        TimeSpan t => Text(engine, TimeText(t)),
        Guid g => Text(engine, g.ToString()),
        MySqlDateTime m => Text(engine, m.IsValidDateTime ? DateText(m.GetDateTime())
            : $"{m.Year:0000}-{m.Month:00}-{m.Day:00} {m.Hour:00}:{m.Minute:00}:{m.Second:00}"
              + (m.Microsecond > 0 ? "." + m.Microsecond.ToString("000000", Invariant).TrimEnd('0') : "")),
        MySqlDecimal m => m.ToString(),
        MySqlGeometry g => Hex(engine, g.Value),
        _ => Text(engine, Convert.ToString(value, Invariant) ?? "")
    };

    private static string Floating(Engine engine, double d, string text)
    {
        if (double.IsFinite(d))
            // SQLite: 2.0 written as 2 would be stored as an integer in a column without REAL affinity.
            return engine == Engine.SQLite && text.IndexOfAny(['.', 'E', 'e']) < 0 ? text + ".0" : text;
        if (engine == Engine.SQLite && !double.IsNaN(d)) return d > 0 ? "9e999" : "-9e999"; // SQLite reads overflow as ±Inf
        if (engine != Engine.PostgreSQL) return "NULL";
        return double.IsNaN(d) ? "'NaN'" : d > 0 ? "'Infinity'" : "'-Infinity'";
    }

    public static string Text(Engine engine, string s)
    {
        if (engine != Engine.MySQL) return "'" + s.Replace("'", "''") + "'";
        var sb = new StringBuilder(s.Length + 8).Append('\'');
        foreach (char c in s)
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("\\'"); break;
                case '\0': sb.Append("\\0"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\x1a': sb.Append("\\Z"); break;
                default: sb.Append(c); break;
            }
        return sb.Append('\'').ToString();
    }

    public static string Hex(Engine engine, byte[] bytes) => engine switch
    {
        Engine.PostgreSQL => $"'\\x{Convert.ToHexString(bytes)}'::bytea",
        Engine.MySQL => bytes.Length == 0 ? "''" : "0x" + Convert.ToHexString(bytes),
        _ => $"X'{Convert.ToHexString(bytes)}'"
    };

    public static string Postgres(string? text, bool numeric) =>
        text == null ? "NULL" : numeric && PlainNumber().IsMatch(text) ? text : Text(Engine.PostgreSQL, text);

    private static string DateText(DateTime dt) =>
        dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", Invariant).TrimEnd('0').TrimEnd('.');

    private static string TimeText(TimeSpan t)
    {
        string sign = t < TimeSpan.Zero ? "-" : "";
        t = t.Duration();
        string text = $"{sign}{(long)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        long fraction = t.Ticks % TimeSpan.TicksPerSecond / 10;
        return fraction > 0 ? text + "." + fraction.ToString("000000", Invariant).TrimEnd('0') : text;
    }
}

/// Collects rows into multi-row INSERT statements of at most maxRows rows and about maxChars characters.
internal sealed class InsertBatch(string head, string tail, int maxRows = 1000, int maxChars = 1 << 20)
{
    private readonly StringBuilder sb = new();
    private int rows;

    public string? Add(IReadOnlyList<string> values)
    {
        sb.Append(rows == 0 ? head + "\n(" : ",\n(");
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(values[i]);
        }
        sb.Append(')');
        rows++;
        return rows >= maxRows || sb.Length >= maxChars ? Flush() : null;
    }

    public string? Flush()
    {
        if (rows == 0) return null;
        sb.Append(tail).Append(";\n");
        string sql = sb.ToString();
        sb.Clear();
        rows = 0;
        return sql;
    }

    public static string Head(Profile p, string table, IEnumerable<string> columns, InsertStyle style, bool overriding)
    {
        string verb = style == InsertStyle.IgnoreDuplicates
            ? p.Engine switch { Engine.MySQL => "INSERT IGNORE INTO", Engine.SQLite => "INSERT OR IGNORE INTO", _ => "INSERT INTO" }
            : "INSERT INTO";
        return $"{verb} {table} ({string.Join(", ", columns.Select(p.Quote))}){(overriding ? " OVERRIDING SYSTEM VALUE" : "")} VALUES";
    }

    public static string Tail(Profile p, InsertStyle style) =>
        style == InsertStyle.IgnoreDuplicates && p.Engine == Engine.PostgreSQL ? " ON CONFLICT DO NOTHING" : "";
}
