using Avalonia.Input.Platform;
using Avalonia.Headless.XUnit;
using Xunit;

namespace RowPeek.Tests;

public class ConnectionUrlTests
{
    [Theory]
    [InlineData("postgres", 5432)]
    [InlineData("postgresql", 5432)]
    [InlineData("mysql", 3306)]
    [InlineData("mysql2", 3306)]
    [InlineData("mariadb", 3306)]
    public void Network(string scheme, int port)
    {
        var p = ConnectionUrl.Parse($"{scheme}://a%40b:p%3A%40+@[::1]/my%20db?connectTimeout=23");
        Assert.Equal(("::1", port, "a@b", "p:@+", "my db", 23), (p.Host, p.Port, p.User, p.Password, p.Database, p.ConnectTimeout!.Value));
    }

    [Theory]
    [InlineData("sqlite:///C:/x.db", "C:/x.db")]
    [InlineData("sqlite3:///home/u/x.db", "/home/u/x.db")]
    [InlineData("file:/home/a%20b.db", "/home/a b.db")]
    public void Files(string url, string path)
    {
        var p = ConnectionUrl.Parse(url);
        Assert.Equal(Engine.SQLite, p.Engine);
        Assert.Equal(path, p.Database);
        Assert.Equal(path, ConnectionUrl.Parse(ConnectionUrl.Format(new Profile(Guid.NewGuid(), "", p.Engine, "", 0, "", path, false))).Database);
    }

    [Theory]
    [InlineData("postgres", "sslmode=disable", false, false)]
    [InlineData("postgres", "sslmode=allow", true, false)]
    [InlineData("postgres", "sslmode=prefer", true, false)]
    [InlineData("postgres", "sslmode=require", true, false)]
    [InlineData("postgres", "sslmode=verify-ca", true, true)]
    [InlineData("postgres", "sslmode=verify-full", true, true)]
    [InlineData("mysql", "ssl-mode=DISABLED", false, false)]
    [InlineData("mysql", "ssl-mode=PREFERRED", true, false)]
    [InlineData("mysql", "ssl-mode=REQUIRED", true, false)]
    [InlineData("mysql", "ssl-mode=VERIFY_CA", true, true)]
    [InlineData("mysql", "sslmode=VERIFY_IDENTITY", true, true)]
    [InlineData("mysql", "ssl=true", true, false)]
    [InlineData("mysql", "ssl=false", false, false)]
    public void Encryption(string scheme, string query, bool tls, bool verify)
    {
        var p = ConnectionUrl.Parse($"{scheme}://host?{query}");
        Assert.Equal((tls, verify), (p.Tls, p.VerifyServer));
    }

    [Theory]
    [InlineData("postgres://app:pw@my_db:5432/app", "my_db")]
    [InlineData("mysql://root@Db-1.internal/shop", "Db-1.internal")]
    public void Compose_service_hosts(string url, string host) => Assert.Equal(host, ConnectionUrl.Parse(url).Host);

    [Theory]
    [InlineData("postgres://app@/shop?host=/var/run/postgresql", "/var/run/postgresql", 5432)]
    [InlineData("postgresql://app@%2Fvar%2Frun%2Fpostgresql:5433/shop", "/var/run/postgresql", 5433)]
    [InlineData("mysql://root@localhost/shop?socket=/tmp/mysql.sock", "/tmp/mysql.sock", 3306)]
    [InlineData("mysql://root@%2Ftmp%2Fmysql.sock/shop", "/tmp/mysql.sock", 3306)]
    public void Unix_sockets(string url, string socket, int port)
    {
        var parsed = ConnectionUrl.Parse(url);
        Assert.Equal((socket, port, "shop"), (parsed.Host, parsed.Port, parsed.Database));
        Assert.Empty(parsed.Warnings);
        var p = new Profile(Guid.NewGuid(), "s", parsed.Engine, parsed.Host, parsed.Port, parsed.User, parsed.Database, false);
        Assert.Equal(socket, ConnectionUrl.Parse(ConnectionUrl.Format(p)).Host);
    }

