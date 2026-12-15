using System.Data.Common;
using System.Globalization;

namespace RowPeek;

internal sealed record ColumnInfo(string Name, string Type, bool Nullable, string? Default, bool PrimaryKey, bool AutoIncrement,
    string? Comment, bool ForeignKey = false, bool Generated = false)
{
    public string? OriginalName { get; init; }
    public string Collation { get; init; } = "";
    public bool Expression { get; init; }
    public string Extra { get; init; } = "";
}

internal enum KeyKind { Primary, Unique, Foreign, Index, UniqueIndex }

/// A primary/unique key, a foreign key (with the table and columns it points at) or an index.
internal sealed record KeyInfo(string Name, KeyKind Kind, IReadOnlyList<string> Columns, TableName? Target = null,
    IReadOnlyList<string>? TargetColumns = null)
{
    public string? OriginalName { get; init; }
    public string Method { get; init; } = "";
    public string Where { get; init; } = "";
    public string Update { get; init; } = "NO ACTION";
    public string Delete { get; init; } = "NO ACTION";
    public string? Sql { get; init; }
    /// An index with parts the editor cannot write back (a PostgreSQL operator class or collation): shown, not changed.
    public bool Fixed { get; init; }
}

/// What the explorer shows under a table: its columns, keys, foreign keys and indexes, as DataGrip does.
internal sealed record TableStructure(IReadOnlyList<ColumnInfo> Columns, IReadOnlyList<KeyInfo> Keys,
    IReadOnlyList<KeyInfo> ForeignKeys, IReadOnlyList<KeyInfo> Indexes)
{
    public string[] SchemaSql { get; init; } = [];
    public string[] Checks { get; init; } = [];
    public string[] CheckNames { get; init; } = [];
    public string[] Triggers { get; init; } = [];
    public string? Source { get; init; }
    public string Storage { get; init; } = "InnoDB";

    private const char Separator = '\u001f';

    public static async Task<TableStructure> Load(DbConnection db, Profile p, TableName t, CancellationToken token)
    {
        var s = p.Engine switch
        {
            Engine.MySQL => await MySql(db, t, token),
            Engine.PostgreSQL => await Postgres(db, t, token),
            _ => await Sqlite(db, p, t, token)
        };
        // Mark the columns that point at another table.
        var referencing = s.ForeignKeys.SelectMany(k => k.Columns).ToHashSet(StringComparer.Ordinal);
        return s with
        {
            Columns = s.Columns.Select(c => c with { OriginalName = c.Name, ForeignKey = referencing.Contains(c.Name) }).ToList(),
            ForeignKeys = s.ForeignKeys.Select((k, i) => k with { OriginalName = p.Engine == Engine.SQLite ? i.ToString() : k.Name }).ToList(),
            Indexes = s.Indexes.Select(k => k with { OriginalName = k.Name }).ToList()
        };
    }

    /// Every column name of the given tables, read in one catalog query (per table for SQLite), for the explorer search.
    public static async Task<Dictionary<TableName, string[]>> ColumnNames(DbConnection db, Profile p, IReadOnlyCollection<TableName> tables,
        CancellationToken token)
    {
        var result = new Dictionary<TableName, string[]>();
        if (p.Engine == Engine.SQLite)
        {
            foreach (var t in tables)
                result[t] = (await DumpStructure.Rows(db, "SELECT name FROM pragma_table_xinfo(@v0, @v1) WHERE hidden <> 1 ORDER BY cid", token, t.Table, t.Schema))
                    .Select(r => Text(r[0])).ToArray();
            return result;
        }
        string sql = p.Engine == Engine.MySQL
            ? "SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA NOT IN ('information_schema','performance_schema','mysql','sys') ORDER BY TABLE_SCHEMA, TABLE_NAME, ORDINAL_POSITION"
            : "SELECT table_schema, table_name, column_name FROM information_schema.columns WHERE table_schema NOT IN ('pg_catalog','information_schema') AND table_schema NOT LIKE 'pg\\_%' ORDER BY table_schema, table_name, ordinal_position";
        var wanted = tables.ToHashSet();
        foreach (var g in (await DumpStructure.Rows(db, sql, token)).GroupBy(r => new TableName(Text(r[0]), Text(r[1]))))
            if (wanted.Contains(g.Key)) result[g.Key] = g.Select(r => Text(r[2])).ToArray();
        return result;
    }

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    /// Whether a MySQL server version ("8.0.36-28", "8.4.3") has information_schema.STATISTICS.EXPRESSION.
    internal static bool HasKeyExpressions(string serverVersion) =>
        Version.TryParse(new string(serverVersion.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray()), out var version)
        && version >= new Version(8, 0, 13);
    private static bool Flag(object? value) => value switch
    {
        null => false,
        bool b => b,
        string s => s is "1" or "YES" or "t" or "true",
        _ => Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0
    };
    private static string[] List(object? value) => Text(value).Split(Separator, StringSplitOptions.RemoveEmptyEntries);

    private static async Task<TableStructure> MySql(DbConnection db, TableName t, CancellationToken token)
    {
        bool maria = db.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
        var columns = (await DumpStructure.Rows(db, """
            SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_DEFAULT, COLUMN_KEY, EXTRA, COLUMN_COMMENT, COLLATION_NAME
            FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @v0 AND TABLE_NAME = @v1 ORDER BY ORDINAL_POSITION
            """, token, t.Schema, t.Table))
            .Select(r => new ColumnInfo(Text(r[0]), Text(r[1]), Text(r[2]) == "YES", r[3] == null || maria && Text(r[3]) == "NULL" ? null : Text(r[3]), Text(r[4]) == "PRI",
                Text(r[5]).Contains("auto_increment", StringComparison.OrdinalIgnoreCase), Text(r[6]) is { Length: > 0 } c ? c : null,
                Generated: Text(r[5]).Contains(" GENERATED", StringComparison.OrdinalIgnoreCase))
            { Collation = Text(r[7]), Extra = Text(r[5]), Expression = maria && r[3] != null || Text(r[5]).Contains("DEFAULT_GENERATED") })
            .ToList();
        var keys = new List<KeyInfo>();
        var indexes = new List<KeyInfo>();
        // MySQL 8.0.13+ keeps functional key parts in EXPRESSION; MariaDB and older MySQL have no such column.
        string expression = !maria && HasKeyExpressions(db.ServerVersion) ? "EXPRESSION" : "NULL";
        var stats = await DumpStructure.Rows(db, $"""
            SELECT INDEX_NAME, NON_UNIQUE, COLUMN_NAME, INDEX_TYPE, COLLATION, SUB_PART, {expression} FROM information_schema.STATISTICS
            WHERE TABLE_SCHEMA = @v0 AND TABLE_NAME = @v1 ORDER BY INDEX_NAME = 'PRIMARY' DESC, INDEX_NAME, SEQ_IN_INDEX
            """, token, t.Schema, t.Table);
        static string Part(object?[] r) =>
            (r[2] == null ? "(" + Text(r[6]) + ")" : Text(r[2]) + (r[5] == null ? "" : "(" + Text(r[5]) + ")")) + (Text(r[4]) == "D" ? " DESC" : "");
        foreach (var group in stats.GroupBy(r => Text(r[0])))
        {
            var cols = group.Select(r => Text(r[2])).ToList();
            bool unique = !Flag(group.First()[1]);
            if (group.Key == "PRIMARY") keys.Add(new KeyInfo(group.Key, KeyKind.Primary, cols));
            else if (unique) keys.Add(new KeyInfo(group.Key, KeyKind.Unique, cols));
            indexes.Add(new KeyInfo(group.Key, unique ? KeyKind.UniqueIndex : KeyKind.Index,
                group.Select(Part).ToList())
            { Method = Text(group.First()[3]) });
        }
        var fks = (await DumpStructure.Rows(db, """
            SELECT CONSTRAINT_NAME, COLUMN_NAME, REFERENCED_TABLE_SCHEMA, REFERENCED_TABLE_NAME, REFERENCED_COLUMN_NAME,
                   (SELECT UPDATE_RULE FROM information_schema.REFERENTIAL_CONSTRAINTS r WHERE r.CONSTRAINT_SCHEMA=u.TABLE_SCHEMA AND r.TABLE_NAME=u.TABLE_NAME AND r.CONSTRAINT_NAME=u.CONSTRAINT_NAME),
                   (SELECT DELETE_RULE FROM information_schema.REFERENTIAL_CONSTRAINTS r WHERE r.CONSTRAINT_SCHEMA=u.TABLE_SCHEMA AND r.TABLE_NAME=u.TABLE_NAME AND r.CONSTRAINT_NAME=u.CONSTRAINT_NAME)
            FROM information_schema.KEY_COLUMN_USAGE u
            WHERE TABLE_SCHEMA = @v0 AND TABLE_NAME = @v1 AND REFERENCED_TABLE_NAME IS NOT NULL
            ORDER BY CONSTRAINT_NAME, ORDINAL_POSITION
            """, token, t.Schema, t.Table))
            .GroupBy(r => Text(r[0]))
            .Select(g => new KeyInfo(g.Key, KeyKind.Foreign, g.Select(r => Text(r[1])).ToList(),
                new TableName(Text(g.First()[2]), Text(g.First()[3])), g.Select(r => Text(r[4])).ToList())
            { Update = Text(g.First()[5]), Delete = Text(g.First()[6]) })
            .ToList();
        List<object?[]> checks = [];
        if (maria || !db.ServerVersion.StartsWith("5.", StringComparison.Ordinal))
            checks = await DumpStructure.Rows(db, """
            SELECT c.CHECK_CLAUSE, c.CONSTRAINT_NAME FROM information_schema.CHECK_CONSTRAINTS c
            JOIN information_schema.TABLE_CONSTRAINTS t ON t.CONSTRAINT_SCHEMA=c.CONSTRAINT_SCHEMA AND t.CONSTRAINT_NAME=c.CONSTRAINT_NAME
            WHERE t.TABLE_SCHEMA=@v0 AND t.TABLE_NAME=@v1 AND t.CONSTRAINT_TYPE='CHECK'
            """, token, t.Schema, t.Table);
        return new TableStructure(columns, keys, fks, indexes) { Checks = checks.Select(r => Text(r[0])).ToArray(), CheckNames = checks.Select(r => Text(r[1])).ToArray() };
    }

    private static async Task<TableStructure> Postgres(DbConnection db, TableName t, CancellationToken token)
    {
        const string table = "c.oid = (SELECT c2.oid FROM pg_class c2 JOIN pg_namespace n2 ON n2.oid = c2.relnamespace WHERE n2.nspname = @v0 AND c2.relname = @v1)";
        var columns = (await DumpStructure.Rows(db, $"""
            SELECT a.attname, format_type(a.atttypid, a.atttypmod), NOT a.attnotnull, pg_get_expr(d.adbin, d.adrelid),
                   EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conrelid = c.oid AND k.contype = 'p' AND a.attnum = ANY (k.conkey)),
                   a.attidentity <> '' OR coalesce(pg_get_expr(d.adbin, d.adrelid), '') LIKE 'nextval(%', col_description(c.oid, a.attnum),
                   a.attgenerated <> '', (SELECT collname FROM pg_collation WHERE oid=a.attcollation AND collname <> 'default')
            FROM pg_class c JOIN pg_attribute a ON a.attrelid = c.oid
            LEFT JOIN pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
            WHERE {table} AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum
            """, token, t.Schema, t.Table))
            .Select(r => new ColumnInfo(Text(r[0]), ShortPostgresType(Text(r[1])), Flag(r[2]), r[3] == null ? null : Text(r[3]), Flag(r[4]), Flag(r[5]),
                r[6] == null ? null : Text(r[6]), Generated: Flag(r[7]))
            { Collation = Text(r[8]), Expression = r[3] != null })
            .ToList();
        var keys = new List<KeyInfo>();
        var fks = new List<KeyInfo>();
        var checks = new List<string>();
        var checkNames = new List<string>();
        static string Rule(object? code) => Text(code) switch
        {
            "c" => "CASCADE",
            "r" => "RESTRICT",
            "n" => "SET NULL",
            "d" => "SET DEFAULT",
            _ => "NO ACTION"
        };
        foreach (var r in await DumpStructure.Rows(db, $"""
            SELECT k.conname, k.contype,
                   (SELECT string_agg(a.attname, chr(31) ORDER BY u.o) FROM unnest(k.conkey) WITH ORDINALITY u(n, o)
                      JOIN pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = u.n),
                   rn.nspname, rc.relname,
                   (SELECT string_agg(a.attname, chr(31) ORDER BY u.o) FROM unnest(k.confkey) WITH ORDINALITY u(n, o)
                      JOIN pg_attribute a ON a.attrelid = k.confrelid AND a.attnum = u.n),
                   k.confupdtype::text, k.confdeltype::text, pg_get_constraintdef(k.oid)
            FROM pg_class c JOIN pg_constraint k ON k.conrelid = c.oid
            LEFT JOIN pg_class rc ON rc.oid = k.confrelid LEFT JOIN pg_namespace rn ON rn.oid = rc.relnamespace
            WHERE {table} AND k.contype IN ('p', 'u', 'f', 'c') ORDER BY k.contype <> 'p', k.conname
            """, token, t.Schema, t.Table))
        {
            string kind = Text(r[1]);
            if (kind == "c") { checks.Add(Text(r[8])); checkNames.Add(Text(r[0])); }
            else if (kind == "f") fks.Add(new KeyInfo(Text(r[0]), KeyKind.Foreign, List(r[2]), new TableName(Text(r[3]), Text(r[4])), List(r[5])) { Update = Rule(r[6]), Delete = Rule(r[7]) });
            else keys.Add(new KeyInfo(Text(r[0]), kind == "p" ? KeyKind.Primary : KeyKind.Unique, List(r[2])));
        }
        var indexes = (await DumpStructure.Rows(db, $"""
            SELECT ic.relname, i.indisunique,
                   (SELECT string_agg(CASE WHEN i.indkey[k-1] = 0 AND left(d, 1) <> '(' THEN '(' || d || ')' ELSE d END
                                      || CASE WHEN i.indoption[k-1] & 1 = 1 THEN ' DESC' ELSE '' END, chr(31) ORDER BY k)
                      FROM generate_series(1, i.indnkeyatts) k, pg_get_indexdef(i.indexrelid, k, true) d),
                   am.amname, pg_get_expr(i.indpred,i.indrelid),
                   EXISTS (SELECT 1 FROM unnest(i.indclass::oid[]) oc JOIN pg_opclass o ON o.oid = oc WHERE NOT o.opcdefault)
                   -- PostgreSQL prints COLLATE only where the index collation differs from the one its column or expression
                   -- derives; the part and WHERE texts carry their own, so any extra one in the whole definition is explicit.
                   OR (SELECT count(*) FROM regexp_matches(pg_get_indexdef(i.indexrelid, 0, true), ' COLLATE ', 'g'))
                      > (SELECT count(*) FROM generate_series(1, i.indnatts) k, regexp_matches(pg_get_indexdef(i.indexrelid, k, true), ' COLLATE ', 'g'))
                        + (SELECT count(*) FROM regexp_matches(coalesce(pg_get_expr(i.indpred, i.indrelid, true), ''), ' COLLATE ', 'g'))
            FROM pg_class c JOIN pg_index i ON i.indrelid = c.oid JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_am am ON am.oid=ic.relam
            WHERE {table} ORDER BY ic.relname
            """, token, t.Schema, t.Table))
            .Select(r => new KeyInfo(Text(r[0]), Flag(r[1]) ? KeyKind.UniqueIndex : KeyKind.Index, List(r[2])) { Method = Text(r[3]), Where = Text(r[4]), Fixed = Flag(r[5]) })
            .ToList();
        return new TableStructure(columns, keys, fks, indexes) { Checks = checks.ToArray(), CheckNames = checkNames.ToArray() };
    }

    /// The short names DataGrip and psql users read: varchar(10), timestamptz, …
    internal static string ShortPostgresType(string type)
    {
        foreach (var (full, brief) in new[]
                 {
                     ("character varying", "varchar"), ("timestamp with time zone", "timestamptz"), ("timestamp without time zone", "timestamp"),
                     ("time with time zone", "timetz"), ("time without time zone", "time"), ("bit varying", "varbit"), ("character", "char")
                 })
        {
            if (type.StartsWith(full, StringComparison.Ordinal)) return brief + type[full.Length..];
            // timestamp(3) without time zone
            if (full.StartsWith("time", StringComparison.Ordinal) && full.Contains(' ') && type.StartsWith(full[..full.IndexOf(' ')] + "(", StringComparison.Ordinal)
                && type.EndsWith(full[full.IndexOf(' ')..], StringComparison.Ordinal))
                return brief + type[full.IndexOf(' ')..^(full.Length - full.IndexOf(' '))];
        }
        return type;
    }

    private static async Task<TableStructure> Sqlite(DbConnection db, Profile p, TableName t, CancellationToken token)
    {
        string schema = p.Quote(t.Schema);
        var objects = await DumpStructure.Rows(db, $"SELECT type,name,sql FROM {schema}.sqlite_schema WHERE tbl_name=@v0 AND sql IS NOT NULL ORDER BY rowid", token, t.Table);
        string source = Text(objects.FirstOrDefault(r => Text(r[0]) == "table")?[2]);
        var parts = SqliteDefinition.Parts(source);
        var info = await DumpStructure.Rows(db, "SELECT name, type, \"notnull\", dflt_value, pk, hidden FROM pragma_table_xinfo(@v0, @v1) WHERE hidden <> 1 ORDER BY cid",
            token, t.Table, t.Schema);
        var pk = info.Where(r => Convert.ToInt64(r[4]) > 0).OrderBy(r => Convert.ToInt64(r[4])).Select(r => Text(r[0])).ToList();
        // A single INTEGER PRIMARY KEY is the rowid: it numbers itself.
        var indexList = await DumpStructure.Rows(db, "SELECT name, \"unique\", origin FROM pragma_index_list(@v0, @v1) ORDER BY name", token, t.Table, t.Schema);
        bool rowid = pk.Count == 1 && !indexList.Any(r => Text(r[2]) == "pk") && info.Any(r => Text(r[0]) == pk[0] && Text(r[1]).Equals("INTEGER", StringComparison.OrdinalIgnoreCase));
        var columns = info.Select((r, i) => new ColumnInfo(Text(r[0]), Text(r[1]) is { Length: > 0 } type ? type : "ANY", !Flag(r[2]),
            r[3] == null ? null : Text(r[3]), Convert.ToInt64(r[4]) > 0, rowid && Text(r[0]) == pk[0], null, Generated: Convert.ToInt32(r[5]) is 2 or 3)
        {
            Expression = r[3] != null, Collation = SqliteDefinition.Collation(parts.ElementAtOrDefault(i) ?? ""),
            // A rowid alias numbers itself either way; only the keyword also stops ids being reused, and a rebuild keeps whichever it had.
            Extra = SqliteDefinition.Has(parts.ElementAtOrDefault(i) ?? "", "AUTOINCREMENT") ? "AUTOINCREMENT" : ""
        }).ToList();
        var keys = new List<KeyInfo>();
        if (pk.Count > 0) keys.Add(new KeyInfo("PRIMARY", KeyKind.Primary, pk));
        var indexes = new List<KeyInfo>();
        foreach (var r in indexList)
        {
            string name = Text(r[0]);
            var cols = (await DumpStructure.Rows(db, "SELECT name, [desc] FROM pragma_index_xinfo(@v0, @v1) WHERE [key]=1 ORDER BY seqno", token, name, t.Schema))
                .Select(c => c[0] == null ? "(expression)" : Text(c[0]) + (Flag(c[1]) ? " DESC" : "")).ToList();
            bool unique = Flag(r[1]);
            if (Text(r[2]) == "u") keys.Add(new KeyInfo(name, KeyKind.Unique, cols));
            string? sql = objects.FirstOrDefault(o => Text(o[0]) == "index" && Text(o[1]) == name)?[2] as string;
            indexes.Add(new KeyInfo(name, unique ? KeyKind.UniqueIndex : KeyKind.Index, cols)
            { Sql = sql, Where = SqliteDefinition.Where(sql) });
        }
        var fks = new List<KeyInfo>();
        // SQLite numbers references in reverse declaration order and omits constraint names from the pragma.
        var names = parts.Where(part => SqliteDefinition.Has(part, "REFERENCES")).Reverse().Select(SqliteDefinition.ForeignName).ToArray();
        foreach (var g in (await DumpStructure.Rows(db, "SELECT id, \"table\", \"from\", \"to\", on_update, on_delete FROM pragma_foreign_key_list(@v0, @v1) ORDER BY id, seq",
                     token, t.Table, t.Schema)).GroupBy(r => Convert.ToInt64(r[0])))
        {
            var target = new TableName(t.Schema, Text(g.First()[1]));
            var to = g.Select(r => r[3] == null ? "" : Text(r[3])).ToList();
            if (to.Any(x => x.Length == 0)) // REFERENCES parent without columns: the parent's primary key
                to = (await DumpStructure.Rows(db, "SELECT name FROM pragma_table_info(@v0, @v1) WHERE pk > 0 ORDER BY pk", token, target.Table, t.Schema))
                    .Select(c => Text(c[0])).ToList();
            var from = g.Select(r => Text(r[2])).ToList();
            fks.Add(new KeyInfo(names.ElementAtOrDefault((int)g.Key) ?? $"{t.Table}_{string.Join("_", from)}_fkey", KeyKind.Foreign, from, target, to) { Update = Text(g.First()[4]), Delete = Text(g.First()[5]) });
        }
        return new TableStructure(columns, keys, fks, indexes)
        {
            SchemaSql = objects.Select(o => Text(o[2])).ToArray(),
            Source = source,
            Checks = parts.Where(SqliteDefinition.HasCheck).ToArray(),
            Triggers = objects.Where(r => Text(r[0]) == "trigger").Select(r => Text(r[2])).ToArray()
        };
    }
}
