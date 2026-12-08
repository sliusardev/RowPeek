using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RowPeek;

internal enum ExportFormat { Csv, Json, Insert }

/// Writes a console result as CSV, JSON or SQL INSERT, and copied rows as TSV or Markdown.
internal static partial class ResultExport
{
    [GeneratedRegex(@"^-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?$")]
    private static partial Regex PlainNumber();

    // The first table after FROM, as the user wrote it (quoted or qualified): the INSERT target.
    [GeneratedRegex(@"\bFROM\s+((?:[A-Za-z_][\w$]*|""[^""]+""|`[^`]+`|\[[^\]]+\])(?:\.(?:[A-Za-z_][\w$]*|""[^""]+""|`[^`]+`|\[[^\]]+\]))?)",
        RegexOptions.IgnoreCase)]
    private static partial Regex FromTable();

    public static string Extension(ExportFormat f) => f switch { ExportFormat.Csv => "csv", ExportFormat.Json => "json", _ => "sql" };

    /// The table an INSERT export targets: the query's first FROM table, else "query_result".
    public static string TargetTable(string sql, Profile profile) =>
        FromTable().Match(sql) is { Success: true } m && !m.Groups[1].Value.Equals("dual", StringComparison.OrdinalIgnoreCase)
            ? m.Groups[1].Value : profile.Quote("query_result");

    /// The file name a save dialog suggests: the target table without quotes or schema.
    public static string FileName(string sql, Profile profile, ExportFormat f)
    {
        string table = TargetTable(sql, profile);
        table = table[(table.LastIndexOf('.') + 1)..].Trim('"', '`', '[', ']');
        foreach (char c in Path.GetInvalidFileNameChars()) table = table.Replace(c, '_');
        return (table.Length == 0 ? "query_result" : table) + "." + Extension(f);
    }

    public static string Write(ExportFormat f, ResultSet set, Profile profile, string sql) => f switch
    {
        ExportFormat.Csv => Csv(set.Names, set.Values.Select(r => Texts(set, r))),
        ExportFormat.Json => Json(set),
        _ => Insert(set, profile, TargetTable(sql, profile))
    };

    /// A value as text in a file: NULL stays null, binary is hex with 0x.
    private static string?[] Texts(ResultSet set, object?[] row) =>
        row.Select((v, i) => v switch { null => null, byte[] b => "0x" + Convert.ToHexString(b), _ => set.Formats[i](v) }).ToArray();

    private static string CsvCell(string? v) => v == null ? "" :
        v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;

    public static string Csv(IEnumerable<string> names, IEnumerable<string?[]> rows)
    {
        var text = new StringBuilder();
        text.Append(string.Join(",", names.Select(CsvCell))).Append("\r\n");
        foreach (var row in rows) text.Append(string.Join(",", row.Select(CsvCell))).Append("\r\n");
        return text.ToString();
    }

    private static string Json(ResultSet set)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartArray();
            foreach (var row in set.Values)
            {
                var texts = Texts(set, row);
                json.WriteStartObject();
                for (int i = 0; i < set.Names.Length; i++)
                {
                    json.WritePropertyName(set.Names[i]);
                    if (row[i] is null) json.WriteNullValue();
                    else if (row[i] is bool b) json.WriteBooleanValue(b);
                    else if (set.Numeric[i] && Number(row[i]!) is { } n) json.WriteRawValue(n);
                    else json.WriteStringValue(texts[i]);
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + Environment.NewLine;
    }

    /// A number as JSON and SQL write it; NaN, infinities and anything else that is not a plain number give null.
    private static string? Number(object v)
    {
        string text = v switch
        {
            double d => double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "",
            float f => float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : "",
            _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
        };
        return PlainNumber().IsMatch(text) ? text : null;
    }

    private static string Insert(ResultSet set, Profile profile, string table)
    {
        var text = new StringBuilder();
        string head = $"INSERT INTO {table} ({string.Join(", ", set.Names.Select(profile.Quote))}) VALUES (";
        foreach (var row in set.Values)
        {
            text.Append(head);
            for (int i = 0; i < row.Length; i++)
            {
                if (i > 0) text.Append(", ");
                // MySQL DECIMAL and PostgreSQL numeric arrive as text; a number column keeps them unquoted.
                text.Append(set.Numeric[i] && row[i] is string s && PlainNumber().IsMatch(s) ? s : SqlLiteral.Format(profile.Engine, row[i]));
            }
            text.Append(");").Append(Environment.NewLine);
        }
        return text.ToString();
    }

    /// Rows for Excel: tab-separated, NULL as an empty cell, a value with a tab, newline or quote in quotes.
    public static string Tsv(IReadOnlyList<string> names, IEnumerable<string?[]> rows, bool headers)
    {
        static string Cell(string? v) => v == null ? "" :
            v.IndexOfAny(['\t', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        var text = new StringBuilder();
        if (headers) text.Append(string.Join("\t", names.Select(Cell))).Append("\r\n");
        foreach (var row in rows) text.Append(string.Join("\t", row.Select(Cell))).Append("\r\n");
        return text.ToString();
    }

    /// A Markdown table; NULL shows as NULL, a pipe is escaped and a line break becomes <br>.
    public static string Markdown(IReadOnlyList<string> names, IEnumerable<string?[]> rows)
    {
        static string Cell(string? v) => v == null ? "NULL" :
            v.Replace("\\", "\\\\").Replace("|", "\\|").Replace("\r\n", "<br>").Replace("\n", "<br>").Replace("\r", "<br>");
        var text = new StringBuilder();
        text.Append("| ").Append(string.Join(" | ", names.Select(Cell))).Append(" |").Append(Environment.NewLine);
        text.Append('|').Append(string.Concat(names.Select(_ => " --- |"))).Append(Environment.NewLine);
        foreach (var row in rows) text.Append("| ").Append(string.Join(" | ", row.Select(Cell))).Append(" |").Append(Environment.NewLine);
        return text.ToString();
    }
}
