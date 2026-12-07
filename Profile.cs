using System.Data.Common;
using Microsoft.Data.Sqlite;
using System.Text.Json.Serialization;
using MySqlConnector;
using Npgsql;

namespace RowPeek;

internal enum Engine { MySQL, PostgreSQL, SQLite }

internal sealed record Profile(Guid Id, string Name, Engine Engine, string Host, int Port, string User, string Database, bool Remote,
    bool VerifyServer = true)
{
    [JsonIgnore] public string Password { get; set; } = "";
    [JsonIgnore] public string Endpoint => Engine == Engine.SQLite ? Database : $"{Host}:{Port}/{Database}";
    public override string ToString() => Name;

    /// <paramref name="bulk"/>: a connection for dump import/export — no command timeout, MySQL user variables allowed.
    public DbConnection CreateConnection(bool bulk = false)
    {
        if (Engine == Engine.SQLite)
            return new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Database, Mode = SqliteOpenMode.ReadWrite,
                Pooling = !bulk, DefaultTimeout = bulk ? 0 : 30
            }.ToString());

        if (Engine == Engine.MySQL)
        {
            var options = new MySqlConnectionStringBuilder
            {
                Server = Host, Port = checked((uint)Port), UserID = User,
                Password = Password, Database = Database, ConnectionTimeout = 5,
                // Found rows (not changed rows) keep the one-row conflict check valid when a value is set to itself.
                UseAffectedRows = false,
                // Legacy MySQL/MariaDB data may hold 0000-00-00; read it as MySqlDateTime instead of failing the page.
                AllowZeroDateTime = true
            };
            if (bulk)
            {
                options.AllowUserVariables = true; // dumps use SET @OLD_…=@@…
                options.DefaultCommandTimeout = 0;
                // Export reads values as stored: TINYINT(1) = 5 stays 5 (not true), CHAR(36) stays text (not a lower-case Guid).
                options.TreatTinyAsBoolean = false;
                options.GuidFormat = MySqlGuidFormat.None;
            }
            if (Remote) options.SslMode = VerifyServer ? MySqlSslMode.VerifyFull : MySqlSslMode.Required;
            return new MySqlConnection(options.ConnectionString);
        }

        var pg = new NpgsqlConnectionStringBuilder
        {
            Host = Host, Port = Port, Username = User, Database = Database, Timeout = 5
        };
        if (bulk) pg.CommandTimeout = 0;
        if (Remote) pg.SslMode = VerifyServer ? SslMode.VerifyFull : SslMode.Require;
        if (Password.Length > 0)
            pg.Password = Password;
        return new NpgsqlConnection(pg.ConnectionString);
    }

    public async Task<List<TableName>> Tables(DbConnection db, CancellationToken token)
    {
        var result = new List<TableName>();
        using var cmd = db.CreateCommand();
        if (Engine == Engine.SQLite)
        {
            cmd.CommandText = "SELECT name FROM pragma_database_list WHERE name <> 'temp' ORDER BY seq";
            var schemas = new List<string>();
            using (var reader = await cmd.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token)) schemas.Add(reader.GetString(0));
            foreach (var schema in schemas)
            {
                using var list = db.CreateCommand();
                list.CommandText = $"SELECT name FROM {Quote(schema)}.sqlite_schema WHERE type = 'table' AND name NOT GLOB 'sqlite_*' ORDER BY name";
                using var reader = await list.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) result.Add(new TableName(schema, reader.GetString(0)));
            }
            return result;
        }
        cmd.CommandText = """
            SELECT table_schema, table_name FROM information_schema.tables
            WHERE table_type = 'BASE TABLE'
              AND table_schema NOT IN ('information_schema','pg_catalog','performance_schema','mysql','sys')
            ORDER BY table_schema, table_name
            """;
        using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                string schema = reader.GetString(0);
                if (Engine == Engine.MySQL && Database.Length > 0 && !schema.Equals(Database, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new TableName(schema, reader.GetString(1)));
            }
        return result;
    }

    public async Task<List<string>> Schemas(DbConnection db, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = Engine switch
        {
            Engine.SQLite => "SELECT name FROM pragma_database_list WHERE name <> 'temp' ORDER BY seq",
            Engine.MySQL => "SELECT schema_name FROM information_schema.schemata ORDER BY schema_name",
            _ => "SELECT nspname FROM pg_namespace WHERE nspname NOT LIKE 'pg\\_%' AND nspname <> 'information_schema' ORDER BY nspname"
        };
        var result = new List<string>();
        using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            string name = reader.GetString(0);
            if (Engine == Engine.MySQL && (SchemaOps.IsProtected(Engine, name)
                || Database.Length > 0 && !name.Equals(Database, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(name);
        }
        return result;
    }

    /// True when the server rejected the login and a (different) password may help.
    public static bool IsAuthFailure(Exception ex) => ex switch
    {
        MySqlException my => my.ErrorCode == MySqlErrorCode.AccessDenied,
        PostgresException pg => pg.SqlState is "28P01" or "28000",
        NpgsqlException np => np.Message.Contains("password", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public string Quote(string identifier)
    {
        string delimiter = Engine == Engine.MySQL ? "`" : "\"";
        return delimiter + identifier.Replace(delimiter, delimiter + delimiter) + delimiter;
    }
}
