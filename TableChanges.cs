using System.Data.Common;
using System.Text;

namespace RowPeek;

internal enum ChangeKind { Delete, Update, Insert }
internal sealed record PlannedStatement(ChangeKind Kind, string Sql, List<object> Values)
{
    public DbCommand Command(DbConnection db)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = Sql;
        foreach (var value in Values) TableSql.Parameter(cmd, value);
        return cmd;
    }
}

internal sealed record ReviewSql(string Full, string? Shortened)
{
    public string Display => Shortened ?? Full;
}

internal sealed class TableChanges(Profile profile, TableName table, string[] columns, Type[] types,
    string[] sqlTypes, Func<object, string>[] formats, int[] keyIndices)
{
    private readonly string target = $"{profile.Quote(table.Schema)}.{profile.Quote(table.Table)}";

    private string Condition(TableRow row, Func<object, string> bind)
    {
        string Match(int i)
        {
            string column = profile.Quote(columns[i]);
            object original = row[i].Original;
            if (original is DBNull) return column + " IS NULL";
            if (profile.Engine == Engine.PostgreSQL && sqlTypes[i] is "json" or "xml" or "point")
                return column + "::text = " + bind(formats[i](original));
            if (profile.Engine == Engine.MySQL && sqlTypes[i].Equals("JSON", StringComparison.OrdinalIgnoreCase))
                return column + " = CAST(" + bind(formats[i](original)) + " AS JSON)";
            return column + " = " + bind(original is float f ? (double)f : original);
        }
        return string.Join(" AND ", Enumerable.Range(0, row.Length)
            .Where(i => keyIndices.Contains(i) || (!row.Deleted && row[i].Dirty)).Select(Match));
    }

    public IEnumerable<PlannedStatement> Plan(IEnumerable<TableRow> rows, bool checks = false, bool literals = false)
    {
        foreach (var row in rows.Where(r => r.Changed && !(r.Inserted && r.Deleted))
                     .OrderBy(r => r.Deleted ? ChangeKind.Delete : r.Inserted ? ChangeKind.Insert : ChangeKind.Update))
        {
            var values = new List<object>();
            string Bind(object value)
            {
                if (literals) return SqlLiteral.Format(profile.Engine, value);
                string parameter = "@v" + values.Count;
                values.Add(value);
                return parameter;
            }
            string Value(int i) => Bind(row[i].CopiedValue ?? TableSql.ToParameter(row[i].Value, types[i]));
            var kind = row.Deleted ? ChangeKind.Delete : row.Inserted ? ChangeKind.Insert : ChangeKind.Update;
            string sql;
            if (checks)
            {
                if (row.Inserted) continue;
                sql = $"SELECT COUNT(*) FROM {target} WHERE {Condition(row, Bind)}";
            }
            else if (row.Deleted) sql = $"DELETE FROM {target} WHERE {Condition(row, Bind)}";
            else if (row.Inserted)
            {
                var assigned = Enumerable.Range(0, row.Length).Where(i => row[i].Assigned).ToArray();
                sql = $"INSERT INTO {target} " + (assigned.Length == 0
                    ? profile.Engine == Engine.MySQL ? "() VALUES ()" : "DEFAULT VALUES"
                    : $"({string.Join(", ", assigned.Select(i => profile.Quote(columns[i])))}) VALUES ({string.Join(", ", assigned.Select(Value))})");
            }
            else
            {
                var assignments = Enumerable.Range(0, row.Length).Where(i => row[i].Dirty)
                    .Select(i => profile.Quote(columns[i]) + " = " + Value(i));
                sql = $"UPDATE {target} SET {string.Join(", ", assignments)} WHERE {Condition(row, Bind)}";
            }
            yield return new(kind, sql, values);
        }
    }

    public ReviewSql Preview(IEnumerable<TableRow> rows)
    {
        var full = new StringBuilder();
        ChangeKind? previous = null;
        int bytes = 0, omitted = 0, cutoff = 0;
        foreach (var statement in Plan(rows, literals: true))
        {
            string separator = previous == null ? "" : previous == statement.Kind ? "\n" : "\n\n";
            previous = statement.Kind;
            full.Append(separator).Append(statement.Sql).Append(';');
            if (omitted == 0) bytes += separator.Length + Encoding.UTF8.GetByteCount(statement.Sql) + 1;
            if (bytes <= 1 << 20) cutoff = full.Length;
            else omitted++;
        }
        string? shortened = omitted == 0 ? null : full.ToString(0, cutoff) + (cutoff == 0 ? "" : "\n")
            + "-- " + Lang.T("… {0} more statements not shown", omitted);
        return new(full.ToString(), shortened);
    }
}
