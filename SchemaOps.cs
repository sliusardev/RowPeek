using System.Data.Common;
using System.Diagnostics;

namespace RowPeek;

/// Engine-specific SQL for creating and dropping schemas and dropping or emptying tables.
internal static class SchemaOps
{
    public static readonly string[] Charsets = ["utf8mb4", "utf8mb3", "latin1"];

    private static readonly Dictionary<Engine, string[]> Protected = new()
    {
        [Engine.PostgreSQL] = ["pg_catalog", "information_schema", "pg_toast"],
        [Engine.MySQL] = ["mysql", "sys", "information_schema", "performance_schema"],
        [Engine.SQLite] = ["main", "temp"]
    };

    public static bool IsProtected(Engine engine, string schema) =>
        Protected[engine].Contains(schema, StringComparer.OrdinalIgnoreCase)
        || (engine == Engine.PostgreSQL && (schema.StartsWith("pg_temp_", StringComparison.Ordinal) || schema.StartsWith("pg_toast_temp_", StringComparison.Ordinal)));

    /// MySQL database names and SQLite aliases are case-insensitive here; PostgreSQL schema names are case-sensitive.
    public static StringComparer SchemaComparer(Engine engine) =>
        engine == Engine.PostgreSQL ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public static bool SameSchema(Engine engine, string a, string b) => SchemaComparer(engine).Equals(a, b);

    public static string Name(Profile p, TableName t) => $"{p.Quote(t.Schema)}.{p.Quote(t.Table)}";

    public static string CreateSchema(Profile p, string name, string charset = "utf8mb4") => p.Engine switch
    {
        Engine.PostgreSQL => $"CREATE SCHEMA {p.Quote(name)}",
        Engine.MySQL => $"CREATE DATABASE {p.Quote(name)} CHARACTER SET {Charset(charset)}"
                        + (charset == "utf8mb4" ? " COLLATE utf8mb4_unicode_ci" : ""),
        _ => throw new NotSupportedException("SQLite has no CREATE SCHEMA; attach a database file instead.")
    };

    private static string Charset(string charset) =>
        Charsets.Contains(charset) ? charset : throw new ArgumentException("Unknown character set", nameof(charset));

    public static string Attach(Profile p, string file, string alias)
    {
        if (file.Contains('\0')) throw new ArgumentException("File path contains a NUL character", nameof(file));
        return $"ATTACH DATABASE '{file.Replace("'", "''")}' AS {p.Quote(alias)}";
    }

    public static string DropSchema(Profile p, string schema, bool cascade) => p.Engine switch
    {
        Engine.PostgreSQL => $"DROP SCHEMA {p.Quote(schema)}" + (cascade ? " CASCADE" : ""),
        Engine.MySQL => $"DROP DATABASE {p.Quote(schema)}",
        _ => $"DETACH DATABASE {p.Quote(schema)}"
    };

    public static string DropTable(Profile p, TableName t, bool cascade) =>
        $"DROP TABLE {Name(p, t)}" + (cascade && p.Engine == Engine.PostgreSQL ? " CASCADE" : "");

    public const string MySqlKeysOff = "SET FOREIGN_KEY_CHECKS = 0", MySqlKeysOn = "SET FOREIGN_KEY_CHECKS = 1";
    private const string SqliteBegin = "BEGIN", SqliteDeferKeys = "PRAGMA defer_foreign_keys = ON", SqliteCommit = "COMMIT";

    /// Several tables at once, so foreign keys between them do not get in the way: PostgreSQL lists them in one
    /// statement; MySQL turns foreign key checks off around them (Execute turns them back on after a failure);
    /// SQLite defers the checks to the end of one transaction (Execute rolls it back after a failure).
    public static IReadOnlyList<string> DropTables(Profile p, IReadOnlyList<TableName> tables, bool cascade) =>
        Together(p, tables, t => DropTable(p, t, cascade),
            () => "DROP TABLE " + string.Join(", ", tables.Select(t => Name(p, t))) + (cascade ? " CASCADE" : ""));

    public static IReadOnlyList<string> Truncate(Profile p, IReadOnlyList<TableName> tables, bool restartIdentity) =>
        Together(p, tables, t => Truncate(p, t, restartIdentity),
            () => "TRUNCATE " + string.Join(", ", tables.Select(t => Name(p, t))) + (restartIdentity ? " RESTART IDENTITY" : ""));

