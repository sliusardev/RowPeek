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

    /// PostgreSQL types made after the connection opened (an enum, a domain, an extension's types) cannot be read
    /// until Npgsql reloads its list of types.
    internal static async Task ReloadTypes(DbConnection db, CancellationToken token)
    {
        if (db is Npgsql.NpgsqlConnection pg) await pg.ReloadTypesAsync(token);
    }

    public static async Task<string[]> Keys(DbConnection db, Profile profile, TableName table, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        var name = Parameter(cmd, table.Table).ParameterName;
        if (profile.Engine == Engine.SQLite)
            cmd.CommandText = $"SELECT name FROM pragma_table_info({name}, {Parameter(cmd, table.Schema).ParameterName}) WHERE pk > 0 ORDER BY pk";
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

    /// False for MySQL/MariaDB/Percona tables on storage engines without transactions (MyISAM, Aria, MEMORY, …).
    public static async Task<bool> Transactional(DbConnection db, Profile profile, TableName table, CancellationToken token)
    {
        if (profile.Engine != Engine.MySQL) return true;
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT e.TRANSACTIONS FROM information_schema.TABLES t
            JOIN information_schema.ENGINES e ON e.ENGINE = t.ENGINE
            WHERE t.TABLE_SCHEMA = {Parameter(cmd, table.Schema).ParameterName} AND t.TABLE_NAME = {Parameter(cmd, table.Table).ParameterName}
            """;
        return await cmd.ExecuteScalarAsync(token) is not string support || support.Equals("YES", StringComparison.OrdinalIgnoreCase);
    }

    // Accept predicates over visible columns. Identifiers are re-quoted and string literals bound.
    private static readonly Regex Tokens = new("""\G(?:\s+|'(?:''|[^'])*'|"(?:""|[^"])*"|`(?:``|[^`])*`|\d+(?:\.\d+)?(?:[eE][+-]?\d+)?|[\p{L}_][\p{L}\p{N}_$]*|<>|!=|>=|<=|[()=<>+*/%,-])""");
    private static readonly HashSet<string> Operators = new(StringComparer.OrdinalIgnoreCase)
        { "AND", "OR", "NOT", "IS", "NULL", "LIKE", "ILIKE", "ESCAPE", "IN", "BETWEEN", "TRUE", "FALSE",
          "CURRENT_DATE", "CURRENT_TIMESTAMP" };
    // Side-effect-free scalar functions allowed in filters when followed by "(".
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
        { "LOWER", "UPPER", "LENGTH", "CHAR_LENGTH", "TRIM", "LTRIM", "RTRIM", "COALESCE", "NULLIF", "ABS", "ROUND",
          "SUBSTR", "SUBSTRING", "REPLACE", "DATE", "YEAR", "MONTH", "DAY", "NOW" };

    /// A column name the filter parser reads as a name without quotes.
    public static bool PlainIdentifier(string name) =>
        Regex.IsMatch(name, @"^[\p{L}_][\p{L}\p{N}_$]*$") && !Operators.Contains(name);

    public static string Predicate(DbCommand cmd, Profile profile, string input, string[] columns) =>
        Predicate(profile, input, columns, text => Parameter(cmd, text).ParameterName);

    // Index definitions cannot contain bind variables. Use the same grammar with dialect literals.
    internal static string Predicate(Profile profile, string input, string[] columns, Func<string, string> literal)
    {
        var words = new List<string>();
        bool glue = false; // MySQL resolves built-ins only when "(" follows the name without a space
        for (int i = 0; i < input.Length;)
        {
            var match = Tokens.Match(input, i);
            if (!match.Success) throw new FormatException(Lang.T("Invalid filter near character {0}.", i + 1));
            string word = match.Value;
            i += word.Length;
            if (char.IsWhiteSpace(word[0])) continue;
            if (glue && word == "(") { words[^1] += "("; glue = false; continue; }
            if (word[0] == '\'') word = literal(word[1..^1].Replace("''", "'"));
            else if (Operators.Contains(word)) word = word.ToUpperInvariant();
            else if (Functions.Contains(word) && NextIsParenthesis(input, i)) { word = word.ToUpperInvariant(); glue = true; }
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

    private static bool NextIsParenthesis(string input, int i)
    {
        while (i < input.Length && char.IsWhiteSpace(input[i])) i++;
        return i < input.Length && input[i] == '(';
    }

    public static object ReadCell(DbDataReader reader, int index)
    {
        if (reader.IsDBNull(index)) return DBNull.Value;
        if (reader is MySqlConnector.MySqlDataReader my && my.GetDataTypeName(index).Contains("DECIMAL", StringComparison.OrdinalIgnoreCase))
            return my.GetMySqlDecimal(index).ToString();
        try { return reader is Npgsql.NpgsqlDataReader ? PostgresText(reader.GetValue(index)) : reader.GetValue(index); }
        catch (Exception ex) when (reader is Npgsql.NpgsqlDataReader pg && pg.GetPostgresType(index).Name == "numeric"
            && ex is OverflowException or InvalidCastException)
        {
            using var stream = reader.GetStream(index);
            return NumericText(stream);
        }
    }

    /// Arrays, hstore and bit strings as PostgreSQL writes them, so display, filters and edits round-trip as text.
    private static object PostgresText(object value) => value switch
    {
        byte[] => value,
        Array array => PostgresArray(array),
        IDictionary<string, string?> map => string.Join(", ", map.Select(p => Quoted(p.Key) + "=>" + (p.Value == null ? "NULL" : Quoted(p.Value)))),
        System.Collections.BitArray bits => string.Concat(bits.Cast<bool>().Select(b => b ? '1' : '0')),
        _ => value
    };

    private static string PostgresArray(Array array)
    {
        var text = new System.Text.StringBuilder();
        var at = new int[array.Rank];
        void Dimension(int d)
        {
            text.Append('{');
            for (int i = 0; i < array.GetLength(d); i++)
            {
                if (i > 0) text.Append(',');
                at[d] = array.GetLowerBound(d) + i;
                if (d < array.Rank - 1) { Dimension(d + 1); continue; }
                object? item = array.GetValue(at);
                text.Append(item is null or DBNull ? "NULL" : ArrayItem(Format(PostgresText(item))));
            }
            text.Append('}');
        }
        Dimension(0);
        return text.ToString();
    }

    private static string ArrayItem(string item) =>
        item.Length == 0 || item.Equals("NULL", StringComparison.OrdinalIgnoreCase) || item.Any(c => c is '{' or '}' or ',' or '"' or '\\' || char.IsWhiteSpace(c))
            ? Quoted(item) : item;

    private static string Quoted(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    // PostgreSQL sends numeric as base-10000 digits, with a signed weight and a decimal scale.
    private static string NumericText(Stream stream)
    {
        short ReadWord()
        {
            Span<byte> bytes = stackalloc byte[2];
            stream.ReadExactly(bytes);
            return System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(bytes);
        }
        int count = (ushort)ReadWord(), weight = ReadWord(), sign = (ushort)ReadWord(), scale = ReadWord();
        if (sign == 0xC000) return "NaN";
        if (sign == 0xD000) return "Infinity";
        if (sign == 0xF000) return "-Infinity";
        var digits = new short[count];
        for (int i = 0; i < count; i++) digits[i] = ReadWord();
        int Digit(int power)
        {
            int index = weight - power;
            return index >= 0 && index < count ? digits[index] : 0;
        }
        var text = new System.Text.StringBuilder();
        if (sign == 0x4000) text.Append('-');
        for (int power = Math.Max(0, weight); power >= 0; power--)
            text.Append(Digit(power).ToString(power == Math.Max(0, weight) ? "0" : "D4", CultureInfo.InvariantCulture));
        if (scale > 0)
        {
            text.Append('.');
            int end = text.Length + scale;
            for (int power = -1; text.Length < end; power--)
                text.Append(Digit(power).ToString("D4", CultureInfo.InvariantCulture));
            text.Length = end;
        }
        return text.ToString();
    }

    public static string Format(object v) => v switch
    {
        DBNull => "", byte[] bytes => $"[{bytes.Length} B]", DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture).TrimEnd('.'),
        DateTimeOffset date => date.ToString("o"), DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        MySqlConnector.MySqlDateTime my => my.IsValidDateTime ? Format(my.GetDateTime()) : "0000-00-00 00:00:00",
        bool b => b ? "true" : "false",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };

    /// Formatter for a result column; DATE columns drop the midnight time part.
    public static Func<object, string> FormatterFor(string dataTypeName) =>
        dataTypeName.Equals("date", StringComparison.OrdinalIgnoreCase)
            ? v => v switch
            {
                DateTime d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                MySqlConnector.MySqlDateTime { IsValidDateTime: false } => "0000-00-00",
                MySqlConnector.MySqlDateTime my => my.GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                _ => Format(v)
            }
            : Format;

    public static bool IsNumeric(Type? type) => type != null && (Nullable.GetUnderlyingType(type) ?? type) is var t
        && (t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort) || t == typeof(int) || t == typeof(uint)
            || t == typeof(long) || t == typeof(ulong) || t == typeof(float) || t == typeof(double) || t == typeof(decimal));

    /// Converts edited text to a parameter value for a column of the given CLR type.
    public static object ToParameter(string? text, Type? type)
    {
        if (text == null) return DBNull.Value;
        if (type == typeof(bool))
            return text.Trim() switch { "1" => true, "0" => false, var t => bool.Parse(t) };
        // MySQL BOOLEAN is a TINYINT; keep accepting boolean edits alongside stored numbers.
        if ((type == typeof(sbyte) || type == typeof(byte)) && bool.TryParse(text, out bool flag))
            return flag ? 1 : 0;
        return text;
    }
}

/// One grid row: its cells plus staged insert/delete state.
internal sealed class TableRow : System.ComponentModel.INotifyPropertyChanged
{
    public TableRow(TableCell[] cells, bool inserted) { Cells = cells; Inserted = inserted; }
    public TableCell[] Cells { get; }
    public bool Inserted { get; }
    private bool deleted;
    public bool Deleted
    {
        get => deleted;
        set { if (deleted == value) return; deleted = value; PropertyChanged?.Invoke(this, new(null)); }
    }
    public TableCell this[int index] => Cells[index];
    public int Length => Cells.Length;
    public bool Changed => Inserted || Deleted || Cells.Any(c => c.Dirty);
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class TableCell(object original, Action changed, bool inserted = false, Func<object, string>? formatter = null)
    : System.ComponentModel.INotifyPropertyChanged
{
    private readonly Func<object, string> format = formatter ?? TableSql.Format;
    public object Original { get; private set; } = original;
    public string? Value { get; private set; } = original is DBNull ? null : (formatter ?? TableSql.Format)(original);
    /// Set once the user assigns a value; new rows only insert assigned cells so defaults still apply.
    public bool Assigned { get; private set; }
    public object? CopiedValue { get; private set; }
    public void CopyFrom(TableCell source)
    {
        if (source.IsDefault) return;
        Set(source.Value);
        CopiedValue = source.CopiedValue ?? (source.Dirty ? null : source.Original);
    }
    public bool Inserted { get; } = inserted;
    public bool Dirty => Inserted ? Assigned : Value != (Original is DBNull ? null : format(Original));
    public bool IsNull => Value == null;
    public bool IsDefault => Inserted && !Assigned;
    public string Display => IsDefault ? "<default>" : Value ?? "<null>";
    public string Text { get => Value ?? ""; set => Set(value); }
    public void Set(string? value)
    {
        if (Value == value && (Assigned || !Inserted)) return;
        Value = value;
        CopiedValue = null;
        Assigned = true;
        PropertyChanged?.Invoke(this, new(null));
        changed();
    }
    /// Returns a cell of a new row to the unassigned state, so the column default applies again.
    public void ResetToDefault()
    {
        if (!Inserted) return;
        Value = null;
        CopiedValue = null;
        Assigned = false;
        PropertyChanged?.Invoke(this, new(null));
        changed();
    }
    public void Accept() { Original = (object?)Value ?? DBNull.Value; PropertyChanged?.Invoke(this, new(null)); }
    public void Undo() => Set(Original is DBNull ? null : format(Original));
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
