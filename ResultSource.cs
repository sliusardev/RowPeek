using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

internal sealed record EditableSource(TableName Table, string[] Columns, int[] Keys, bool Transactional);

internal static class ResultSource
{
    internal static async Task<(EditableSource? Source, string? Reason)> Find(DbConnection db, Profile p,
        ResultSet set, string sql, CancellationToken token)
    {
        string unknown = Lang.T("Columns come from several tables or expressions");
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sql));
            using var script = new SqlScriptReader(stream, p.Engine);
            string code = "";
            while (await script.NextAsync(token) is { } statement)
            {
                if (statement.Kind != SqlStatementKind.Sql || ConsoleGuard.Changes(statement.Text, p.Engine))
                    return (null, Lang.T("The SQL changes data, so the result cannot be read again"));
                code = ConsoleGuard.Scan(statement.Text, p.Engine).Code;
            }
            // MySQL runs the SQL inside /*! … */ (and MariaDB inside /*M! … */), which may join or nest anything:
            // "/*!80000JOIN t*/" hides the word from the checks below.
            if (p.Engine == Engine.MySQL && Regex.IsMatch(code, @"/\*M?!")) return (null, unknown);
            if (!Regex.IsMatch(code, @"^\s*SELECT\b", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(code, @"\b(JOIN|STRAIGHT_JOIN|UNION|EXCEPT|INTERSECT)\b", RegexOptions.IgnoreCase)) return (null, unknown);
            // Providers expose the base table, not which alias supplied each column.
            // Reject nested selects and comma joins, including parenthesized table lists.
            var from = Regex.Match(code, @"\bFROM\b", RegexOptions.IgnoreCase);
            if (!from.Success || from.NextMatch().Success || Regex.Count(code, @"\bSELECT\b", RegexOptions.IgnoreCase) != 1)
                return (null, unknown);
            var tail = code[(from.Index + from.Length)..];
            var end = Regex.Match(tail, @"\b(WHERE|GROUP\s+BY|HAVING|ORDER\s+BY|LIMIT|OFFSET|FETCH|WINDOW)\b", RegexOptions.IgnoreCase);
            if (tail.AsSpan(0, end.Success ? end.Index : tail.Length).Contains(',')) return (null, unknown);
            var schema = set.Schema;
            if (schema.Length == 0) return (null, unknown);
            string? Schema(DbColumn c) => p.Engine == Engine.SQLite ? c.BaseCatalogName ?? c.BaseSchemaName : c.BaseSchemaName;
            var name = schema[0].BaseTableName;
            var owner = Schema(schema[0]);
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(owner) ||
                schema.Any(c => c.IsExpression == true || c.BaseTableName != name || Schema(c) != owner ||
                    string.IsNullOrEmpty(c.BaseColumnName))) return (null, unknown);
            if (p.IsReadOnly(owner)) return (null, Lang.T("{0} is read-only", owner));
            if (p.Engine != Engine.SQLite && SchemaOps.IsProtected(p.Engine, owner))
                return (null, Lang.T("{0} is a system schema", owner));
            var table = new TableName(owner, name);
            var columns = schema.Select(c => c.BaseColumnName!).ToArray();
            if (columns.Distinct().Count() != columns.Length) return (null, unknown);
            var keys = (await TableSql.Keys(db, p, table, token)).Select(k => Array.IndexOf(columns, k)).ToArray();
            if (keys.Length == 0 || keys.Contains(-1))
                return (null, Lang.T("The primary key of {0} is not in the result", name));
            return (new(table, columns, keys, await TableSql.Transactional(db, p, table, token)), null);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return (null, unknown); }
    }
}
