using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// Live SSH tunnel tests; run with ROWPEEK_SSH=1 and an SSH server that allows TCP forwarding:
/// ROWPEEK_SSH_HOST/PORT/USER/PASSWORD, ROWPEEK_SSH_KEY/KEYPASS (a passphrase-protected key the server accepts) and
/// ROWPEEK_SSH_DB_HOST, the database host as the SSH server sees it (host.docker.internal for a Docker container).
/// MySQL and PostgreSQL credentials are those of EngineTests.
[Xunit.Sdk.XunitTestCaseDiscoverer("Avalonia.Headless.XUnit.AvaloniaTheoryDiscoverer", "Avalonia.Headless.XUnit")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class SshTheoryAttribute : TheoryAttribute
{
    public SshTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("ROWPEEK_SSH") != "1") Skip = "Set ROWPEEK_SSH=1 to run against a live SSH server.";
    }
}

public class SshTests
{
    private static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    private static SshSettings Server(bool key = false) => new(Env("ROWPEEK_SSH_HOST", "127.0.0.1"), int.Parse(Env("ROWPEEK_SSH_PORT", "2222")),
        Env("ROWPEEK_SSH_USER", "rp"), key ? Env("ROWPEEK_SSH_KEY", "") : null);

    private static Profile Through(string engine, SshSettings ssh, string sshPassword)
    {
        string db = Env("ROWPEEK_SSH_DB_HOST", "host.docker.internal");
        var p = engine == "mysql"
            ? new Profile(Guid.NewGuid(), "mysql-ssh", Engine.MySQL, db, int.Parse(Env("ROWPEEK_MYSQL_PORT", "3306")), Env("ROWPEEK_MYSQL_USER", "root"), "", false)
            { Password = Env("ROWPEEK_MYSQL_PASSWORD", "") }
            : new Profile(Guid.NewGuid(), "pg-ssh", Engine.PostgreSQL, db, int.Parse(Env("ROWPEEK_PG_PORT", "5432")), Env("ROWPEEK_PG_USER", "postgres"),
                Env("ROWPEEK_PG_DATABASE", "postgres"), false) { Password = Env("ROWPEEK_PG_PASSWORD", "") };
        p = p with { Ssh = ssh };
        p.SshPassword = sshPassword;
        return p;
    }

    [Fact]
    public void Client_keeps_idle_tunnels_alive()
    {
        var info = new Renci.SshNet.ConnectionInfo("localhost", 22, "user", new Renci.SshNet.PasswordAuthenticationMethod("user", ""));
        using var client = SshTunnel.CreateClient(info);
        Assert.Equal(TimeSpan.FromSeconds(30), client.KeepAliveInterval);
    }

    private static async Task<string> Version(Profile p)
    {
        using var db = p.CreateConnection();
        await p.Open(db, default);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT version()";
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }

