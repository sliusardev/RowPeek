using System.Data.Common;
using Microsoft.Data.Sqlite;
using System.Text.Json.Serialization;
using MySqlConnector;
using Npgsql;

namespace RowPeek;

internal enum Engine { MySQL, PostgreSQL, SQLite }

internal sealed record Profile(Guid Id, string Name, Engine Engine, string Host, int Port, string User, string Database, bool Remote)
{
    [JsonIgnore] public string Password { get; set; } = "";
    [JsonIgnore] public string Endpoint => Engine == Engine.SQLite ? Database : $"{Host}:{Port}/{Database}";
    public override string ToString() => Name;

    public DbConnection CreateConnection()
    {
        if (Engine == Engine.SQLite)
            return new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Database, Mode = SqliteOpenMode.ReadWrite
            }.ToString());

        if (Engine == Engine.MySQL)
        {
            var options = new MySqlConnectionStringBuilder
            {
                Server = Host, Port = checked((uint)Port), UserID = User,
                Password = Password, Database = Database, ConnectionTimeout = 5
            };
            if (Remote) options.SslMode = MySqlSslMode.VerifyFull;
            return new MySqlConnection(options.ConnectionString);
        }

        var pg = new NpgsqlConnectionStringBuilder
        {
            Host = Host, Port = Port, Username = User, Database = Database, Timeout = 5
        };
        if (Remote) pg.SslMode = SslMode.VerifyFull;
        if (Password.Length > 0)
            pg.Password = Password;
        return new NpgsqlConnection(pg.ConnectionString);
    }

    public string TablesQuery => Engine == Engine.SQLite
        ? "SELECT 'main', name FROM main.sqlite_schema WHERE type = 'table' AND name NOT GLOB 'sqlite_*' ORDER BY name"
        : """
        SELECT table_schema, table_name FROM information_schema.tables
        WHERE table_type = 'BASE TABLE'
          AND table_schema NOT IN ('information_schema','pg_catalog','performance_schema','mysql','sys')
        ORDER BY table_schema, table_name
        """;

    public string Quote(string identifier)
    {
        string delimiter = Engine == Engine.MySQL ? "`" : "\"";
        return delimiter + identifier.Replace(delimiter, delimiter + delimiter) + delimiter;
    }
}