    private static IReadOnlyList<string> Together(Profile p, IReadOnlyList<TableName> tables, Func<TableName, string> one, Func<string> all) =>
        tables.Count < 2 ? tables.Select(one).ToList()
        : p.Engine switch
        {
            Engine.PostgreSQL => [all()],
            Engine.MySQL => [MySqlKeysOff, .. tables.Select(one), MySqlKeysOn],
            _ => [SqliteBegin, SqliteDeferKeys, .. tables.Select(one), SqliteCommit]
        };

    public static string Truncate(Profile p, TableName t, bool restartIdentity) => p.Engine switch
    {
        Engine.PostgreSQL => $"TRUNCATE {Name(p, t)}" + (restartIdentity ? " RESTART IDENTITY" : ""),
        Engine.MySQL => $"TRUNCATE TABLE {Name(p, t)}",
        _ => $"DELETE FROM {Name(p, t)}"
    };

    /// Any: exact (one-row probe). Estimate: cheap statistics on servers, exact count on SQLite; null when unknown.
    public sealed record RowInfo(bool Any, long? Estimate);

    public static async Task<RowInfo> Rows(DbConnection db, Profile p, TableName t, CancellationToken token)
    {
        using var probe = db.CreateCommand();
        probe.CommandText = $"SELECT 1 FROM {Name(p, t)} LIMIT 1";
        bool any = await probe.ExecuteScalarAsync(token) != null;
        using var count = db.CreateCommand();
        if (p.Engine == Engine.SQLite)
            count.CommandText = $"SELECT count(*) FROM {Name(p, t)}";
        else
        {
            string schema = TableSql.Parameter(count, t.Schema).ParameterName;
            string table = TableSql.Parameter(count, t.Table).ParameterName;
            count.CommandText = p.Engine == Engine.MySQL
                ? $"SELECT TABLE_ROWS FROM information_schema.TABLES WHERE TABLE_SCHEMA = {schema} AND TABLE_NAME = {table}"
                : $"SELECT c.reltuples::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = {schema} AND c.relname = {table}";
        }
        long? estimate = await count.ExecuteScalarAsync(token) switch
        {
            null or DBNull => null,
            var v => Convert.ToInt64(v) is var n && n >= 0 ? n : null
        };
        return new RowInfo(any, Normalize(any, estimate));
    }

    /// An empty table is 0; a non-empty table never reports 0, since statistics can be stale (PG reltuples, InnoDB TABLE_ROWS).
    internal static long? Normalize(bool any, long? estimate)
    {
        if (!any) return 0;
        return estimate == 0 ? null : estimate;
    }

    /// Runs statements in order and logs each; the first failure is logged and rethrown.
    public static async Task Execute(DbConnection db, IReadOnlyList<string> statements, LogOperation op, CancellationToken token)
    {
        try { await DbWork.Run(db, () => ExecuteAll(db, statements, op, token), token); }
        catch when (statements.Count > 0 && statements[0] == SqliteBegin)
        {
            // Never leave the connection inside an open transaction.
            try
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "ROLLBACK";
                await cmd.ExecuteNonQueryAsync(CancellationToken.None);
                op.Statement("ROLLBACK", TimeSpan.Zero, null);
            }
            catch { /* the original failure is the one to report */ }
            throw;
        }
        catch when (statements.Count > 0 && statements[0] == MySqlKeysOff)
        {
            // Never leave the session with foreign key checks off.
            try
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = MySqlKeysOn;
                await cmd.ExecuteNonQueryAsync(CancellationToken.None);
                op.Statement(MySqlKeysOn, TimeSpan.Zero, null);
            }
            catch { /* the original failure is the one to report */ }
            throw;
        }
    }

    private static async Task ExecuteAll(DbConnection db, IReadOnlyList<string> statements, LogOperation op, CancellationToken token)
    {
        foreach (var sql in statements)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            var clock = Stopwatch.StartNew();
            try
            {
                int rows = await cmd.ExecuteNonQueryAsync(token);
                op.Statement(sql, clock.Elapsed, rows >= 0 ? rows : null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                op.Error(ex.Message, sql);
                throw;
            }
        }
    }
}
