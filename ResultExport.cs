using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RowPeek;

internal enum ExportFormat { Csv, Json, Insert }

internal sealed record CsvOptions(char Delimiter = ',', bool Header = true, string NullText = "", bool QuoteAll = false);

internal sealed record ExportSettings(ExportFormat Format, CsvOptions Csv, bool JsonLines = false, int RowsPerInsert = 1, string? InsertTable = null)
{
    public static ExportSettings Of(ExportFormat format) => new(format, new CsvOptions());
}

/// Writes a console result as CSV, JSON or SQL INSERT, and copied rows as TSV or Markdown.
internal static partial class ResultExport
{
    [GeneratedRegex(@"\A-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?\z")]
    internal static partial Regex PlainNumber();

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

    public static string Write(ExportFormat f, ResultSet set, Profile profile, string sql)
    {
        var text = new StringWriter();
        var settings = ExportSettings.Of(f) with { InsertTable = f == ExportFormat.Insert ? TargetTable(sql, profile) : null };
        // A StringWriter never waits, so every step has finished when this returns.
        Write(settings, set, profile, text).GetAwaiter().GetResult();
        return text.ToString();
    }

    /// The rows of a result set already in memory, written as the settings ask.
    public static async Task Write(ExportSettings settings, ResultSet set, Profile profile, TextWriter output, CancellationToken token = default)
    {
        await using var writer = new ResultWriter(output, settings, profile);
        await writer.Begin(set.Names, set.Numeric, set.Formats);
        foreach (var row in set.Values)
        {
            token.ThrowIfCancellationRequested();
            await writer.Row(row);
        }
        await writer.End();
    }

    internal static string CsvCell(string? v, CsvOptions options)
    {
        if (v == null)
        {
            if (options.NullText.Length == 0) return ""; // NULL stays distinguishable from "" under QuoteAll
            v = options.NullText;
        }
        return options.QuoteAll || v.IndexOfAny([options.Delimiter, '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    internal static string CsvLine(IEnumerable<string?> cells, CsvOptions options) =>
        string.Join(options.Delimiter, cells.Select(c => CsvCell(c, options))) + "\r\n";

    public static string Csv(IEnumerable<string> names, IEnumerable<string?[]> rows)
    {
        var options = new CsvOptions();
        var text = new StringBuilder();
        text.Append(CsvLine(names, options));
        foreach (var row in rows) text.Append(CsvLine(row, options));
        return text.ToString();
    }

    /// A number as JSON and SQL write it; NaN, infinities and anything else that is not a plain number give null.
    internal static string? Number(object v)
    {
        string text = v switch
        {
            double d => double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "",
            float f => float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : "",
            _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
        };
        return PlainNumber().IsMatch(text) ? text : null;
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

/// Writes rows one by one as CSV, JSON (an array or lines) or INSERTs, so a file of any size needs no more memory than
/// a row. Values are the raw cells ResultGrid.Read and TableSql.ReadCell give; NULL is null.
internal sealed class ResultWriter(TextWriter output, ExportSettings settings, Profile profile) : IAsyncDisposable
{
    private static readonly JsonWriterOptions ArrayStyle = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonWriterOptions LineStyle = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const int JsonChunk = 1 << 15;

    private string[] names = [];
    private bool[] numeric = [];
    private Func<object, string>[] formats = [];
    private readonly ArrayBufferWriter<byte> buffer = new();
    private Utf8JsonWriter? json;
    private InsertBatch? batch;
    private string head = "";

    public long Rows { get; private set; }

    public async Task Begin(string[] names, bool[] numeric, Func<object, string>[] formats)
    {
        (this.names, this.numeric, this.formats) = (names, numeric, formats);
        switch (settings.Format)
        {
            case ExportFormat.Csv when settings.Csv.Header:
                await output.WriteAsync(ResultExport.CsvLine(names, settings.Csv));
                break;
            case ExportFormat.Json:
                json = new Utf8JsonWriter(buffer, settings.JsonLines ? LineStyle : ArrayStyle);
                if (!settings.JsonLines) json.WriteStartArray();
                break;
            case ExportFormat.Insert:
                head = $"INSERT INTO {settings.InsertTable ?? profile.Quote("query_result")} ({string.Join(", ", names.Select(profile.Quote))}) VALUES";
                if (settings.RowsPerInsert > 1) batch = new InsertBatch(head, "", settings.RowsPerInsert);
                break;
        }
    }

    /// A value as text in a file: NULL stays null, binary is hex with 0x.
    private string? Text(int i, object? v) => v switch { null => null, byte[] b => "0x" + Convert.ToHexString(b), _ => formats[i](v) };

    public async Task Row(object?[] row)
    {
        Rows++;
        switch (settings.Format)
        {
            case ExportFormat.Csv:
                await output.WriteAsync(ResultExport.CsvLine(row.Select((v, i) => Text(i, v)), settings.Csv));
                break;
            case ExportFormat.Json when settings.JsonLines:
                json!.Reset();
                JsonObject(row);
                json.Flush();
                await output.WriteAsync(Drain() + "\n");
                break;
            case ExportFormat.Json:
                JsonObject(row);
                json!.Flush();
                if (buffer.WrittenCount >= JsonChunk) await output.WriteAsync(Drain());
                break;
            default:
                var values = row.Select((v, i) => numeric[i] && v is string s && ResultExport.PlainNumber().IsMatch(s)
                    ? s : SqlLiteral.Format(profile.Engine, v)).ToList();
                if (batch == null) await output.WriteAsync($"{head} ({string.Join(", ", values)});{Environment.NewLine}");
                else if (batch.Add(values) is { } sql) await output.WriteAsync(sql);
                break;
        }
    }

    private void JsonObject(object?[] row)
    {
        json!.WriteStartObject();
        for (int i = 0; i < names.Length; i++)
        {
            json.WritePropertyName(names[i]);
            if (row[i] is null) json.WriteNullValue();
            else if (row[i] is bool b) json.WriteBooleanValue(b);
            else if (numeric[i] && ResultExport.Number(row[i]!) is { } n) json.WriteRawValue(n);
            else json.WriteStringValue(Text(i, row[i]));
        }
        json.WriteEndObject();
    }

    /// The JSON written so far; every flush ends on a token, so it is whole UTF-8.
    private string Drain()
    {
        string text = Encoding.UTF8.GetString(buffer.WrittenSpan);
        buffer.Clear();
        return text;
    }

    public async Task End()
    {
        switch (settings.Format)
        {
            case ExportFormat.Json when !settings.JsonLines:
                json!.WriteEndArray();
                json.Flush();
                await output.WriteAsync(Drain() + Environment.NewLine);
                break;
            case ExportFormat.Insert when batch?.Flush() is { } sql:
                await output.WriteAsync(sql);
                break;
        }
        await output.FlushAsync();
    }

    public ValueTask DisposeAsync() => json?.DisposeAsync() ?? ValueTask.CompletedTask;
}
