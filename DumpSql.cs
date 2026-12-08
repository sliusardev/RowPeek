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

    /// The databases a statement switches to: MySQL USE, or the schemas of a PostgreSQL search_path; empty for other statements.
    public static IReadOnlyList<string> SwitchedSchemas(SqlStatement s, Engine engine)
    {
        if (engine == Engine.MySQL && IsUse(s))
        {
            int i = 3;
            while (i < s.Text.Length && char.IsWhiteSpace(s.Text[i])) i++;
            return Identifier(s.Text, ref i, engine) is { } db ? [db] : [];
        }
        if (!SetsSearchPath(s, engine)) return [];
        var list = PathList().Match(s.Text);
        if (!list.Success) return [];
        string items = list.Groups[1].Success ? list.Groups[1].Value.Replace("''", "'") : list.Groups[2].Value;
        var names = new List<string>();
        foreach (var part in items.Split(','))
        {
            string item = part.Trim().Trim('\'');
            int i = 0;
            if (item.Length > 0 && Identifier(item, ref i, engine) is { } name) names.Add(name);
        }
        return names;
    }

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

    [GeneratedRegex(@"^(?:/\*!\d*\s*)?SET\s", RegexOptions.IgnoreCase)]
    private static partial Regex SessionSet();
    [GeneratedRegex(@"FOREIGN_KEY_CHECKS|session_replication_role", RegexOptions.IgnoreCase)]
    private static partial Regex KeyChecks();
    [GeneratedRegex(@"^SET\s+(?:SESSION\s+|LOCAL\s+)?search_path\b|\bset_config\s*\(\s*'search_path'", RegexOptions.IgnoreCase)]
    private static partial Regex SearchPath();
    // The list itself: the second argument of set_config, or everything after TO / = in SET.
    [GeneratedRegex(@"set_config\s*\(\s*'search_path'\s*,\s*'((?:''|[^'])*)'|search_path\s*(?:=|\bTO\b)\s*(.*?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PathList();
    [GeneratedRegex(@"^(?:/\*!\d*\s*)?SET\s+(?:NAMES|CHARACTER\s+SET|CHARSET)\s+['""`]?([A-Za-z0-9_]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MySqlNames();
    [GeneratedRegex(@"^SET\s+(?:SESSION\s+)?client_encoding\s*(?:=|\bTO\b)\s*'?([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex PgClientEncoding();

    /// A session SET of the dump (plain or a MySQL executable comment), except the foreign key switches the importer manages.
    public static bool IsSessionSet(SqlStatement s, Engine engine)
    {
        if (s.Kind != SqlStatementKind.Sql || engine == Engine.SQLite) return false;
        if (s.Text.StartsWith("/*", StringComparison.Ordinal) && (engine != Engine.MySQL || !s.Text.EndsWith("*/", StringComparison.Ordinal)))
            return false;
        return SessionSet().IsMatch(s.Text) && !KeyChecks().IsMatch(s.Text);
    }

    /// PostgreSQL: the statement changes search_path (SET search_path, or set_config('search_path', …) as pg_dump does).
    public static bool SetsSearchPath(SqlStatement s, Engine engine) =>
        engine == Engine.PostgreSQL && s.Kind == SqlStatementKind.Sql && SearchPath().IsMatch(s.Text);

    /// The client encoding a statement declares (SET NAMES / CHARACTER SET, SET client_encoding), or null.
    public static string? DeclaredEncoding(SqlStatement s, Engine engine)
    {
        if (s.Kind != SqlStatementKind.Sql) return null;
        var m = engine switch
        {
            Engine.MySQL => MySqlNames().Match(s.Text),
            Engine.PostgreSQL => PgClientEncoding().Match(s.Text),
            _ => null
        };
        if (m is not { Success: true }) return null;
        string name = m.Groups[1].Value;
        return name.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase) ? null : name;
    }

    public static bool IsUtf8(string encoding, Engine engine) => engine == Engine.MySQL
        ? encoding.StartsWith("utf8", StringComparison.OrdinalIgnoreCase)
        : encoding.ToUpperInvariant() is "UTF8" or "UTF-8" or "UNICODE";

    public static string Retarget(SqlStatement s, DumpTarget t, string qualifiedName) =>
        string.Concat(s.Text.AsSpan(0, t.Start), qualifiedName, s.Text.AsSpan(t.Start + t.Length));

    internal static string? Identifier(string text, ref int i, Engine engine)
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
                while (await reader.NextCopyLineAsync(token) != null)
                    if (++rows % 4096 == 0)
                    {
                        token.ThrowIfCancellationRequested();
                        progress?.Invoke(Math.Min(1, (double)raw.Count / total));
                    }
            if (!stats.TryGetValue(t.Display, out var v)) order.Add(t.Display);
            stats[t.Display] = (v.Statements + 1, v.Rows + rows);
        }
        progress?.Invoke(1);
        return order.Select(k => new DumpTableStats(k, stats[k].Statements, stats[k].Rows)).ToList();
    }
}
