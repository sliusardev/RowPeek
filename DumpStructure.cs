using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

internal sealed record DumpColumn(string Name, bool Generated, bool Numeric = false, bool IdentityAlways = false);
internal sealed record DumpObject(string Kind, string Name, string Sql);
internal sealed record DumpTable(TableName Name, IReadOnlyList<string> Create, IReadOnlyList<DumpColumn> Columns,
    IReadOnlyList<string> AfterData, IReadOnlyList<string> SyncSequences, IReadOnlyList<string> ForeignKeys);
internal sealed record DumpExtras(IReadOnlyList<DumpObject> Types, IReadOnlyList<DumpObject> Views,
    IReadOnlyList<DumpObject> Routines, IReadOnlyList<DumpObject> Triggers)
{
    public static readonly DumpExtras None = new([], [], [], []);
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
                await PreparePostgres(db, p, singleSchema, token); // Task 9
                break;
        }
    }

    public static Task<DumpTable> Table(DbConnection db, Profile p, TableName t, bool qualify, CancellationToken token) => p.Engine switch
    {
        Engine.MySQL => MySqlTable(db, p, t, qualify, token),
        Engine.SQLite => SqliteTable(db, p, t, token),
        _ => PostgresTable(db, p, t, qualify, token)
    };

    public static Task<DumpExtras> Extras(DbConnection db, Profile p, string schema, bool qualify, CancellationToken token) => p.Engine switch
    {
        Engine.MySQL => MySqlExtras(db, p, schema, token),
        Engine.SQLite => SqliteExtras(db, p, schema, token),
        _ => PostgresExtras(db, p, schema, qualify, token)
    };

    // Task 9 replaces these three.
    private static Task PreparePostgres(DbConnection db, Profile p, string? schema, CancellationToken token) => throw new NotImplementedException();
    private static Task<DumpTable> PostgresTable(DbConnection db, Profile p, TableName t, bool qualify, CancellationToken token) => throw new NotImplementedException();
    private static Task<DumpExtras> PostgresExtras(DbConnection db, Profile p, string schema, bool qualify, CancellationToken token) => throw new NotImplementedException();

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

    private static async Task<DumpExtras> MySqlExtras(DbConnection db, Profile p, string schema, CancellationToken token)
    {
        string Of(string name) => $"{p.Quote(schema)}.{p.Quote(name)}";
        var views = new List<DumpObject>();
        foreach (var r in await Rows(db, "SELECT TABLE_NAME FROM information_schema.VIEWS WHERE TABLE_SCHEMA = @v0 ORDER BY TABLE_NAME", token, schema))
        {
            string name = Str(r[0]);
            views.Add(new DumpObject("VIEW", p.Quote(name), NoDefiner(Str((await Rows(db, $"SHOW CREATE VIEW {Of(name)}", token))[0][1]))));
        }
        var routines = new List<DumpObject>();
        foreach (var r in await Rows(db, "SELECT ROUTINE_NAME, ROUTINE_TYPE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @v0 ORDER BY ROUTINE_TYPE, ROUTINE_NAME", token, schema))
        {
            string name = Str(r[0]), kind = Str(r[1]).ToUpperInvariant();
            if ((await Rows(db, $"SHOW CREATE {kind} {Of(name)}", token))[0][2] is { } sql)
                routines.Add(new DumpObject(kind, p.Quote(name), NoDefiner(Str(sql))));
        }
        var triggers = new List<DumpObject>();
        foreach (var r in await Rows(db, "SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @v0 ORDER BY EVENT_OBJECT_TABLE, ACTION_ORDER", token, schema))
        {
            string name = Str(r[0]);
            if ((await Rows(db, $"SHOW CREATE TRIGGER {Of(name)}", token))[0][2] is { } sql)
                triggers.Add(new DumpObject("TRIGGER", p.Quote(name), NoDefiner(Str(sql))));
        }
        return new DumpExtras([], DependencyOrder(views), routines, triggers);
    }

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
        return new DumpTable(t, create, columns, after, [], []);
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

    /// Views that mention another view come after it (by quoted name), so the file creates them in a working order.
    private static List<DumpObject> DependencyOrder(List<DumpObject> views)
    {
        var pending = views.ToList();
        var ordered = new List<DumpObject>();
        while (pending.Count > 0)
        {
            var next = pending.FirstOrDefault(v => !pending.Any(o => o != v && v.Sql.Contains(o.Name, StringComparison.OrdinalIgnoreCase))) ?? pending[0];
            ordered.Add(next);
            pending.Remove(next);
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
    private static async Task<List<object?[]>> Rows(DbConnection db, string sql, CancellationToken token, params object[] args)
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
