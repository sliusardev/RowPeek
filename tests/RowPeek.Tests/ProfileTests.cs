using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ProfileTests
{
    private static Profile Network(Engine engine, bool remote, bool verify = true) =>
        new(Guid.NewGuid(), "p", engine, "db.example", engine == Engine.MySQL ? 3306 : 5432, "user", "app", remote, verify) { Password = "secret" };

    [Theory]
    [InlineData(false, true, MySqlSslMode.Preferred)]
    [InlineData(true, true, MySqlSslMode.VerifyFull)]
    [InlineData(true, false, MySqlSslMode.Required)]
    public void MySql_tls_modes(bool remote, bool verify, MySqlSslMode expected)
    {
        var builder = new MySqlConnectionStringBuilder(Network(Engine.MySQL, remote, verify).CreateConnection().ConnectionString);
        Assert.Equal(expected, builder.SslMode);
        Assert.False(builder.UseAffectedRows);
        Assert.True(builder.AllowZeroDateTime);
    }

    [Theory]
    [InlineData(false, true, SslMode.Prefer)]
    [InlineData(true, true, SslMode.VerifyFull)]
    [InlineData(true, false, SslMode.Require)]
    public void PostgreSql_tls_modes(bool remote, bool verify, SslMode expected)
    {
        var builder = new NpgsqlConnectionStringBuilder(Network(Engine.PostgreSQL, remote, verify).CreateConnection().ConnectionString);
        Assert.Equal(expected, builder.SslMode);
        Assert.Equal("app", builder.Database);
    }

    [Fact]
    public void Tunnel_connections_do_not_outlive_the_forwarded_port()
    {
        foreach (bool bulk in new[] { false, true })
        {
            var my = Network(Engine.MySQL, true);
            my.TunnelPort = 12345;
            using var mysql = my.CreateConnection(bulk);
            Assert.False(new MySqlConnectionStringBuilder(mysql.ConnectionString).Pooling);
            var pg = Network(Engine.PostgreSQL, true);
            pg.TunnelPort = 12346;
            using var postgres = pg.CreateConnection(bulk);
            Assert.False(new NpgsqlConnectionStringBuilder(postgres.ConnectionString).Pooling);
        }
    }

    [Fact]
    public void PostgreSql_edits_use_UTC()
    {
        using var db = Network(Engine.PostgreSQL, false).CreateConnection();
        Assert.Equal("UTC", new NpgsqlConnectionStringBuilder(db.ConnectionString).Timezone);
    }

    [Fact]
    public void Quotes_identifiers_per_engine()
    {
        Assert.Equal("`a``b`", Network(Engine.MySQL, false).Quote("a`b"));
        Assert.Equal("\"a\"\"b\"", Network(Engine.PostgreSQL, false).Quote("a\"b"));
    }

    [Fact]
    public void Password_is_never_serialized_and_old_profiles_verify_tls()
    {
        string json = JsonSerializer.Serialize(Network(Engine.MySQL, true));
        Assert.DoesNotContain("secret", json);
        var legacy = JsonSerializer.Deserialize<Profile>("""{"Id":"6f1c1b8e-6f43-4f7e-9f8f-1f2e3d4c5b6a","Name":"old","Engine":0,"Host":"h","Port":3306,"User":"u","Database":"d","Remote":true}""")!;
        Assert.True(legacy.VerifyServer);
        Assert.Null(legacy.TlsCa);
        Assert.Null(legacy.TlsCert);
        Assert.Null(legacy.TlsKey);
    }

    [Fact]
    public void Authentication_failures_are_recognised()
    {
        Assert.True(Profile.IsAuthFailure(new PostgresException("bad password", "FATAL", "FATAL", "28P01")));
        Assert.False(Profile.IsAuthFailure(new PostgresException("no table", "ERROR", "ERROR", "42P01")));
        Assert.False(Profile.IsAuthFailure(new InvalidOperationException("password")));
    }
}

public class StorageTests
{
    [Fact]
    public void Profiles_are_saved_updated_and_deleted()
    {
        var profile = new Profile(Guid.NewGuid(), "one", Engine.SQLite, "", 0, "", "x.db", false);
        ProfileStore.Save(profile);
        ProfileStore.Save(profile with { Name = "renamed" });
        Assert.Equal("renamed", ProfileStore.Load().Single(p => p.Id == profile.Id).Name);
        ProfileStore.Delete(profile.Id);
        Assert.DoesNotContain(ProfileStore.Load(), p => p.Id == profile.Id);
    }

    [Fact]
    public void Data_directory_is_isolated_for_tests() =>
        Assert.Contains("rowpeek-tests-", AppPaths.DataDirectory);

