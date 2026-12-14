using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

/// Keeps console SQL out of databases marked read-only in RowPeek. The server cannot enforce a mark on one database
/// (only a read-only connection is enforced there), so each statement is read here: one that may change data is
/// refused when it names a marked database, or runs where unqualified names resolve to one.
/// SQL that changes data only through a function (SELECT nextval(...), say) is not recognised.
internal static partial class ConsoleGuard
{
    /// Statements that read, or only steer the session; anything else may change data.
    private static readonly HashSet<string> Reading = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "SHOW", "DESCRIBE", "DESC", "EXPLAIN", "VALUES", "TABLE", "WITH", "USE", "SET", "RESET", "HELP",
        "BEGIN", "START", "COMMIT", "END", "ROLLBACK", "SAVEPOINT", "RELEASE", "PREPARE", "DEALLOCATE", "DISCARD",
        "FETCH", "MOVE", "CLOSE", "LISTEN", "UNLISTEN", "ATTACH", "DETACH", "PRAGMA"
    };

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex Word();
    [GeneratedRegex(@"\b(?:INSERT|UPDATE|DELETE|MERGE|REPLACE|CREATE|DROP|ALTER|TRUNCATE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Writing();
    [GeneratedRegex(@"\bINTO\s+(?!@)", RegexOptions.IgnoreCase)]
    private static partial Regex IntoTable(); // SELECT … INTO new_table / OUTFILE; INTO @variable only sets a variable
    [GeneratedRegex(@"\bANALY[SZ]E\b", RegexOptions.IgnoreCase)]
    private static partial Regex Analyze();

    /// The text with string literals and quoted names blanked, and the names written before a dot (schema.table).
    internal static (string Code, List<string> Qualifiers) Scan(string text, Engine engine)
    {
        var code = new StringBuilder(text.Length);
        var qualifiers = new List<string>();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\'')
            {
                int j = i + 1;
                while (j < text.Length)
                {
                    if (text[j] == '\\' && engine == Engine.MySQL) { j += 2; continue; }
                    if (text[j] == '\'') { if (j + 1 < text.Length && text[j + 1] == '\'') { j += 2; continue; } break; }
                    j++;
                }
                code.Append(' ', Math.Min(j + 1, text.Length) - i);
                i = j + 1;
                continue;
            }
            if (c == '$' && engine == Engine.PostgreSQL && DollarTag().Match(text, i) is { Success: true } tag && tag.Index == i)
            {
                int end = text.IndexOf(tag.Value, i + tag.Length, StringComparison.Ordinal);
                int stop = end < 0 ? text.Length : end + tag.Length;
                code.Append(' ', stop - i);
                i = stop;
                continue;
            }
            // [name] quotes a name only in SQLite; in PostgreSQL it indexes an array.
            if (c is '`' or '"' || c == '[' && engine == Engine.SQLite || char.IsLetter(c) || c == '_')
            {
                int start = i;
                if (DumpSql.Identifier(text, ref i, engine) is not { } name) { code.Append(' ', text.Length - start); break; }
                code.Append(c is '`' or '"' or '[' ? new string(' ', i - start) : text[start..i]);
                int k = i;
                while (k < text.Length && char.IsWhiteSpace(text[k])) k++;
                if (k < text.Length && text[k] == '.') qualifiers.Add(name);
                continue;
            }
            code.Append(c);
            i++;
        }
        return (code.ToString(), qualifiers);
    }

    [GeneratedRegex(@"\$[A-Za-z_]*\$")]
    private static partial Regex DollarTag();

    /// Whether a statement may change data (or structure), judged by its own words.
    internal static bool Changes(string statement, Engine engine)
    {
        string code = Scan(statement, engine).Code;
        if (Word().Match(code) is not { Success: true } first) return false;
        string verb = first.Value.ToUpperInvariant();
        if (!Reading.Contains(verb)) return true;
        return verb switch
        {
            "SELECT" => IntoTable().IsMatch(code),
            "WITH" => Writing().IsMatch(code) || IntoTable().IsMatch(code),
            "EXPLAIN" => Analyze().IsMatch(code) && Writing().IsMatch(code), // EXPLAIN ANALYZE runs the statement
            "PRAGMA" => code.Contains('='),
            _ => false
        };
    }

    /// The database unqualified names resolve to when the console has none chosen.
    internal static string? DefaultSchema(Profile p) => p.Engine switch
    {
        Engine.SQLite => "main",
        Engine.PostgreSQL => "public",
        _ => p.Database.Length > 0 ? p.Database : null
    };

    /// The first database marked read-only that the SQL would change, with the statement that would change it;
    /// null when the SQL leaves marked databases alone. <paramref name="current"/> is the console's chosen database.
    internal static async Task<(string Schema, string Statement)?> ReadOnlyTarget(Profile p, string sql, string? current, CancellationToken token)
    {
        if (p.ReadOnly || p.ReadOnlySchemas is not { Count: > 0 }) return null; // a read-only connection is enforced by the server
        current ??= DefaultSchema(p);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sql));
        using var script = new SqlScriptReader(stream, p.Engine);
        while (await script.NextAsync(token) is { } s)
        {
            if (s.Kind != SqlStatementKind.Sql) continue;
            if (DumpSql.SwitchedSchemas(s, p.Engine) is [var switched, ..]) { current = switched; continue; }
            if (!Changes(s.Text, p.Engine)) continue;
            // INSERT and REPLACE write into one table, whatever they read; other statements count every database they name.
            var touched = DumpSql.Target(s, p.Engine) is { } into ? [into.Schema ?? current] : Scan(s.Text, p.Engine).Qualifiers.Prepend(current);
            foreach (var schema in touched)
                if (schema != null && p.IsReadOnly(schema)) return (schema, s.Text);
        }
        return null;
    }
}
