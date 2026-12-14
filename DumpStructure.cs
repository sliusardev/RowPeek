using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

internal sealed record DumpColumn(string Name, bool Generated, bool Numeric = false, bool IdentityAlways = false);
internal sealed record DumpObject(string Kind, string Name, string Sql)
{
    /// MySQL trigger: the table it belongs to (unquoted), so a partial export leaves out triggers of tables it does not create.
    public string? Table { get; init; }
    /// MySQL routine or trigger: the sql_mode it was created under, replayed around its CREATE.
    public string? SqlMode { get; init; }
}
internal sealed record DumpTable(TableName Name, IReadOnlyList<string> Create, IReadOnlyList<DumpColumn> Columns,
    IReadOnlyList<string> AfterData, IReadOnlyList<string> SyncSequences, IReadOnlyList<string> ForeignKeys)
{
    /// PostgreSQL partitioned table: it holds no rows itself; they live in its partitions.
    public bool Partitioned { get; init; }
    /// PostgreSQL partitioned table: its direct partitions.
    public IReadOnlyList<TableName> Partitions { get; init; } = [];
}
internal sealed record DumpExtras(IReadOnlyList<DumpObject> Types, IReadOnlyList<DumpObject> Views,
    IReadOnlyList<DumpObject> Routines, IReadOnlyList<DumpObject> Triggers)
{
    public static readonly DumpExtras None = new([], [], [], []);
    /// Objects left out because the server hides their definition (MySQL: missing privileges), as "KIND name".
    public IReadOnlyList<string> Skipped { get; init; } = [];
}

