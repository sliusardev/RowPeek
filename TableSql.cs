using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RowPeek;

internal static class TableSql
{
    public static DbParameter Parameter(DbCommand command, object value)
    {
        var p = command.CreateParameter();
        p.ParameterName = "@v" + command.Parameters.Count;
        p.Value = value;
        if (p is Npgsql.NpgsqlParameter pg && value is string or DBNull)
            pg.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Unknown;
        command.Parameters.Add(p);
        return p;
    }

    public static async Task<string[]> Keys(DbConnection db, Profile profile, TableName table, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        var name = Parameter(cmd, table.Table).ParameterName;
        if (profile.Engine == Engine.SQLite)
            cmd.CommandText = $"SELECT name FROM pragma_table_info({name}) WHERE pk > 0 ORDER BY pk";
        else
        {
            var schema = Parameter(cmd, table.Schema).ParameterName;
            cmd.CommandText = $"""
                SELECT k.column_name FROM information_schema.table_constraints c
                JOIN information_schema.key_column_usage k
                  ON k.constraint_name=c.constraint_name AND k.constraint_schema=c.constraint_schema
                 AND k.table_schema=c.table_schema AND k.table_name=c.table_name
                WHERE c.constraint_type='PRIMARY KEY' AND c.table_schema={schema} AND c.table_name={name}
                ORDER BY k.ordinal_position
                """;
        }
        using var reader = await cmd.ExecuteReaderAsync(token);
        var keys = new List<string>();
        while (await reader.ReadAsync(token)) keys.Add(reader.GetString(0));
        return keys.ToArray();
    }

    // Accept predicates over visible columns. Identifiers are re-quoted and string literals bound.
    private static readonly Regex Tokens = new("""\G(?:\s+|'(?:''|[^'])*'|"(?:""|[^"])*"|`(?:``|[^`])*`|\d+(?:\.\d+)?(?:[eE][+-]?\d+)?|[\p{L}_][\p{L}\p{N}_$]*|<>|!=|>=|<=|[()=<>+*/%,-])""");
    private static readonly HashSet<string> Operators = new(StringComparer.OrdinalIgnoreCase)
        { "AND", "OR", "NOT", "IS", "NULL", "LIKE", "ILIKE", "IN", "BETWEEN", "TRUE", "FALSE" };

    public static string Predicate(DbCommand cmd, Profile profile, string input, string[] columns)
    {
        var words = new List<string>();
        for (int i = 0; i < input.Length;)
        {
            var match = Tokens.Match(input, i);
            if (!match.Success) throw new FormatException(Lang.T("Invalid filter near character {0}.", i + 1));
            string word = match.Value;
            i += word.Length;
            if (char.IsWhiteSpace(word[0])) continue;
            if (word[0] == '\'') word = Parameter(cmd, word[1..^1].Replace("''", "'")).ParameterName;
            else if (Operators.Contains(word)) word = word.ToUpperInvariant();
            else if (char.IsLetter(word[0]) || word[0] is '_' or '"' or '`')
            {
                if (word[0] is '"' or '`') word = word[1..^1].Replace(new string(word[0], 2), word[0].ToString());
                var col = columns.FirstOrDefault(c => c == word) ?? columns.FirstOrDefault(c => c.Equals(word,StringComparison.OrdinalIgnoreCase));
                if (col == null) throw new FormatException(Lang.T("Unknown filter column: {0}", word));
                word = profile.Quote(col);
            }
            words.Add(word);
        }
        return string.Join(" ", words);
    }
}

internal sealed class TableCell(object original, Action changed) : System.ComponentModel.INotifyPropertyChanged
{
    private static string Format(object v) => v switch
    {
        DBNull => "", byte[] bytes => $"[{bytes.Length} B]", DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToString("o"), _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };
    public object Original { get; private set; } = original;
    public string? Value { get; private set; } = original is DBNull ? null : Format(original);
    public bool Dirty => Value != (Original is DBNull ? null : Format(Original));
    public bool IsNull => Value == null;
    public string Display => Value ?? "NULL";
    public string Text { get => Value ?? ""; set => Set(value); }
    public void Set(string? value)
    {
        if (Value == value) return;
        Value = value;
        PropertyChanged?.Invoke(this, new(null));
        changed();
    }
    public void Accept() { Original = (object?)Value ?? DBNull.Value; PropertyChanged?.Invoke(this, new(null)); }
    public void Undo() => Set(Original is DBNull ? null : Format(Original));
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
