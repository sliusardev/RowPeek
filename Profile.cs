using System.Data.Common;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.Sqlite;
using System.Text.Json.Serialization;
using MySqlConnector;
using Npgsql;

namespace RowPeek;

internal enum Engine { MySQL, PostgreSQL, SQLite }

/// A label colour for a connection (red for production, say), shown in the tree, the title bar and its tabs.
[JsonConverter(typeof(JsonStringEnumConverter<ConnectionColor>))]
internal enum ConnectionColor { None, Red, Orange, Yellow, Green, Blue, Purple, Gray }

/// An SSH server the database is reached through. <paramref name="Fingerprint"/> is the server's host key (SHA-256),
/// remembered on the first connection and checked on every later one.
internal sealed record SshSettings(string Host, int Port, string User, string? KeyFile, string? Fingerprint = null);

internal sealed record Profile(Guid Id, string Name, Engine Engine, string Host, int Port, string User, string Database, bool Remote,
    bool VerifyServer = true, bool ReadOnly = false, IReadOnlyList<string>? ReadOnlySchemas = null, SshSettings? Ssh = null,
    bool SavePassword = false, ConnectionColor Color = ConnectionColor.None,
    int ConnectTimeout = Profile.DefaultConnectTimeout, int QueryTimeout = 0, IReadOnlyDictionary<string, string>? DriverParameters = null,
    bool NoHistory = false, DeploymentTier Tier = DeploymentTier.None, SafeMode? Safety = null,
    string? TlsCa = null, string? TlsCert = null, string? TlsKey = null)
{
    /// Seconds to wait for the server (and the SSH server) to answer before giving up.
    public const int DefaultConnectTimeout = 15;
    [JsonIgnore] public SafeMode EffectiveSafety => Safety ?? DefaultSafety(Tier);
    internal static SafeMode DefaultSafety(DeploymentTier tier) => tier == DeploymentTier.Production ? SafeMode.ConfirmChanges : SafeMode.Off;

    /// The SSH password or private key passphrase; kept in the system store only when <see cref="SavePassword"/> is set.
    [JsonIgnore] public string SshPassword { get; set; } = "";
    /// While an SSH tunnel is open: its local port, which connections use instead of Host:Port.
    [JsonIgnore] public int? TunnelPort { get; set; }

    /// Whether RowPeek refuses changes here: the whole connection, or one database/schema marked read-only.
    public bool IsReadOnly(string? schema) => ReadOnly
        || schema != null && (ReadOnlySchemas ?? []).Contains(schema, SchemaOps.SchemaComparer(Engine));

    /// The same profile with one database/schema marked (or no longer marked) read-only.
    public Profile WithSchemaReadOnly(string schema, bool readOnly)
    {
        var comparer = SchemaOps.SchemaComparer(Engine);
        var list = (ReadOnlySchemas ?? []).Where(x => !comparer.Equals(x, schema)).ToList();
        if (readOnly) list.Add(schema);
        return this with { ReadOnlySchemas = list.Count == 0 ? null : list };
    }

    /// Creates and opens a connection off the UI thread: SQLite opens its file synchronously, and a file on an
    /// unreachable network share blocks for a long time. Cancelling returns at once; a late open is then thrown away.
    public async Task<DbConnection> Connect(CancellationToken token, bool bulk = false)
    {
        var db = CreateConnection(bulk);
        var opening = Task.Run(() => Open(db, token));
        try { await opening.WaitAsync(token); }
        catch (OperationCanceledException) when (!opening.IsCompleted)
        {
            _ = opening.ContinueWith(_ => db.Dispose(), TaskScheduler.Default);
            throw;
        }
        catch { db.Dispose(); throw; }
        return db;
    }

    /// Opens a connection made by <see cref="CreateConnection"/>; a read-only profile also makes the session
    /// read-only on the server, so even SQL typed in the console cannot change data.
    public async Task Open(DbConnection db, CancellationToken token)
    {
        try { await db.OpenAsync(token); }
        catch (Exception ex) when (Remote && VerifyServer && TlsCa != null &&
            ex.GetBaseException() is System.Security.Authentication.AuthenticationException)
        {
            throw new InvalidOperationException(await TlsDiagnosis.Describe(this, token), ex);
        }
        catch (Exception ex) when (Remote && (ex is PostgresException { SqlState: "28000" } &&
            ex.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
            ex is MySqlException { ErrorCode: MySqlErrorCode.AccessDenied } && (TlsCa != null || TlsCert != null)))
        {
            // MySQL returns the same error for REQUIRE X509 and a bad login.
            var message = ex is MySqlException
                ? Lang.T("Access denied. Check the database credentials and client certificate.")
                : Lang.T("The server did not accept the client certificate.");
            throw new InvalidOperationException(message, ex);
        }
        if (!ReadOnly || Engine != Engine.MySQL) return; // SQLite and PostgreSQL get it from the connection string
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SET SESSION TRANSACTION READ ONLY";
        await cmd.ExecuteNonQueryAsync(token);
    }

    /// Makes the session read-only again; a console run starts with it, in case something switched it to read write.
    [JsonIgnore] public string? ReadOnlyReset => !ReadOnly ? null : Engine switch
    {
        Engine.MySQL => "SET SESSION TRANSACTION READ ONLY",
        Engine.PostgreSQL => "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY",
        _ => null // SQLite opens the file read-only, which SQL cannot change
    };

    private static readonly System.Text.RegularExpressions.Regex ReadWriteSwitch =
        new(@"read\s+write|read_only", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// True for SQL that could switch a read-only session to read write (SET ... READ WRITE, transaction_read_only, set_config).
    public static bool SwitchesReadOnly(string sql) => ReadWriteSwitch.IsMatch(sql);

    [JsonIgnore] public string TlsKeyPassword { get; set; } = "";
    internal bool IsTlsPasswordFailure(Exception ex) => Remote && TlsCert != null &&
        ex.GetBaseException() is CryptographicException;

    internal static bool Bundle(string? path) => Path.GetExtension(path)?.ToLowerInvariant() is ".pfx" or ".p12";

    [JsonIgnore] public string Password { get; set; } = "";
    [JsonIgnore] public string Endpoint => Engine == Engine.SQLite ? Database : Database.Length > 0 ? $"{Host}:{Port}/{Database}" : $"{Host}:{Port}";
    public override string ToString() => Name;

    /// <paramref name="bulk"/>: a connection for dump import/export — no command timeout, MySQL user variables allowed.
    public DbConnection CreateConnection(bool bulk = false)
    {
        if (Engine == Engine.SQLite)
        {
            var sqlite = new SqliteConnectionStringBuilder
            {
                DataSource = Database, Mode = ReadOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
                // The timeout only bounds the wait for a file another writer holds: 5 s, then a clear message
                // (Profile.FileBusy) instead of a page that looks frozen for half a minute. Bulk jobs wait as long as it takes.
                Pooling = !bulk, DefaultTimeout = bulk ? 0 : 5
            };
            RowPeek.DriverParameters.Apply(sqlite, Engine, DriverParameters);
            return new SqliteConnection(sqlite.ToString());
        }

        if (Engine == Engine.MySQL)
        {
            var options = new MySqlConnectionStringBuilder
            {
                Server = TunnelPort != null ? "127.0.0.1" : Host, Port = checked((uint)(TunnelPort ?? Port)), UserID = User,
                Password = Password, Database = Database, ConnectionTimeout = checked((uint)ConnectTimeout),
                // Found rows (not changed rows) keep the one-row conflict check valid when a value is set to itself.
                UseAffectedRows = false,
                Pooling = TunnelPort == null,
                // Legacy MySQL/MariaDB data may hold 0000-00-00; read it as MySqlDateTime instead of failing the page.
                AllowZeroDateTime = true,
                AllowUserVariables = true,
                TreatTinyAsBoolean = false,
                GuidFormat = MySqlGuidFormat.None
            };
            options.DefaultCommandTimeout = 0;
            // Through a tunnel the server is reached as 127.0.0.1, so its certificate can be checked but not its name.
            if (Remote) options.SslMode = !VerifyServer ? MySqlSslMode.Required : TunnelPort != null ? MySqlSslMode.VerifyCA : MySqlSslMode.VerifyFull;
            if (Remote && VerifyServer && TlsCa != null) options.SslCa = TlsCa;
            if (Remote && TlsCert != null)
            {
                if (Bundle(TlsCert))
                {
                    options.CertificateFile = TlsCert;
                    options.CertificatePassword = TlsKeyPassword;
                }
                else if (TlsKeyPassword.Length == 0)
                {
                    options.SslCert = TlsCert;
                    options.SslKey = TlsKey;
                }
            }
            RowPeek.DriverParameters.Apply(options, Engine, DriverParameters);
            bool encrypted = Remote && TlsCert != null && !Bundle(TlsCert) && TlsKeyPassword.Length > 0;
            if (encrypted) options.Pooling = false; // Callback credentials are outside the pool key.
            var connection = new MySqlConnection(options.ConnectionString);
            if (encrypted)
            {
                connection.ProvideClientCertificatesCallback = certificates =>
                {
                    using var pem = X509Certificate2.CreateFromEncryptedPemFile(TlsCert!, TlsKeyPassword, TlsKey);
                    // Schannel needs a named key container for TLS.
                    var bytes = pem.Export(X509ContentType.Pkcs12);
                    try
                    {
                        var client = X509CertificateLoader.LoadPkcs12(bytes, null);
                        connection.Disposed += (_, _) => client.Dispose();
                        certificates.Add(client);
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                    return ValueTask.CompletedTask;
                };
            }
            return connection;
        }

        var pg = new NpgsqlConnectionStringBuilder
        {
            Host = TunnelPort != null ? "127.0.0.1" : Host, Port = TunnelPort ?? Port, Username = User, Database = Database, Timeout = Math.Min(ConnectTimeout, 1024)
        };
        pg.CommandTimeout = 0;
        pg.Timezone = "UTC";
        // The user's own data: a failed save says which key or value it was about instead of "Detail redacted".
        pg.IncludeErrorDetail = true;
        pg.Pooling = TunnelPort == null;
        if (ReadOnly) pg.Options = "-c default_transaction_read_only=on";
        if (Remote) pg.SslMode = !VerifyServer ? SslMode.Require : TunnelPort != null ? SslMode.VerifyCA : SslMode.VerifyFull;
        if (Remote && VerifyServer && TlsCa != null) pg.RootCertificate = TlsCa;
        if (Remote && TlsCert != null)
        {
            pg.SslCertificate = TlsCert;
            if (!Bundle(TlsCert)) pg.SslKey = TlsKey;
            if (TlsKeyPassword.Length > 0) pg.SslPassword = TlsKeyPassword;
        }
        if (Password.Length > 0)
            pg.Password = Password;
        RowPeek.DriverParameters.Apply(pg, Engine, DriverParameters);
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
        InvalidOperationException { InnerException: MySqlException my } => IsAuthFailure(my),
        MySqlException my => my.ErrorCode == MySqlErrorCode.AccessDenied,
        PostgresException pg => pg.SqlState is "28P01" or "28000",
        NpgsqlException np => np.Message.Contains("password", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    /// Why a connection could not be opened, in words a user can act on; null when the driver's message is the best there is.
    public string? ConnectProblem(Exception ex)
    {
        if (Engine == Engine.SQLite)
            return Database.Length > 0 && !File.Exists(Database) ? Lang.T("File not found: {0}", Database) : null;
        string where = TunnelPort != null ? $"127.0.0.1:{TunnelPort} (SSH)" : $"{Host}:{Port}";
        var chain = new List<Exception>();
        for (var e = ex; e != null; e = e.InnerException) chain.Add(e);
        // The innermost network cause decides: the drivers wrap a timeout in their own "cannot connect" error.
        foreach (var e in chain.AsEnumerable().Reverse())
            switch (e)
            {
                case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData }:
                    return Lang.T("Host {0} was not found. Check the host name.", Host);
                case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut } or TimeoutException:
                    return Lang.T("{0} did not answer in time. Check the host, the port and the firewall.", where);
                case System.Net.Sockets.SocketException:
                    return Lang.T("Nothing answers at {0}. Is the server running, and is the port right?", where);
            }
        return chain.Any(e => e is MySqlException { ErrorCode: MySqlErrorCode.UnableToConnectToHost })
            ? Lang.T("Nothing answers at {0}. Is the server running, and is the port right?", where) : null;
    }

    /// SQLite's "database is locked": another program or connection is writing to the file.
    public static string? FileBusy(Exception ex) => ex.GetBaseException() is SqliteException { SqliteErrorCode: 5 or 6 }
        ? Lang.T("Another program or connection is writing to the database file. Try again when it has finished.") : null;

    /// True when the session's connection was dropped (by the server, the network or an idle timeout) and must be opened again.
    public bool Lost(DbConnection db) => Engine != Engine.SQLite && db.State is System.Data.ConnectionState.Broken or System.Data.ConnectionState.Closed;

    /// Opens a dropped connection again, keeping the same object the open pages use.
    public async Task Reopen(DbConnection db, CancellationToken token)
    {
        await db.CloseAsync();
        await Open(db, token);
    }

    public string Quote(string identifier)
    {
        string delimiter = Engine == Engine.MySQL ? "`" : "\"";
        return delimiter + identifier.Replace(delimiter, delimiter + delimiter) + delimiter;
    }
}
