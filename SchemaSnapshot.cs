using System.Data.Common;

namespace RowPeek;

internal sealed record CompareOptions(bool Indexes = true, bool ForeignKeys = true, bool Checks = true,
    bool Views = true, bool Routines = true, bool Triggers = true, bool Sequences = true,
    bool IgnoreOrder = true, bool IgnoreComments = false, bool IgnoreCollations = false, bool ByDefinition = false)
{
    internal bool Includes(string kind) => kind switch
    {
        "views" or "materialized views" => Views,
        "functions" or "procedures" => Routines,
        "triggers" => Triggers,
        "sequences" => Sequences,
        _ => false
    };
}

internal sealed record SchemaSnapshot(Profile Profile, string Schema)
{
    internal Dictionary<string, TableStructure> Tables { get; } = [];
    internal Dictionary<SchemaObject, string> Objects { get; } = [];

    internal static async Task<SchemaSnapshot> Read(DbConnection db, Profile p, string schema, CompareOptions options,
        CancellationToken token, LogOperation? op = null)
    {
        var result = new SchemaSnapshot(p, schema);
        var comparer = SchemaOps.SchemaComparer(p.Engine);
        var tables = (await p.Tables(db, token)).Where(t => comparer.Equals(schema, t.Schema)).ToList();
        var objects = new List<SchemaObject>();
        foreach (var kind in SchemaObjects.Kinds.Where(options.Includes))
            objects.AddRange(await SchemaObjects.List(db, p, schema, kind, token));
        if (objects.Any(o => o.Kind == "sequences"))
        {
            var owned = await DumpStructure.Rows(db, """
                SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                JOIN pg_depend d ON d.objid=c.oid AND d.classid='pg_class'::regclass
                WHERE n.nspname=@v0 AND c.relkind='S' AND d.deptype IN ('a','i')
                """, token, schema);
            objects.RemoveAll(o => o.Kind == "sequences" && owned.Any(r => Equals(r[0], o.Name)));
        }
        int count = tables.Count + objects.Count;
        void Progress(string name) => op?.Report((result.Tables.Count + result.Objects.Count) / (double)count, name);
        foreach (var t in tables)
        {
            Progress(t.Table);
            result.Tables[t.Table] = await TableStructure.Load(db, p, t, token);
        }
        // PostgreSQL leaves names on the search_path unqualified in view and trigger definitions. With an empty path every
        // name carries its schema: a schema on the path compares like any other, and the script cannot bind to the wrong one.
        string? path = null;
        if (p.Engine == Engine.PostgreSQL && objects.Count > 0)
            path = (string)(await DumpStructure.Rows(db, "SELECT current_setting('search_path')", token))[0][0]!;
        try
        {
            if (path != null) await DumpStructure.Rows(db, "SELECT set_config('search_path', '', false)", token);
            foreach (var o in objects)
            {
                Progress(o.Label);
                result.Objects[o] = await SchemaObjects.Ddl(db, p, o, token, metadataOnly: true);
            }
        }
        finally
        {
            if (path != null) await DumpStructure.Rows(db, "SELECT set_config('search_path', @v0, false)", CancellationToken.None, path);
        }
        return result;
    }
}
