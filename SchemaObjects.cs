using System.Data.Common;
using static RowPeek.DumpStructure;

namespace RowPeek;

internal sealed record SchemaObject(string Kind, string Schema, string Name, string? Signature = null, string? Table = null, bool Aggregate = false)
{
    public bool View => Kind is "views" or "materialized views";
    public string Label => Signature != null ? $"{Name}({Signature})" : Table == null ? Name : $"{Name} · {Table}";
}

internal static class SchemaObjects
{
    internal static readonly string[] Kinds = ["views", "materialized views", "functions", "procedures", "triggers", "sequences", "events"];

    private static string Keyword(string kind) => Kinds.Contains(kind)
        ? kind[..^1].ToUpperInvariant() : throw new ArgumentException(nameof(kind));

    private sealed record Source(string From, string Name, string Signature = "NULL", string Table = "NULL", string Owner = "n.nspname");

    private static Source? Catalog(Profile p, string schema, string kind)
    {
        string type = Keyword(kind);
        if (p.Engine == Engine.SQLite)
            return kind is "views" or "triggers"
                ? new($"{p.Quote(schema)}.sqlite_schema WHERE type = '{type.ToLowerInvariant()}'", "name", "NULL", kind == "triggers" ? "tbl_name" : "NULL")
                : null;
        if (p.Engine == Engine.MySQL)
            return kind switch
            {
                "views" => new("information_schema.VIEWS WHERE TABLE_SCHEMA = @v0", "TABLE_NAME", Owner: "TABLE_SCHEMA"),
                "functions" or "procedures" => new($"information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @v0 AND ROUTINE_TYPE = '{type}'", "ROUTINE_NAME", Owner: "ROUTINE_SCHEMA"),
                "triggers" => new("information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @v0", "TRIGGER_NAME", "NULL", "EVENT_OBJECT_TABLE", "TRIGGER_SCHEMA"),
                "events" => new("information_schema.EVENTS WHERE EVENT_SCHEMA = @v0", "EVENT_NAME", Owner: "EVENT_SCHEMA"),
                _ => null
            };

        string Pg(string catalog, string condition, string join = "", string ns = "x.relnamespace") =>
            $"""
            {catalog} x {join} JOIN pg_namespace n ON n.oid = {ns}
            WHERE n.nspname = @v0 AND {condition}
              AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = '{catalog}'::regclass AND d.objid = x.oid AND d.deptype = 'e')
            """;
        return kind switch
        {
            "views" => new(Pg("pg_class", "x.relkind = 'v'"), "x.relname"),
            "materialized views" => new(Pg("pg_class", "x.relkind = 'm'"), "x.relname"),
            "sequences" => new(Pg("pg_class", "x.relkind = 'S'"), "x.relname"),
            "functions" or "procedures" => new(Pg("pg_proc", kind == "functions" ? "x.prokind IN ('f','a','w')" : "x.prokind = 'p'", ns: "x.pronamespace"),
                "x.proname", "pg_get_function_identity_arguments(x.oid)"),
            "triggers" => new(Pg("pg_trigger", "NOT x.tgisinternal", "JOIN pg_class c ON c.oid = x.tgrelid", "c.relnamespace"),
                "x.tgname", "NULL", "c.relname"),
            _ => null
        };
    }

    /// The object counts of every schema: one catalog query on a server, one per attached file on SQLite.
    public static async Task<Dictionary<string, Dictionary<string, int>>> Counts(DbConnection db, Profile p, IReadOnlyList<string> schemas,
        CancellationToken token)
    {
        var result = new Dictionary<string, Dictionary<string, int>>(SchemaOps.SchemaComparer(p.Engine));
        foreach (string schema in schemas) result[schema] = [];
        if (schemas.Count == 0) return result;
        if (p.Engine == Engine.SQLite)
        {
            foreach (string schema in schemas) result[schema] = await Counts(db, p, schema, token);
            return result;
        }
        string names = string.Join(", ", schemas.Select((_, i) => "@v" + i));
        var queries = from kind in Kinds
                      let source = Catalog(p, "", kind)
                      where source != null
                      select $"SELECT {source.Owner}, '{kind}', count(*) FROM {source.From.Replace("= @v0", $"IN ({names})")} GROUP BY {source.Owner}";
        foreach (var r in await Rows(db, string.Join(" UNION ALL ", queries), token, schemas.ToArray<object>()))
            if (result.TryGetValue(Convert.ToString(r[0])!, out var counts) && Convert.ToInt64(r[2]) > 0)
                counts[(string)r[1]!] = Convert.ToInt32(r[2]);
        return result;
    }

    public static async Task<Dictionary<string, int>> Counts(DbConnection db, Profile p, string schema, CancellationToken token)
    {
        var queries = from kind in Kinds
                      let source = Catalog(p, schema, kind)
                      where source != null
                      select $"SELECT '{kind}', count(*) FROM {source.From}";
        var rows = await Rows(db, string.Join(" UNION ALL ", queries), token, p.Engine == Engine.SQLite ? [] : [schema]);
        return rows.Where(r => Convert.ToInt64(r[1]) > 0).ToDictionary(r => (string)r[0]!, r => Convert.ToInt32(r[1]));
    }

    public static async Task<IReadOnlyList<SchemaObject>> List(DbConnection db, Profile p, string schema, string kind, CancellationToken token)
    {
        if (Catalog(p, schema, kind) is not { } src) return [];
        string aggregate = p.Engine == Engine.PostgreSQL && kind == "functions" ? "x.prokind = 'a'" : "NULL";
        var rows = await Rows(db, $"SELECT {src.Name}, {src.Signature}, {src.Table}, {aggregate} FROM {src.From} ORDER BY 1,2,3",
            token, p.Engine == Engine.SQLite ? [] : [schema]);
        return rows.Select(r => new SchemaObject(kind, schema, (string)r[0]!, r[1] as string, r[2] as string, r[3] is true)).ToList();
    }

