using System.Security.Cryptography.X509Certificates;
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

    [Fact]
    public void A_rejected_server_certificate_is_explained()
    {
        using var caKey = System.Security.Cryptography.RSA.Create(2048);
        using var otherKey = System.Security.Cryptography.RSA.Create(2048);
        X509Certificate2 Authority(string name, System.Security.Cryptography.RSA key)
        {
            var request = new CertificateRequest($"CN={name}", key, System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-10), DateTimeOffset.Now.AddDays(10));
        }
        using var ca = Authority("ca", caKey);
        using var other = Authority("other", otherKey);
        X509Certificate2 Server(DateTimeOffset from, DateTimeOffset to)
        {
            using var key = System.Security.Cryptography.RSA.Create(2048);
            var request = new CertificateRequest("CN=db", key, System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("db.example.com");
            names.AddIpAddress(System.Net.IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            return request.Create(ca, from, to, [1, 2, 3, 4]);
        }
        var now = DateTime.Now;
        using var good = Server(now.AddDays(-1), now.AddDays(1));
        Assert.Null(TlsDiagnosis.Explain(good, [ca], "db.example.com", now));
        Assert.Null(TlsDiagnosis.Explain(good, [ca], "127.0.0.1", now));
        Assert.Null(TlsDiagnosis.Explain(good, [ca], null, now));
        Assert.Equal(Lang.T("The server certificate is for {0}, not {1}.", "db.example.com, 127.0.0.1", "db2.example.com"),
            TlsDiagnosis.Explain(good, [ca], "db2.example.com", now));
        Assert.Equal(Lang.T("The server certificate is not signed by the chosen CA."), TlsDiagnosis.Explain(good, [other], "db.example.com", now));
        using var old = Server(now.AddDays(-5), now.AddDays(-2));
        Assert.Equal(Lang.T("The server certificate expired on {0}.", old.NotAfter.ToString("d")), TlsDiagnosis.Explain(old, [ca], "db.example.com", now));
        using var early = Server(now.AddDays(2), now.AddDays(5));
        Assert.Equal(Lang.T("The server certificate is not valid until {0}.", early.NotBefore.ToString("d")), TlsDiagnosis.Explain(early, [ca], "db.example.com", now));
    }

    [AvaloniaFact]
    public void Network_paths_are_saved_without_touching_the_share()
    {
        const string share = @"\\rowpeek-unreachable.invalid\certs\";
        var p = Client(false) with { TlsCa = share + "ca.crt", TlsCert = share + "client.crt", TlsKey = share + "client.key" };
        var read = new ProfileDialog(p).Read(true);
        Assert.Equal(share + "ca.crt", read!.TlsCa);
        var lite = new Profile(Guid.NewGuid(), "lite", Engine.SQLite, "", 0, "", share + "data.db", false);
        Assert.Equal(share + "data.db", new ProfileDialog(lite).Read(true)!.Database);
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
        Assert.Equal(Lang.T("The server certificate is not signed by the chosen CA."), wrong.Message);
        // The certificate read by the explaining handshake is the server's own.
        using (var seen = await TlsDiagnosis.ServerCertificate(p.Engine, p.Host, p.Port, 5, default))
            Assert.True(seen!.MatchesHostname("localhost"), seen?.Subject);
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