/// DDL for export, read from each engine's catalog. Statements carry no trailing ';'.
internal static partial class DumpStructure
{
    [GeneratedRegex(@"\b(?:VIRTUAL|STORED|PERSISTENT) GENERATED\b", RegexOptions.IgnoreCase)]
    private static partial Regex MySqlGenerated();
    [GeneratedRegex(@"\s*DEFINER\s*=\s*(?:`[^`]*`|'[^']*'|[^\s@]+)@(?:`[^`]*`|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex Definer();

    public static string NameFor(Profile p, TableName t, bool qualify) =>
        qualify && p.Engine != Engine.SQLite ? SchemaOps.Name(p, t) : p.Quote(t.Table);

    public static string Drop(Profile p, string name) =>
        $"DROP TABLE IF EXISTS {name}" + (p.Engine == Engine.PostgreSQL ? " CASCADE" : "");

    public static async Task Prepare(DbConnection db, Profile p, string? singleSchema, CancellationToken token)
    {
        switch (p.Engine)
        {
            case Engine.MySQL:
                if (singleSchema != null) await Exec(db, $"USE {p.Quote(singleSchema)}", token);
                await Exec(db, "SET time_zone = '+00:00'", token);
                break;
            case Engine.PostgreSQL:
                await PreparePostgres(db, p, singleSchema, token);
                break;
        }
    }

    /// <paramref name="exported"/>: the tables of this export. A PostgreSQL partition or child is written as PARTITION OF / INHERITS
    /// when its parents are among them (or when null), otherwise as a standalone table with every column.
    public static Task<DumpTable> Table(DbConnection db, Profile p, TableName t, bool qualify, CancellationToken token,
        IReadOnlyCollection<TableName>? exported = null) => p.Engine switch
    {
        Engine.MySQL => MySqlTable(db, p, t, qualify, token),
        Engine.SQLite => SqliteTable(db, p, t, token),
        _ => PostgresTable(db, p, t, qualify, exported, token)
    };

    public static Task<DumpExtras> Extras(DbConnection db, Profile p, string schema, bool qualify, CancellationToken token) => p.Engine switch
    {
        Engine.MySQL => MySqlExtras(db, p, schema, qualify, token),
        Engine.SQLite => SqliteExtras(db, p, schema, token),
        _ => PostgresExtras(db, p, schema, qualify, token)
    };

    private const string Relation =
        "(SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @v0 AND c.relname = @v1)";

    /// search_path decides which names the catalog functions qualify; the other settings make col::text read back the same
    /// in any session (as pg_dump): ISO dates, exact floats, hex bytea, UTC time stamps.
    private static Task PreparePostgres(DbConnection db, Profile p, string? schema, CancellationToken token) =>
        Exec(db, $"SELECT set_config('search_path', {SqlLiteral.Text(Engine.PostgreSQL, schema == null ? "" : p.Quote(schema))}, false); "
                 + "SET DateStyle = 'ISO, YMD'; SET IntervalStyle = 'postgres'; SET extra_float_digits = 3; SET bytea_output = 'hex'; SET TimeZone = 'UTC'", token);

    /// PostgreSQL: parents (partitioned or inherited) before their partitions and children; other engines keep the order.
    public static async Task<IReadOnlyList<TableName>> ParentsFirst(DbConnection db, Profile p, IReadOnlyList<TableName> tables, CancellationToken token)
    {
        if (p.Engine != Engine.PostgreSQL || tables.Count < 2) return tables;
        var parents = new Dictionary<TableName, List<TableName>>();
        foreach (var r in await Rows(db, """
            SELECT cn.nspname, c.relname, pn.nspname, pc.relname FROM pg_inherits i
            JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_namespace cn ON cn.oid = c.relnamespace
            JOIN pg_class pc ON pc.oid = i.inhparent JOIN pg_namespace pn ON pn.oid = pc.relnamespace
            WHERE c.relkind IN ('r', 'p')
            """, token))
        {
            var child = new TableName(Str(r[0]), Str(r[1]));
            if (!parents.TryGetValue(child, out var list)) parents[child] = list = [];
            list.Add(new TableName(Str(r[2]), Str(r[3])));
        }
        return TopoOrder(tables, t => t, t => parents.GetValueOrDefault(t) ?? []);
    }

    private sealed record PgSequence(string Schema, string Name, string Type, string Options, bool Readable, string? Last);

    /// Options of a sequence as CREATE SEQUENCE / identity clauses, and its last value (NULL: never used, or not readable).
    internal const string SequenceDefinition = """
        sn.nspname, s.relname, format_type(q.seqtypid, NULL),
        'START WITH ' || q.seqstart || ' INCREMENT BY ' || q.seqincrement || ' MINVALUE ' || q.seqmin || ' MAXVALUE ' || q.seqmax
          || ' CACHE ' || q.seqcache || CASE WHEN q.seqcycle THEN ' CYCLE' ELSE ' NO CYCLE' END
        """;
    internal const string SequenceColumns = SequenceDefinition + ", " + """
        has_sequence_privilege(s.oid, 'SELECT,USAGE'),
        CASE WHEN has_sequence_privilege(s.oid, 'SELECT,USAGE') THEN pg_sequence_last_value(s.oid)::text END
        """;

    private static PgSequence Sequence(object?[] r, int at) =>
        new(Str(r[at]), Str(r[at + 1]), Str(r[at + 2]), Str(r[at + 3]), r[at + 4] is true, r[at + 5] as string);

    private static async Task<DumpTable> PostgresTable(DbConnection db, Profile p, TableName t, bool qualify,
        IReadOnlyCollection<TableName>? exported, CancellationToken token)
    {
        string name = NameFor(p, t, qualify);
        string Other(TableName o) => qualify || o.Schema != t.Schema ? SchemaOps.Name(p, o) : p.Quote(o.Table);
        string Lit(string s) => SqlLiteral.Text(Engine.PostgreSQL, s);

        var rel = (await Rows(db, $"""
            SELECT c.relkind::text, c.relispartition, CASE WHEN c.relkind = 'p' THEN pg_get_partkeydef(c.oid) END, pg_get_expr(c.relpartbound, c.oid)
            FROM pg_class c WHERE c.oid = {Relation}
            """, token, t.Schema, t.Table))[0];
        bool partitioned = Str(rel[0]) == "p", partition = rel[1] is true;
        string? partitionKey = rel[2] as string, bound = rel[3] as string;
        var parents = (await Rows(db, $"""
            SELECT pn.nspname, pc.relname FROM pg_inherits i
            JOIN pg_class pc ON pc.oid = i.inhparent JOIN pg_namespace pn ON pn.oid = pc.relnamespace
            WHERE i.inhrelid = {Relation} ORDER BY i.inhseqno
            """, token, t.Schema, t.Table)).Select(r => new TableName(Str(r[0]), Str(r[1]))).ToList();
        // Written as a partition/child only when its parents are created too; otherwise standalone, with every column.
        bool inherits = parents.Count > 0 && (exported == null || parents.All(exported.Contains));
        var partitions = partitioned
            ? (await Rows(db, $"""
                SELECT cn.nspname, c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_namespace cn ON cn.oid = c.relnamespace
                WHERE i.inhparent = {Relation} ORDER BY c.relname
                """, token, t.Schema, t.Table)).Select(r => new TableName(Str(r[0]), Str(r[1]))).ToList()
            : [];

        // Sequences behind serial (deptype a) and identity (deptype i) columns, by column.
        var sequences = new Dictionary<string, (string Kind, PgSequence Seq)>();
        foreach (var r in await Rows(db, $"""
            SELECT a.attname, dep.deptype::text, {SequenceColumns}
            FROM pg_depend dep
            JOIN pg_class s ON s.oid = dep.objid AND s.relkind = 'S'
            JOIN pg_namespace sn ON sn.oid = s.relnamespace
            JOIN pg_sequence q ON q.seqrelid = s.oid
            JOIN pg_attribute a ON a.attrelid = dep.refobjid AND a.attnum = dep.refobjsubid
            WHERE dep.refobjid = {Relation} AND dep.classid = 'pg_class'::regclass AND dep.deptype IN ('a', 'i')
            """, token, t.Schema, t.Table))
            sequences[Str(r[0])] = (Str(r[1]), Sequence(r, 2));

        var lines = new List<string>();
        var columns = new List<DumpColumn>();
        var sync = new List<string>();
        var create = new List<string>();
        var after = new List<string>();
        foreach (var r in await Rows(db, $"""
            SELECT a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull, pg_get_expr(d.adbin, d.adrelid),
                   a.attidentity::text, a.attgenerated::text, ty.typcategory::text, a.attislocal,
                   CASE WHEN a.attcollation <> 0 AND a.attcollation <> ty.typcollation THEN co.collname END, cn.nspname
            FROM pg_attribute a
            JOIN pg_type ty ON ty.oid = a.atttypid
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            LEFT JOIN pg_collation co ON co.oid = a.attcollation
            LEFT JOIN pg_namespace cn ON cn.oid = co.collnamespace
            WHERE a.attrelid = {Relation} AND a.attnum > 0 AND NOT a.attisdropped
            ORDER BY a.attnum
            """, token, t.Schema, t.Table))
        {
            string column = Str(r[0]), identity = Str(r[4]), generated = Str(r[5]);
            string? expr = r[3] as string;
            bool generatedColumn = generated is "s" or "v"; // v: PostgreSQL 18 virtual generated column
            columns.Add(new DumpColumn(column, generatedColumn, Str(r[6]) == "N", identity == "a"));
            sequences.TryGetValue(column, out var owned);
            if (owned.Seq is { } seq)
            {
                string target = identity is "a" or "d"
                    ? $"pg_get_serial_sequence({Lit(name)}, {Lit(column)})"
                    : Lit(Other(new TableName(seq.Schema, seq.Name)));
                // The source sequence's own position (as pg_dump); a fresh sequence already sits at START when it was never used.
                if (seq.Readable) { if (seq.Last != null) sync.Add($"SELECT setval({target}, {seq.Last}, true)"); }
                else sync.Add($"SELECT setval({target}, COALESCE(MAX({p.Quote(column)}), 1), MAX({p.Quote(column)}) IS NOT NULL) FROM {name}");
            }
            // A partition takes its columns from the parent; an inheriting child declares only its own.
            if (inherits && (partition || r[7] is false)) continue;
            var line = new StringBuilder($"  {p.Quote(column)} {Str(r[1])}");
            if (r[8] is string collation)
                line.Append(" COLLATE ").Append(Str(r[9]) == "pg_catalog" || (!qualify && Str(r[9]) == t.Schema)
                    ? p.Quote(collation) : $"{p.Quote(Str(r[9]))}.{p.Quote(collation)}");
            string options = owned.Seq is { } s ? $" ({s.Options})" : "";
            if (identity == "a") line.Append(" GENERATED ALWAYS AS IDENTITY" + options);
            else if (identity == "d") line.Append(" GENERATED BY DEFAULT AS IDENTITY" + options);
            else if (generated == "s") line.Append($" GENERATED ALWAYS AS ({expr}) STORED");
            else if (generated == "v") line.Append($" GENERATED ALWAYS AS ({expr}) VIRTUAL");
            else if (expr != null) line.Append($" DEFAULT {expr}");
            if (r[2] is true) line.Append(" NOT NULL");
            lines.Add(line.ToString());
            if (owned is ("a", { } serial))
            {
                string sequence = Other(new TableName(serial.Schema, serial.Name));
                create.Add($"CREATE SEQUENCE IF NOT EXISTS {sequence} AS {serial.Type} {serial.Options}");
                after.Add($"ALTER SEQUENCE {sequence} OWNED BY {name}.{p.Quote(column)}");
            }
        }

        var foreignKeys = new List<string>();
        foreach (var r in await Rows(db, $"""
            SELECT conname, contype::text, pg_get_constraintdef(oid), convalidated, conislocal AND conparentid = 0
            FROM pg_constraint
            WHERE conrelid = {Relation} AND contype IN ('p', 'u', 'c', 'x', 'f')
            ORDER BY CASE contype WHEN 'p' THEN 0 WHEN 'u' THEN 1 WHEN 'c' THEN 2 WHEN 'x' THEN 3 ELSE 4 END, conname
            """, token, t.Schema, t.Table))
        {
            if (inherits && r[4] is false) continue; // comes with the parent
            string constraint = $"CONSTRAINT {p.Quote(Str(r[0]))} {Str(r[2])}";
            if (Str(r[1]) == "f") foreignKeys.Add($"ALTER TABLE {name} ADD {constraint}");
            // NOT VALID is ignored inside CREATE TABLE, so the rows that break it would fail to load: add it after the data.
            else if (r[3] is false) after.Add($"ALTER TABLE {name} ADD {constraint}");
            else lines.Add("  " + constraint);
        }

        string body = $"(\n{string.Join(",\n", lines)}\n)";
        string sql = inherits && partition
            ? $"CREATE TABLE {name} PARTITION OF {Other(parents[0])}" + (lines.Count > 0 ? $" {body}" : "") + $" {bound}"
            : $"CREATE TABLE {name} " + (lines.Count > 0 ? body : "()")
              + (inherits ? $" INHERITS ({string.Join(", ", parents.Select(Other))})" : "");
        if (partitioned) sql += $" PARTITION BY {partitionKey}";
        create.Add(sql);

        foreach (var r in await Rows(db, $"""
            SELECT pg_get_indexdef(i.indexrelid), quote_ident(@v0) || '.' || quote_ident(@v1),
                   EXISTS (SELECT 1 FROM pg_inherits h WHERE h.inhrelid = i.indexrelid)
            FROM pg_index i
            WHERE i.indrelid = {Relation}
              AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conindid = i.indexrelid AND c.contype IN ('p', 'u', 'x'))
            ORDER BY i.indexrelid
            """, token, t.Schema, t.Table))
        {
            if (inherits && r[2] is true) continue; // a partition gets the parent's indexes when it is created
            // ON ONLY would leave the partitions unindexed; a plain ON builds them too and is inherited by later partitions.
            string index = Str(r[0]).Replace(" ON ONLY ", " ON ");
            after.Add(qualify ? index : Unqualified(index, Str(r[1]), name));
        }
        return new DumpTable(t, create, columns, after, sync, foreignKeys) { Partitioned = partitioned, Partitions = partitions };
    }

    /// pg_get_indexdef always names the table with its schema, whatever search_path is; drop the schema for a single-schema dump.
    private static string Unqualified(string indexDef, string qualified, string name)
    {
        foreach (string on in new[] { " ON ONLY ", " ON " })
        {
            int at = indexDef.IndexOf(on + qualified + " ", StringComparison.Ordinal);
            if (at >= 0) return indexDef[..at] + on + name + indexDef[(at + on.Length + qualified.Length)..];
        }
        return indexDef;
    }

    private static string Idempotent(string ddl) =>
        $"DO $rowpeek$ BEGIN {ddl}; EXCEPTION WHEN duplicate_object THEN NULL; END $rowpeek$";

    private static async Task<DumpExtras> PostgresExtras(DbConnection db, Profile p, string schema, bool qualify, CancellationToken token)
    {
        string Name(string n) => qualify ? $"{p.Quote(schema)}.{p.Quote(n)}" : p.Quote(n);
        var types = new List<DumpObject>();

        // Sequences that no column owns (a DEFAULT nextval('shared') needs them before the tables).
        foreach (var r in await Rows(db, $"""
            SELECT {SequenceColumns}
            FROM pg_class s JOIN pg_namespace sn ON sn.oid = s.relnamespace JOIN pg_sequence q ON q.seqrelid = s.oid
            WHERE sn.nspname = @v0 AND s.relkind = 'S'
              AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = s.oid AND d.deptype IN ('a', 'i', 'e'))
            ORDER BY s.relname
            """, token, schema))
        {
            var seq = Sequence(r, 0);
            types.Add(new DumpObject("SEQUENCE", Name(seq.Name), $"CREATE SEQUENCE IF NOT EXISTS {Name(seq.Name)} AS {seq.Type} {seq.Options}"));
            if (seq.Last != null)
                types.Add(new DumpObject("SEQUENCE", Name(seq.Name), $"SELECT setval({SqlLiteral.Text(Engine.PostgreSQL, Name(seq.Name))}, {seq.Last}, true)"));
        }

        // Enums, domains, standalone composite types and range types, each after the types it is built from.
        var rows = await Rows(db, """
            SELECT t.oid::bigint, t.typname, t.typtype::text,
              CASE t.typtype
                WHEN 'e' THEN (SELECT string_agg(quote_literal(e.enumlabel), ', ' ORDER BY e.enumsortorder) FROM pg_enum e WHERE e.enumtypid = t.oid)
                WHEN 'd' THEN format_type(t.typbasetype, t.typtypmod)
                  || COALESCE(' DEFAULT ' || pg_get_expr(t.typdefaultbin, 'pg_catalog.pg_type'::regclass), '')
                  || CASE WHEN t.typnotnull THEN ' NOT NULL' ELSE '' END
                  || COALESCE((SELECT string_agg(' CONSTRAINT ' || quote_ident(c.conname) || ' ' || pg_get_constraintdef(c.oid), '' ORDER BY c.conname)
                               FROM pg_constraint c WHERE c.contypid = t.oid AND c.contype = 'c'), '')
                WHEN 'r' THEN (SELECT 'SUBTYPE = ' || format_type(r.rngsubtype, NULL)
                                 || CASE WHEN r.rngsubdiff <> 0 THEN ', SUBTYPE_DIFF = ' || r.rngsubdiff::regproc::text ELSE '' END
                               FROM pg_range r WHERE r.rngtypid = t.oid)
                ELSE (SELECT string_agg(quote_ident(a.attname) || ' ' || format_type(a.atttypid, a.atttypmod), ', ' ORDER BY a.attnum)
                      FROM pg_attribute a WHERE a.attrelid = t.typrelid AND a.attnum > 0 AND NOT a.attisdropped)
              END,
              ARRAY(SELECT CASE WHEN u.typcategory = 'A' AND u.typelem <> 0 THEN u.typelem ELSE u.oid END::bigint
                    FROM pg_type u WHERE u.oid = t.typbasetype
                       OR u.oid IN (SELECT r.rngsubtype FROM pg_range r WHERE r.rngtypid = t.oid)
                       OR u.oid IN (SELECT a.atttypid FROM pg_attribute a WHERE t.typrelid <> 0 AND a.attrelid = t.typrelid AND a.attnum > 0))
            FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace
            WHERE n.nspname = @v0
              AND (t.typtype IN ('e', 'd', 'r') OR (t.typtype = 'c' AND (SELECT c.relkind FROM pg_class c WHERE c.oid = t.typrelid) = 'c'))
              AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_type'::regclass AND d.objid = t.oid AND d.deptype = 'e')
            ORDER BY t.typname
            """, token, schema);
        foreach (var r in TopoOrder(rows, r => Convert.ToInt64(r[0]), r => ((long[])r[4]!).AsEnumerable()))
        {
            string type = Name(Str(r[1])), def = Str(r[3]);
            string ddl = Str(r[2]) switch
            {
                "e" => $"CREATE TYPE {type} AS ENUM ({def})",
                "d" => $"CREATE DOMAIN {type} AS {def}",
                "r" => $"CREATE TYPE {type} AS RANGE ({def})",
                _ => $"CREATE TYPE {type} AS ({def})"
            };
            types.Add(new DumpObject(Str(r[2]) == "d" ? "DOMAIN" : "TYPE", type, Idempotent(ddl)));
        }

        // Views after the views they read from (pg_depend of each view's rewrite rule).
        var views = await Rows(db, """
            SELECT c.oid::bigint, c.relname, c.relkind::text, pg_get_viewdef(c.oid, true),
              ARRAY(SELECT DISTINCT d.refobjid::bigint FROM pg_rewrite rw
                    JOIN pg_depend d ON d.classid = 'pg_rewrite'::regclass AND d.objid = rw.oid AND d.refclassid = 'pg_class'::regclass
                    WHERE rw.ev_class = c.oid AND d.refobjid <> c.oid)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @v0 AND c.relkind IN ('v', 'm')
              AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e')
            ORDER BY c.oid
            """, token, schema);
        var ordered = TopoOrder(views, r => Convert.ToInt64(r[0]), r => ((long[])r[4]!).AsEnumerable())
            .Select(r =>
            {
                string kind = Str(r[2]) == "m" ? "MATERIALIZED VIEW" : "VIEW";
                return new DumpObject(kind, Name(Str(r[1])), $"CREATE {kind} {Name(Str(r[1]))} AS\n{Str(r[3]).TrimEnd().TrimEnd(';')}");
            })
            .ToList();
        return new DumpExtras(types, ordered, [], []);
    }

    private static async Task<DumpTable> MySqlTable(DbConnection db, Profile p, TableName t, bool qualify, CancellationToken token)
    {
        string create = Str((await Rows(db, $"SHOW CREATE TABLE {SchemaOps.Name(p, t)}", token))[0][1]);
        string head = "CREATE TABLE " + p.Quote(t.Table);
        if (qualify && create.StartsWith(head, StringComparison.Ordinal))
            create = "CREATE TABLE " + SchemaOps.Name(p, t) + create[head.Length..];
        var columns = (await Rows(db, "SELECT COLUMN_NAME, EXTRA FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @v0 AND TABLE_NAME = @v1 ORDER BY ORDINAL_POSITION",
                token, t.Schema, t.Table))
            .Select(r => new DumpColumn(Str(r[0]), MySqlGenerated().IsMatch(Str(r[1])))).ToList();
        return new DumpTable(t, [create], columns, [], [], []);
    }

    /// <paramref name="qualify"/> (several databases in one file): every object is named `db`.`name`, so the file needs no USE
    /// (which the importer skips by default) and each object lands in its own database.
    private static async Task<DumpExtras> MySqlExtras(DbConnection db, Profile p, string schema, bool qualify, CancellationToken token)
    {
        string Of(string name) => $"{p.Quote(schema)}.{p.Quote(name)}";
        string Name(string name) => qualify ? Of(name) : p.Quote(name);
        // Puts the database in front of the first "<what> `name`" of a SHOW CREATE text (which names routines and triggers bare).
        string Qualify(string sql, string what, string name)
        {
            if (!qualify) return sql;
            string bare = $"{what} {p.Quote(name)}";
            int at = sql.IndexOf(bare, StringComparison.OrdinalIgnoreCase);
            return at < 0 ? sql : sql[..at] + $"{what} {Of(name)}" + sql[(at + bare.Length)..];
        }

        var viewRows = new List<(string Name, string Sql)>();
        foreach (var r in await Rows(db, "SELECT TABLE_NAME FROM information_schema.VIEWS WHERE TABLE_SCHEMA = @v0 ORDER BY TABLE_NAME", token, schema))
        {
            string name = Str(r[0]);
            viewRows.Add((name, NoDefiner(Str((await SchemaObjects.ShowCreate(db, p, schema, name, "VIEW", token))[0][1]))));
        }
        var uses = await MySqlViewUsage(db, schema, token);
        var views = TopoOrder(viewRows, v => v.Name.ToLowerInvariant(),
                v => uses != null ? uses.GetValueOrDefault(v.Name.ToLowerInvariant()) ?? [] : viewRows.Where(o => o != v && ReadsFrom(v.Sql, o.Name)).Select(o => o.Name.ToLowerInvariant()))
            .Select(v => new DumpObject("VIEW", Name(v.Name), v.Sql)).ToList();

        var routines = new List<DumpObject>();
        var skipped = new List<string>();
        foreach (var r in await Rows(db, "SELECT ROUTINE_NAME, ROUTINE_TYPE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @v0 ORDER BY ROUTINE_TYPE, ROUTINE_NAME", token, schema))
        {
            string name = Str(r[0]), kind = Str(r[1]).ToUpperInvariant();
            var show = (await SchemaObjects.ShowCreate(db, p, schema, name, kind, token))[0];
            if (show[2] is { } sql)
                routines.Add(new DumpObject(kind, Name(name), Qualify(NoDefiner(Str(sql)), kind, name)) { SqlMode = Str(show[1]) });
            else skipped.Add($"{kind} {p.Quote(name)}");
        }
        var triggers = new List<DumpObject>();
        foreach (var r in await Rows(db, "SELECT TRIGGER_NAME, EVENT_OBJECT_TABLE FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @v0 ORDER BY EVENT_OBJECT_TABLE, ACTION_ORDER", token, schema))
        {
            string name = Str(r[0]), table = Str(r[1]);
            var show = (await SchemaObjects.ShowCreate(db, p, schema, name, "TRIGGER", token))[0];
            if (show[2] is { } sql)
                triggers.Add(new DumpObject("TRIGGER", Name(name), Qualify(Qualify(NoDefiner(Str(sql)), "TRIGGER", name), "ON", table))
                    { Table = table, SqlMode = Str(show[1]) });
            else skipped.Add($"TRIGGER {p.Quote(name)}");
        }
        return new DumpExtras([], views, routines, triggers) { Skipped = skipped };
    }

    /// View → the tables and views it reads (lower-case names in the same database), from VIEW_TABLE_USAGE (MySQL 8.0.13+);
    /// null where the server has no such table (MariaDB, older MySQL).
    private static async Task<Dictionary<string, HashSet<string>>?> MySqlViewUsage(DbConnection db, string schema, CancellationToken token)
    {
        try
        {
            var uses = new Dictionary<string, HashSet<string>>();
            foreach (var r in await Rows(db, "SELECT VIEW_NAME, TABLE_NAME FROM information_schema.VIEW_TABLE_USAGE WHERE VIEW_SCHEMA = @v0 AND TABLE_SCHEMA = @v0", token, schema))
            {
                string view = Str(r[0]).ToLowerInvariant();
                if (!uses.TryGetValue(view, out var set)) uses[view] = set = [];
                set.Add(Str(r[1]).ToLowerInvariant());
            }
            return uses;
        }
        catch (DbException) { return null; }
    }

    /// Fallback for servers without VIEW_TABLE_USAGE: the view text reads `name` after FROM/JOIN (optionally as `db`.`name`).
    /// Column aliases (AS `name`) do not count.
    internal static bool ReadsFrom(string sql, string name) =>
        Regex.IsMatch(sql, @"\b(?:from|join)\s+\(*\s*(?:`(?:[^`]|``)*`\.)?`" + Regex.Escape(name.Replace("`", "``")) + "`", RegexOptions.IgnoreCase);

    private static async Task<DumpTable> SqliteTable(DbConnection db, Profile p, TableName t, CancellationToken token)
    {
        var rows = await Rows(db, $"""
            SELECT type, sql FROM {p.Quote(t.Schema)}.sqlite_schema
            WHERE tbl_name = @v0 COLLATE NOCASE AND sql IS NOT NULL AND type IN ('table', 'index', 'trigger')
            ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 ELSE 2 END, name
            """, token, t.Table);
        var create = rows.Where(r => Str(r[0]) == "table").Select(r => Str(r[1])).ToList();
        var after = rows.Where(r => Str(r[0]) != "table").Select(r => Str(r[1])).ToList();
        var columns = (await Rows(db, "SELECT name, hidden FROM pragma_table_xinfo(@v0, @v1)", token, t.Table, t.Schema))
            .Select(r => new DumpColumn(Str(r[0]), Convert.ToInt64(r[1]) != 0)).ToList();
        // AUTOINCREMENT: keep the counter, so ids of deleted rows are not handed out again after import.
        var sync = new List<string>();
        string catalog = $"{p.Quote(t.Schema)}.sqlite_schema";
        if ((await Rows(db, $"SELECT 1 FROM {catalog} WHERE type = 'table' AND name = 'sqlite_sequence'", token)).Count > 0
            && (await Rows(db, $"SELECT seq FROM {p.Quote(t.Schema)}.sqlite_sequence WHERE name = @v0", token, t.Table)).FirstOrDefault() is [{ } seq])
        {
            string name = SqlLiteral.Text(Engine.SQLite, t.Table), value = Str(seq);
            sync.Add($"UPDATE sqlite_sequence SET seq = {value} WHERE name = {name}");
            sync.Add($"INSERT INTO sqlite_sequence (name, seq) SELECT {name}, {value} WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = {name})");
        }
        return new DumpTable(t, create, columns, after, sync, []);
    }

    /// SQLite tables that a virtual table (FTS, R*Tree…) keeps its data in; the virtual table recreates them itself.
    public static async Task<HashSet<string>> SqliteShadowTables(DbConnection db, Profile p, string schema, CancellationToken token)
    {
        var shadow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var r in await Rows(db, "SELECT name FROM pragma_table_list WHERE schema = @v0 AND type = 'shadow'", token, schema))
                shadow.Add(Str(r[0]));
            return shadow;
        }
        catch (DbException) { /* SQLite before 3.37: no pragma_table_list */ }
        string catalog = $"{p.Quote(schema)}.sqlite_schema";
        var virtuals = (await Rows(db, $"SELECT name FROM {catalog} WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE%'", token)).Select(r => Str(r[0])).ToList();
        foreach (var r in await Rows(db, $"SELECT name FROM {catalog} WHERE type = 'table' AND sql NOT LIKE 'CREATE VIRTUAL TABLE%'", token))
            if (virtuals.Any(v => Str(r[0]).StartsWith(v + "_", StringComparison.OrdinalIgnoreCase))) shadow.Add(Str(r[0]));
        return shadow;
    }

