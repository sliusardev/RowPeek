using Avalonia.Headless.XUnit;
using MySqlConnector;
using Npgsql;
using Xunit;

namespace RowPeek.Tests;

// From repo root run bash tests/RowPeek.Tests/tls.sh (Git Bash on Windows), wait for both servers,
// set ROWPEEK_TLS=1 and ROWPEEK_TLS_DIR to absolute obj/tls, then run dotnet test tests/RowPeek.Tests.
// Optional ROWPEEK_TLS_PG_PORT / ROWPEEK_TLS_MYSQL_PORT and ROWPEEK_SSH=1 with SshTests settings.
// Cleanup: docker stop rp23pg rp23my (both --rm), then remove generated obj/tls.
public class TlsTests
{
    private static Profile Client(bool mysql) => new(Guid.NewGuid(), "tls", mysql ? Engine.MySQL : Engine.PostgreSQL,
        "127.0.0.1", mysql ? 3316 : 5442, "rowpeek", mysql ? "" : "postgres", true,
        TlsCa: "ca.crt", TlsCert: "client.crt", TlsKey: "client.key");

    [AvaloniaFact]
    public void Missing_files_and_missing_pem_key_block_save()
    {
        var p = Client(true);
        Assert.Null(new ProfileDialog(p).Read(true));
        var file = typeof(Profile).Assembly.Location;
        p = p with { TlsCa = null, TlsCert = file, TlsKey = null };
        Assert.Null(new ProfileDialog(p).Read(true));
        Assert.Equal(file, new ProfileDialog(p with { TlsKey = file }).Read(true)!.TlsKey);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Driver_and_url_use_paths_only(bool mysql)
    {
        var p = Client(mysql);
        using var ignored = (p with { VerifyServer = false }).CreateConnection();
        Assert.DoesNotContain("ca.crt", ignored.ConnectionString);
        using var pem = p.CreateConnection();
        p = p with { TlsCert = "my cert.P12", TlsKey = null, TlsKeyPassword = "secret" };
        using var bundle = p.CreateConnection();
        if (mysql)
        {
            var a = new MySqlConnectionStringBuilder(pem.ConnectionString);
            var b = new MySqlConnectionStringBuilder(bundle.ConnectionString);
            Assert.Equal(("ca.crt", "client.crt", "client.key"), (a.SslCa, a.SslCert, a.SslKey));
            Assert.Equal((p.TlsCert, "secret"), (b.CertificateFile, b.CertificatePassword));
        }
        else
        {
            var a = new NpgsqlConnectionStringBuilder(pem.ConnectionString);
            var b = new NpgsqlConnectionStringBuilder(bundle.ConnectionString);
            Assert.Equal(("ca.crt", "client.crt", "client.key"), (a.RootCertificate, a.SslCertificate, a.SslKey));
            Assert.Equal((p.TlsCert, "secret"), (b.SslCertificate, b.SslPassword));
        }
        foreach (var key in mysql ? new[] { "SslCa", "SslCert", "SslKey", "CertificateFile", "CertificatePassword" }
            : new[] { "Root Certificate", "SSL Certificate", "SSL Key", "SSL Password" })
            Assert.NotNull(DriverParameters.Problem(p.Engine, key, "x"));
        var url = ConnectionUrl.Format(p);
        Assert.DoesNotContain("secret", url);
        var parsed = ConnectionUrl.Parse(url);
        Assert.Equal((p.TlsCa, p.TlsCert), (parsed.TlsCa, parsed.TlsCert));
    }

    private sealed class LiveAttribute : TheoryAttribute
    {
        public LiveAttribute()
        {
            if (Environment.GetEnvironmentVariable("ROWPEEK_TLS") != "1") Skip = "Set ROWPEEK_TLS=1";
        }
    }

    [Live, InlineData(true), InlineData(false)]
    public async Task Mutual_tls(bool mysql)
    {
        string FilePath(string name) => Path.Combine(Environment.GetEnvironmentVariable("ROWPEEK_TLS_DIR")!, name);
        var p = Client(mysql);
        var port = Environment.GetEnvironmentVariable(mysql ? "ROWPEEK_TLS_MYSQL_PORT" : "ROWPEEK_TLS_PG_PORT");
        p = p with { TlsCa = FilePath("ca.crt"), TlsCert = FilePath("client.crt"), TlsKey = FilePath("client.key"),
            Password = "test", Port = port == null ? p.Port : int.Parse(port) };
        async Task Open(Profile profile)
        {
            using var db = profile.CreateConnection();
            await profile.Open(db, default);
        }
        async Task Check(Profile profile)
        {
            await Open(profile);
            await Open(profile with { TlsCert = FilePath("client.pfx"), TlsKey = null, TlsKeyPassword = "keypass" });
            await Open(profile with { TlsKey = FilePath("encrypted.key"), TlsKeyPassword = "keypass" });
        }
        await Check(p);
        foreach (var locked in new[] { p with { TlsKey = FilePath("encrypted.key") },
            p with { TlsCert = FilePath("client.pfx"), TlsKey = null } })
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => Open(locked));
            Assert.True(locked.IsTlsPasswordFailure(ex), ex.ToString());
        }
        var wrong = await Assert.ThrowsAnyAsync<Exception>(() => Open(p with { TlsCa = FilePath("wrong.crt") }));
        Assert.Contains("chosen CA", wrong.Message);
        var missing = await Assert.ThrowsAnyAsync<Exception>(() => Open(p with { TlsCert = null, TlsKey = null }));
        Assert.Contains("client certificate", missing.Message);
        if (Environment.GetEnvironmentVariable("ROWPEEK_SSH") != "1") return;
        p = p with { Ssh = new(Environment.GetEnvironmentVariable("ROWPEEK_SSH_HOST") ?? "127.0.0.1",
            int.Parse(Environment.GetEnvironmentVariable("ROWPEEK_SSH_PORT") ?? "2222"),
            Environment.GetEnvironmentVariable("ROWPEEK_SSH_USER") ?? "rp", null),
            SshPassword = Environment.GetEnvironmentVariable("ROWPEEK_SSH_PASSWORD") ?? "" };
        using var tunnel = await SshTunnel.Open(p, default);
        p.TunnelPort = tunnel.LocalPort;
        await Check(p);
        foreach (var locked in new[] { p with { TlsKey = FilePath("encrypted.key") },
            p with { TlsCert = FilePath("client.pfx"), TlsKey = null } })
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => Open(locked));
            Assert.True(locked.IsTlsPasswordFailure(ex), ex.ToString());
        }
    }
}