    [Fact]
    public void Settings_remain_usable_when_writes_fail()
    {
        string path = Path.Combine(AppPaths.DataDirectory, "search-columns.txt");
        bool previous = UiSettings.SearchColumns;
        if (File.Exists(path)) File.Delete(path);
        Directory.CreateDirectory(path);
        try
        {
            UiSettings.SaveSearchColumns(!previous);
            Assert.Equal(!previous, UiSettings.SearchColumns);
        }
        finally
        {
            Directory.Delete(path);
            UiSettings.SaveSearchColumns(previous);
        }
    }

    [Fact]
    public void Settings_normalise_unknown_values()
    {
        UiSettings.SaveTheme("neon");
        Assert.Equal("dark", UiSettings.Theme);
        UiSettings.SaveTheme("light");
        Assert.Equal("light", UiSettings.Theme);
        UiSettings.SaveDensity("compact");
        Assert.True(UiSettings.Compact);
        UiSettings.SaveDensity("whatever");
        Assert.False(UiSettings.Compact);
        UiSettings.SaveTheme("dark");
    }

    [Fact]
    public async Task Sqlite_schemas_include_attached_and_empty_ones()
    {
        using var f = new Sqlite();
        f.Exec("ATTACH DATABASE ':memory:' AS empty");
        Assert.Equal(["main", "aux", "empty"], await f.Profile.Schemas(f.Db, default));
    }

    [Fact]
    public void Bulk_connections_allow_user_variables_and_no_timeouts()
    {
        var my = new Profile(Guid.NewGuid(), "m", Engine.MySQL, "h", 3306, "u", "d", false);
        var normal = new MySqlConnectionStringBuilder(my.CreateConnection().ConnectionString);
        var bulk = new MySqlConnectionStringBuilder(my.CreateConnection(bulk: true).ConnectionString);
        Assert.True(normal.AllowUserVariables);
        Assert.True(bulk.AllowUserVariables);
        Assert.Equal(0u, bulk.DefaultCommandTimeout);
        // Export reads raw values: TINYINT(1) as a number, CHAR(36) as text (not bool/Guid).
        Assert.False(normal.TreatTinyAsBoolean);
        Assert.Equal(MySqlGuidFormat.None, normal.GuidFormat);
        Assert.False(bulk.TreatTinyAsBoolean);
        Assert.Equal(MySqlGuidFormat.None, bulk.GuidFormat);

        var pg = new Profile(Guid.NewGuid(), "p", Engine.PostgreSQL, "h", 5432, "u", "d", false);
        Assert.Equal(0, new NpgsqlConnectionStringBuilder(pg.CreateConnection(bulk: true).ConnectionString).CommandTimeout);

        var lite = new Profile(Guid.NewGuid(), "s", Engine.SQLite, "", 0, "", "x.db", false);
        var sqlite = new SqliteConnectionStringBuilder(lite.CreateConnection(bulk: true).ConnectionString);
        Assert.False(sqlite.Pooling);
        Assert.Equal(0, sqlite.DefaultTimeout);
        // Interactive work waits a few seconds for a busy file, then says so; PostgreSQL shows the details of its errors.
        Assert.Equal(5, new SqliteConnectionStringBuilder(lite.CreateConnection().ConnectionString).DefaultTimeout);
        Assert.True(new NpgsqlConnectionStringBuilder(pg.CreateConnection().ConnectionString).IncludeErrorDetail);
    }

    [Fact]
    public void A_failed_connection_names_what_to_check()
    {
        var pg = new Profile(Guid.NewGuid(), "p", Engine.PostgreSQL, "db.example", 5433, "u", "d", false);
        Assert.Equal(Lang.T("Host {0} was not found. Check the host name.", "db.example"),
            pg.ConnectProblem(new InvalidOperationException("x", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound))));
        Assert.Equal(Lang.T("Nothing answers at {0}. Is the server running, and is the port right?", "db.example:5433"),
            pg.ConnectProblem(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)));
        // The innermost cause wins over the wrapper's: a timeout inside a "cannot connect" error is a timeout.
        Assert.Equal(Lang.T("{0} did not answer in time. Check the host, the port and the firewall.", "db.example:5433"),
            pg.ConnectProblem(new InvalidOperationException("x", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut))));
        Assert.Equal(Lang.T("{0} did not answer in time. Check the host, the port and the firewall.", "db.example:5433"),
            pg.ConnectProblem(new Exception("outer", new IOException("io", new TimeoutException()))));
        Assert.Null(pg.ConnectProblem(new InvalidOperationException("password authentication failed")));
        var lite = new Profile(Guid.NewGuid(), "s", Engine.SQLite, "", 0, "", Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid() + ".db"), false);
        Assert.Equal(Lang.T("File not found: {0}", lite.Database), lite.ConnectProblem(new Exception()));
    }
}