    private static async Task<DumpExtras> SqliteExtras(DbConnection db, Profile p, string schema, CancellationToken token)
    {
        string catalog = $"{p.Quote(schema)}.sqlite_schema";
        var views = (await Rows(db, $"SELECT name, sql FROM {catalog} WHERE type = 'view' AND sql IS NOT NULL ORDER BY rowid", token))
            .Select(r => new DumpObject("VIEW", p.Quote(Str(r[0])), Str(r[1]))).ToList();
        var triggers = (await Rows(db, $"SELECT name, sql FROM {catalog} WHERE type = 'trigger' AND sql IS NOT NULL AND tbl_name IN (SELECT name FROM {catalog} WHERE type = 'view') ORDER BY rowid", token))
            .Select(r => new DumpObject("TRIGGER", p.Quote(Str(r[0])), Str(r[1]))).ToList();
        return new DumpExtras([], views, [], triggers);
    }

    /// Items in their given order, except that each comes after the items it depends on (dependencies outside the list are
    /// ignored). A cycle falls back to the given order.
    internal static List<T> TopoOrder<T, TKey>(IEnumerable<T> items, Func<T, TKey> key, Func<T, IEnumerable<TKey>> dependsOn) where TKey : notnull
    {
        var pending = items.ToList();
        var inList = pending.Select(key).ToHashSet();
        var done = new HashSet<TKey>();
        var ordered = new List<T>(pending.Count);
        while (pending.Count > 0)
        {
            int at = pending.FindIndex(i => dependsOn(i).All(d => done.Contains(d) || !inList.Contains(d) || d.Equals(key(i))));
            if (at < 0) at = 0;
            ordered.Add(pending[at]);
            done.Add(key(pending[at]));
            pending.RemoveAt(at);
        }
        return ordered;
    }

    private static string NoDefiner(string sql) => Definer().Replace(sql, "", 1);

    private static string Str(object? value) => value switch
    {
        null => "",
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
    };

    /// Runs a catalog query; parameters are bound in order as @v0, @v1, … (TableSql.Parameter naming).
    internal static async Task<List<object?[]>> Rows(DbConnection db, string sql, CancellationToken token, params object[] args)
    {
        using var cmd = db.CreateCommand();
        foreach (var arg in args) TableSql.Parameter(cmd, arg);
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        using var reader = await cmd.ExecuteReaderAsync(token);
        var list = new List<object?[]>();
        while (await reader.ReadAsync(token))
        {
            var row = new object?[reader.FieldCount];
            for (int i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    private static async Task Exec(DbConnection db, string sql, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(token);
    }
}