    internal static Task<List<object?[]>> ShowCreate(DbConnection db, Profile p, string schema, string name, string type, CancellationToken token)
    {
        if (type is not ("VIEW" or "TRIGGER" or "FUNCTION" or "PROCEDURE" or "EVENT")) throw new ArgumentException(nameof(type));
        return Rows(db, $"SHOW CREATE {type} {SchemaOps.Name(p, new(schema, name))}", token);
    }

    private static string Name(Profile p, SchemaObject o) => SchemaOps.Name(p, new(o.Schema, o.Name));

    public static async Task<string> Ddl(DbConnection db, Profile p, SchemaObject o, CancellationToken token, bool metadataOnly = false)
    {
        string type = Keyword(o.Kind), name = Name(p, o);
        if (p.Engine == Engine.SQLite)
            return (string)(await Rows(db, $"SELECT sql FROM {p.Quote(o.Schema)}.sqlite_schema WHERE type = @v0 AND name = @v1",
                token, type.ToLowerInvariant(), o.Name)).Single()[0]!;
        if (p.Engine == Engine.MySQL)
        {
            var row = (await ShowCreate(db, p, o.Schema, o.Name, type, token)).Single();
            return row[o.Kind switch { "views" => 1, "events" => 3, _ => 2 }] as string
                ?? throw new InvalidOperationException(Lang.T("Definition unavailable."));
        }
        if (o.Kind == "sequences")
        {
            var seq = (await Rows(db, $"""
                SELECT {(metadataOnly ? SequenceDefinition : SequenceColumns)}
                FROM pg_class s JOIN pg_namespace sn ON sn.oid = s.relnamespace JOIN pg_sequence q ON q.seqrelid = s.oid
                WHERE sn.nspname = @v0 AND s.relname = @v1
                """, token, o.Schema, o.Name)).Single();
            return $"CREATE SEQUENCE {name} AS {seq[2]} {seq[3]};" + (metadataOnly || seq[5] == null ? "" : $"\n-- last_value = {seq[5]}");
        }
        var src = Catalog(p, o.Schema, o.Kind)!;
        if (o.Aggregate)
        {
            var row = (await Rows(db, $"""
                SELECT a.aggtransfn::regproc::text, format_type(a.aggtranstype, NULL),
                       NULLIF(a.aggfinalfn, 0)::regproc::text, quote_literal(a.agginitval)
                FROM pg_aggregate a JOIN pg_proc x ON x.oid = a.aggfnoid JOIN pg_namespace n ON n.oid = x.pronamespace
                WHERE n.nspname = @v0 AND x.proname = @v1 AND pg_get_function_identity_arguments(x.oid) = @v2
                """, token, o.Schema, o.Name, o.Signature!)).Single();
            return $"CREATE AGGREGATE {name}({o.Signature}) (SFUNC = {row[0]}, STYPE = {row[1]}"
                + (row[2] == null ? "" : $", FINALFUNC = {row[2]}") + (row[3] == null ? "" : $", INITCOND = {row[3]}") + ")";
        }
        string expression = o.View ? "pg_get_viewdef(x.oid, true)" : o.Table != null ? "pg_get_triggerdef(x.oid, true)" :
            "CASE WHEN x.prokind <> 'a' THEN pg_get_functiondef(x.oid) END";
        string filter = o.Table != null ? $" AND {src.Table} = @v2" : o.Signature != null ? $" AND {src.Signature} = @v2" : "";
        var args = new List<object> { o.Schema, o.Name };
        if ((o.Table ?? o.Signature) is string extra) args.Add(extra);
        var sql = (await Rows(db, $"SELECT {expression} FROM {src.From} AND {src.Name} = @v1{filter}", token, args.ToArray())).Single()[0] as string;
        if (sql == null) throw new InvalidOperationException(Lang.T("Definition unavailable."));
        return o.View ? $"CREATE {type} {name} AS\n{sql}" : sql;
    }

    internal static async Task<DumpExtras> ForConsole(DbConnection db, Profile p, string schema, DumpExtras extras, CancellationToken token)
    {
        string[] kinds = p.Engine switch
        {
            Engine.PostgreSQL => ["functions", "procedures", "triggers"],
            Engine.MySQL => ["events"],
            _ => []
        };
        var routines = extras.Routines.ToList();
        var triggers = extras.Triggers.ToList();
        foreach (string kind in kinds)
            foreach (var obj in await List(db, p, schema, kind, token))
            {
                var sql = await Ddl(db, p, obj, token);
                var target = kind is "triggers" or "events" ? triggers : routines;
                target.Add(new DumpObject(Keyword(kind), Name(p, obj), sql));
            }
        return extras with { Routines = routines, Triggers = triggers };
    }

    public static string DropSql(Profile p, SchemaObject o)
    {
        if (p.Engine == Engine.PostgreSQL && o.Table != null)
            return $"DROP TRIGGER {p.Quote(o.Name)} ON {SchemaOps.Name(p, new(o.Schema, o.Table))}";
        return $"DROP {(o.Aggregate ? "AGGREGATE" : Keyword(o.Kind))} {Name(p, o)}" + (o.Signature == null ? "" : $"({o.Signature})");
    }

    public static string RefreshSql(Profile p, SchemaObject o) => $"REFRESH MATERIALIZED VIEW {Name(p, o)}";
    public static string ResetSql(Profile p, SchemaObject o, long value) => FormattableString.Invariant($"ALTER SEQUENCE {Name(p, o)} RESTART WITH {value}");
}