    [SshTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task A_password_login_tunnels_to_the_database(string engine)
    {
        var p = Through(engine, Server(), Env("ROWPEEK_SSH_PASSWORD", "secret"));
        using var tunnel = await SshTunnel.Open(p, default);
        Assert.StartsWith("SHA256:", tunnel.Fingerprint);
        p.TunnelPort = tunnel.LocalPort;
        Assert.False(string.IsNullOrEmpty(await Version(p)));
    }

    [SshTheory, InlineData("mysql")]
    public async Task A_key_with_a_passphrase_logs_in_and_asks_for_the_passphrase_first(string engine)
    {
        var p = Through(engine, Server(key: true), "");
        var missing = await Assert.ThrowsAnyAsync<Exception>(() => SshTunnel.Open(p, default));
        Assert.True(SshTunnel.IsAuthFailure(missing));
        p.SshPassword = Env("ROWPEEK_SSH_KEYPASS", "keypass");
        using var tunnel = await SshTunnel.Open(p, default);
        p.TunnelPort = tunnel.LocalPort;
        Assert.False(string.IsNullOrEmpty(await Version(p)));
    }

    [SshTheory, InlineData("mysql")]
    public async Task A_wrong_password_or_a_changed_host_key_is_refused(string engine)
    {
        var wrong = Through(engine, Server(), "nope");
        Assert.True(SshTunnel.IsAuthFailure(await Assert.ThrowsAnyAsync<Exception>(() => SshTunnel.Open(wrong, default))));
        var p = Through(engine, Server() with { Fingerprint = "SHA256:not-this-server" }, Env("ROWPEEK_SSH_PASSWORD", "secret"));
        var changed = await Assert.ThrowsAsync<InvalidOperationException>(() => SshTunnel.Open(p, default));
        Assert.Contains("SHA256:not-this-server", changed.Message);
        Assert.False(SshTunnel.IsAuthFailure(changed));
    }

    [SshTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task The_explorer_connects_through_the_tunnel_and_closes_it_on_disconnect(string engine)
    {
        var p = Through(engine, Server(), Env("ROWPEEK_SSH_PASSWORD", "secret"));
        var w = new MainWindow();
        w.Show();
        try
        {
            var s = w.AddSession(p);
            await w.Connect(s);
            Assert.NotNull(s.Database);
            Assert.NotNull(s.Tunnel);
            int port = s.Profile.TunnelPort!.Value;
            Assert.StartsWith("SHA256:", s.Profile.Ssh!.Fingerprint); // remembered on the first connection
            Assert.Equal(s.Profile.Ssh.Fingerprint, ProfileStore.Load().Single(x => x.Id == p.Id).Ssh!.Fingerprint);
            Assert.NotEmpty(s.Node.Items);

            await w.Disconnect(s);
            Assert.Null(s.Tunnel);
            Assert.Null(s.Profile.TunnelPort);
            using var probe = new TcpClient();
            await Assert.ThrowsAnyAsync<SocketException>(() => probe.ConnectAsync("127.0.0.1", port));

            await w.Connect(s); // the remembered key is checked now
            Assert.NotNull(s.Database);
        }
        finally { w.Close(); ProfileStore.Delete(p.Id); }
    }
}

public class SshSettingsTests
{
    private static Profile Shop(SshSettings? ssh = null) =>
        new(Guid.NewGuid(), "shop", Engine.MySQL, "127.0.0.1", 3306, "root", "app", true, true, false, null, ssh);

    [Fact]
    public void SSH_settings_are_saved_but_passwords_are_not()
    {
        var p = Shop(new SshSettings("bastion.example", 2200, "deploy", @"C:\keys\id", "SHA256:abc"));
        p.SshPassword = "secret";
        p.TunnelPort = 50000;
        string json = JsonSerializer.Serialize(p);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("50000", json);
        var back = JsonSerializer.Deserialize<Profile>(json)!;
        Assert.Equal(p.Ssh, back.Ssh);
        Assert.Null(back.TunnelPort);
    }

    [Theory]
    [InlineData("mysql")]
    [InlineData("postgresql")]
    public void An_open_tunnel_replaces_the_endpoint_and_TLS_checks_the_certificate_not_the_name(string engine)
    {
        var p = engine == "mysql" ? Shop() : Shop() with { Engine = Engine.PostgreSQL, Port = 5432 };
        string direct = p.CreateConnection().ConnectionString;
        Assert.Contains("127.0.0.1", direct);
        Assert.Contains("VerifyFull", direct, StringComparison.OrdinalIgnoreCase);
        p = p with { Host = "db.internal" };
        p.TunnelPort = 51234;
        string tunnelled = p.CreateConnection().ConnectionString;
        Assert.Contains("51234", tunnelled);
        Assert.DoesNotContain("db.internal", tunnelled);
        Assert.Contains("VerifyCA", tunnelled, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_home_relative_key_path_is_expanded()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, ".ssh/id_ed25519"), ProfileDialog.ExpandHome("~/.ssh/id_ed25519"));
        Assert.Equal(@"C:\k\id", ProfileDialog.ExpandHome(@"C:\k\id"));
    }

    [AvaloniaFact]
    public void The_dialog_reads_the_tunnel_and_keeps_the_host_key_only_for_the_same_server()
    {
        var d = new ProfileDialog(Shop(new SshSettings("bastion", 22, "deploy", null, "SHA256:abc")));
        Assert.True(d.useSsh.IsChecked);
        Assert.Equal("bastion", d.sshHost.Text);
        d.sshPassword.Text = "pw";
        var p = d.Read(true)!;
        Assert.Equal(new SshSettings("bastion", 22, "deploy", null, "SHA256:abc"), p.Ssh);
        Assert.Equal("pw", p.SshPassword);

        d.sshHost.Text = "other-bastion";
        Assert.Null(d.Read(true)!.Ssh!.Fingerprint);

        d.sshPort.Text = "70000";
        Assert.Null(d.Read(true));
        d.sshPort.Text = "22";
        d.sshKey.Text = @"Z:\no\such\key";
        Assert.Null(d.Read(true));
        d.sshKey.Text = "";

        d.useSsh.IsChecked = false;
        Assert.Null(d.Read(true)!.Ssh);
        d.Close();
    }

    [AvaloniaFact]
    public void Forget_clears_the_remembered_host_key()
    {
        var d = new ProfileDialog(Shop(new SshSettings("bastion", 22, "deploy", null, "SHA256:abc")));
        d.forgetKey.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Null(d.Read(true)!.Ssh!.Fingerprint);
        d.Close();
    }

    [AvaloniaFact]
    public void Without_a_password_or_key_the_tunnel_asks_for_one()
    {
        var p = Shop(new SshSettings("bastion", 22, "deploy", null));
        var ex = Assert.Throws<AggregateException>(() => SshTunnel.Open(p, default).Wait());
        Assert.True(SshTunnel.IsAuthFailure(ex.InnerException!));
    }
}