    [Theory]
    [InlineData("postgres://app@/shop")]
    [InlineData("postgres://app@/shop?host=relative")]
    [InlineData("mysql://root@/shop?socket=tmp.sock")]
    public void Socket_urls_need_an_absolute_path(string url) => Assert.Throws<FormatException>(() => ConnectionUrl.Parse(url));

    [Theory]
    [InlineData("http://host")]
    [InlineData("postgres://")]
    [InlineData("mysql://:pw@host")]
    [InlineData("mysql://user:bad%2@host")]
    [InlineData("postgres://host/%zz")]
    [InlineData("mysql://host:x")]
    [InlineData("postgres://host:65536")]
    [InlineData("postgres://host:0")]
    public void Invalid(string url) => Assert.Throws<FormatException>(() => ConnectionUrl.Parse(url));

    [Fact]
    public void Copy_omits_driver_secrets_and_tunnel()
    {
        var p = new Profile(Guid.NewGuid(), "test", Engine.MySQL, "db", 3306, "a@b", "my db", true,
            Ssh: new SshSettings("bastion", 22, "admin", null),
            DriverParameters: new Dictionary<string, string> { ["Pwd"] = "secret", ["Certificate Password"] = "secret" })
            { Password = "secret", SshPassword = "secret" };
        Assert.Equal("mysql://a%40b@db:3306/my%20db?ssl-mode=VERIFY_IDENTITY", ConnectionUrl.Format(p));
    }

    [Fact]
    public void Options()
    {
        var p = ConnectionUrl.Parse("postgres://first:123,second?sslcert=a&unknown=b&password=c&Application%20Name=a%26b");
        Assert.Equal(("first", 123, ""), (p.Host, p.Port, p.Database));
        Assert.Equal("a&b", Assert.Single(p.Parameters).Value);
        Assert.Equal(2, p.Warnings.Count);
        Assert.Equal("a", p.TlsCert);
        Assert.Contains("unknown, password", p.Warnings.Last());
    }

    [AvaloniaFact]
    public async Task Clipboard_round_trip()
    {
        var d = new ProfileDialog(null);
        d.Show();
        await d.Clipboard!.SetTextAsync("mysql://app:secret@db/shop");
        d.host.CaretIndex = 3;
        d.host.Paste();
        await Task.Yield();
        var p = d.Read(false)!;
        Assert.Equal("db", p.Host);
        Assert.Equal("secret", p.Password);
        var w = new MainWindow();
        w.Show();
        try
        {
            var s = w.AddSession(p);
            var copy = w.ContextMenuFor(s.Node).Items.OfType<Avalonia.Controls.MenuItem>()
                .Single(i => Equals(i.Header, Lang.T("Copy as URL")));
            copy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
            await Task.Yield();
            Assert.Equal("mysql://app@db:3306/shop", await d.Clipboard.TryGetTextAsync());
            d.url.Paste();
            await Task.Yield();
            Assert.Equal("", d.url.Text);
        }
        finally { w.Close(); d.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fill(bool fromHost)
    {
        var d = new ProfileDialog(null);
        d.Show();
        var field = fromHost ? d.host : d.url;
        await d.Clipboard!.SetTextAsync("postgres://a:secret@[::1]:5555/db?sslmode=require&connect_timeout=30&Application%20Name=a%26b");
        field.Paste();
        await Task.Yield();
        var p = d.Read(false)!;
        Assert.Equal(("secret", "a", "db", 5555, "::1", true, false, 30),
            (p.Password, p.User, p.Database, p.Port, p.Host, p.Remote, p.VerifyServer, p.ConnectTimeout));
        var copy = ConnectionUrl.Format(p);
        Assert.DoesNotContain("secret", copy);
        var parsed = ConnectionUrl.Parse(copy);
        Assert.Equal("a&b", parsed.Parameters["Application Name"]);
        Assert.Equal(30, parsed.ConnectTimeout);
        await d.Clipboard.SetTextAsync("mysql://bad:99999");
        field.Paste();
        await Task.Yield();
        Assert.Equal("::1", d.Read(false)!.Host);
        d.Close();
    }
}
