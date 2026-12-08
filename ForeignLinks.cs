using System.Data.Common;
using System.Globalization;

namespace RowPeek;

/// A foreign key: <see cref="ChildColumns"/> of <see cref="Child"/> point at <see cref="ParentColumns"/> of <see cref="Parent"/>.
internal sealed record ForeignLink(string Name, TableName Child, IReadOnlyList<string> ChildColumns, TableName Parent,
    IReadOnlyList<string> ParentColumns);

internal static class ForeignLinks
{
    /// The foreign keys of the table (it is the child) and those pointing at it (it is the parent), for row navigation.
    public static async Task<IReadOnlyList<ForeignLink>> Load(DbConnection db, Profile p, TableName t, CancellationToken token)
    {
        var links = p.Engine switch
        {
            Engine.MySQL => Group(await DumpStructure.Rows(db, """
                SELECT CONSTRAINT_NAME, TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME, REFERENCED_TABLE_SCHEMA, REFERENCED_TABLE_NAME, REFERENCED_COLUMN_NAME
                FROM information_schema.KEY_COLUMN_USAGE
                WHERE REFERENCED_TABLE_NAME IS NOT NULL
                  AND ((TABLE_SCHEMA = @v0 AND TABLE_NAME = @v1) OR (REFERENCED_TABLE_SCHEMA = @v0 AND REFERENCED_TABLE_NAME = @v1))
                ORDER BY TABLE_SCHEMA, TABLE_NAME, CONSTRAINT_NAME, ORDINAL_POSITION
                """, token, t.Schema, t.Table)),
            // conparentid = 0 leaves out the copies a partitioned table gives each partition.
            Engine.PostgreSQL => Group(await DumpStructure.Rows(db, """
                SELECT k.conname, cn.nspname, cc.relname, ca.attname, pn.nspname, pc.relname, pa.attname
                FROM pg_constraint k
                CROSS JOIN LATERAL unnest(k.conkey, k.confkey) WITH ORDINALITY u(child, parent, o)
                JOIN pg_class cc ON cc.oid = k.conrelid JOIN pg_namespace cn ON cn.oid = cc.relnamespace
                JOIN pg_attribute ca ON ca.attrelid = k.conrelid AND ca.attnum = u.child
                JOIN pg_class pc ON pc.oid = k.confrelid JOIN pg_namespace pn ON pn.oid = pc.relnamespace
                JOIN pg_attribute pa ON pa.attrelid = k.confrelid AND pa.attnum = u.parent
                WHERE k.contype = 'f' AND k.conparentid = 0
                  AND ((cn.nspname = @v0 AND cc.relname = @v1) OR (pn.nspname = @v0 AND pc.relname = @v1))
                ORDER BY cn.nspname, cc.relname, k.conname, u.o
                """, token, t.Schema, t.Table)),
            _ => await Sqlite(db, p, t, token)
        };
        return links;
    }

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    /// Rows of (name, child schema, child table, child column, parent schema, parent table, parent column).
    private static List<ForeignLink> Group(IEnumerable<object?[]> rows) => rows
        .GroupBy(r => (Text(r[0]), Text(r[1]), Text(r[2])))
        .Select(g => new ForeignLink(g.Key.Item1, new TableName(g.Key.Item2, g.Key.Item3), g.Select(r => Text(r[3])).ToList(),
            new TableName(Text(g.First()[4]), Text(g.First()[5])), g.Select(r => Text(r[6])).ToList()))
        .ToList();

    /// SQLite keeps foreign keys per table, so every table of the schema is read; parent names are matched without case,
    /// as SQLite does, and a key without parent columns points at the parent's primary key.
    private static async Task<List<ForeignLink>> Sqlite(DbConnection db, Profile p, TableName t, CancellationToken token)
    {
        string master = p.Quote(t.Schema) + ".sqlite_master";
        var rows = await DumpStructure.Rows(db, $"""
            SELECT m.name, f.id, coalesce(pm.name, f."table"), f."from", f."to"
            FROM {master} m JOIN pragma_foreign_key_list(m.name, @v0) f
            LEFT JOIN {master} pm ON pm.type = 'table' AND pm.name = f."table" COLLATE NOCASE
            WHERE m.type = 'table' ORDER BY m.name, f.id, f.seq
            """, token, t.Schema);
        var links = new List<ForeignLink>();
        foreach (var g in rows.GroupBy(r => (Text(r[0]), Convert.ToInt64(r[1], CultureInfo.InvariantCulture))))
        {
            string child = g.Key.Item1, parent = Text(g.First()[2]);
            if (!Same(child, t.Table) && !Same(parent, t.Table)) continue;
            var from = g.Select(r => Text(r[3])).ToList();
            var to = g.Select(r => r[4] == null ? "" : Text(r[4])).ToList();
            if (to.Any(x => x.Length == 0))
                to = (await DumpStructure.Rows(db, "SELECT name FROM pragma_table_info(@v0, @v1) WHERE pk > 0 ORDER BY pk", token, parent, t.Schema))
                    .Select(c => Text(c[0])).ToList();
            links.Add(new ForeignLink($"{child}_{string.Join("_", from)}_fkey", new TableName(t.Schema, child), from,
                new TableName(t.Schema, parent), to));
        }
        return links;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
