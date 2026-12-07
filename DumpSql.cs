using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

/// The table an INSERT/COPY statement writes into; Start/Length locate the name inside the statement text.
internal sealed record DumpTarget(string? Schema, string Table, int Start, int Length)
{
    public string Display => Schema == null ? Table : $"{Schema}.{Table}";
}

/// A table that has data in a dump: statements writing into it and, for COPY, data rows.
internal sealed record DumpTableStats(string Table, long Statements, long Rows);

internal static partial class DumpSql
{
    [GeneratedRegex(@"^USE\s", RegexOptions.IgnoreCase)]
    private static partial Regex Use();
    [GeneratedRegex(@"^\\c(?:onnect)?(?:\s|$)")]
    private static partial Regex Connect();
    [GeneratedRegex(@"^(?:(?:INSERT|REPLACE)(?:\s+(?:LOW_PRIORITY|DELAYED|HIGH_PRIORITY|IGNORE|OR\s+(?:ROLLBACK|ABORT|REPLACE|FAIL|IGNORE)))*\s+(?:INTO\s+)?|COPY\s+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex Head();

    public static bool IsUse(SqlStatement s) => s.Kind == SqlStatementKind.Sql && Use().IsMatch(s.Text);

    public static bool IsConnect(SqlStatement s) => s.Kind == SqlStatementKind.Meta && Connect().IsMatch(s.Text);

    public static DumpTarget? Target(SqlStatement s, Engine engine)
    {
        if (s.Kind == SqlStatementKind.Meta) return null;
        bool copy = s.Text.StartsWith("COPY", StringComparison.OrdinalIgnoreCase);
        if (copy && s.Kind != SqlStatementKind.Copy) return null; // COPY … TO, or FROM a server file: no data in the dump
        var head = Head().Match(s.Text);
        if (!head.Success) return null;
        int i = head.Length, start = i;
        if (Identifier(s.Text, ref i, engine) is not { } first) return null;
        string? schema = null;
        string table = first;
        if (i < s.Text.Length && s.Text[i] == '.')
        {
            i++;
            if (Identifier(s.Text, ref i, engine) is not { } second) return null;
            schema = first;
            table = second;
        }
        return new DumpTarget(schema, table, start, i - start);
    }

    public static string Retarget(SqlStatement s, DumpTarget t, string qualifiedName) =>
        string.Concat(s.Text.AsSpan(0, t.Start), qualifiedName, s.Text.AsSpan(t.Start + t.Length));

    private static string? Identifier(string text, ref int i, Engine engine)
    {
        if (i >= text.Length) return null;
        char close = text[i] switch { '`' => '`', '"' => '"', '[' => ']', _ => '\0' };
        if (close != '\0')
        {
            var sb = new StringBuilder();
            for (int j = i + 1; j < text.Length; j++)
            {
                if (text[j] != close) { sb.Append(text[j]); continue; }
                if (close != ']' && j + 1 < text.Length && text[j + 1] == close) { sb.Append(close); j++; continue; }
                i = j + 1;
                return sb.ToString();
            }
            return null;
        }
        int k = i;
        while (k < text.Length && (char.IsLetterOrDigit(text[k]) || text[k] is '_' or '$')) k++;
        if (k == i) return null;
        string word = text[i..k];
        i = k;
        return engine == Engine.PostgreSQL ? word.ToLowerInvariant() : word;
    }

    public static async Task<List<DumpTableStats>> Scan(string path, Engine engine, Action<double>? progress, CancellationToken token)
    {
        long total = Math.Max(1, new FileInfo(path).Length);
        using var stream = SqlScriptReader.OpenFile(path, out var raw);
        using var reader = new SqlScriptReader(stream, engine);
        var stats = new Dictionary<string, (long Statements, long Rows)>(SchemaOps.SchemaComparer(engine));
        var order = new List<string>();
        long seen = 0;
        while (await reader.NextAsync(token) is { } s)
        {
            token.ThrowIfCancellationRequested();
            if (++seen % 256 == 0) progress?.Invoke(Math.Min(1, (double)raw.Count / total));
            if (Target(s, engine) is not { } t) continue;
            long rows = 0;
            if (s.Kind == SqlStatementKind.Copy)
                while (await reader.NextCopyLineAsync(token) != null) rows++;
            if (!stats.TryGetValue(t.Display, out var v)) order.Add(t.Display);
            stats[t.Display] = (v.Statements + 1, v.Rows + rows);
        }
        progress?.Invoke(1);
        return order.Select(k => new DumpTableStats(k, stats[k].Statements, stats[k].Rows)).ToList();
    }
}
