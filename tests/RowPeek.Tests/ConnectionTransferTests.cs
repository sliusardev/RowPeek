using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Headless.XUnit;
using Xunit;

namespace RowPeek.Tests;

public class ConnectionTransferTests
{
    private readonly Profile p = new(Guid.NewGuid(), "Dev", Engine.MySQL, "db", 3306, "root", "shop", true,
        Ssh: new("jump", 22, "me", "missing-key", "trusted"), SavePassword: true, Tier: DeploymentTier.Production, TlsCert: "client.pfx")
        { TlsKeyPassword = "secret-tls", Password = "secret-db", SshPassword = "secret-key", TunnelPort = 12345 };

    [Fact]
    public void Round_trip_omits_local_state()
    {
        var json = ConnectionTransfer.Export([p], true);
        foreach (var key in new[] { "secret-", "\"Password\"", "SshPassword", "TunnelPort", "\"Id\"", p.Id.ToString() })
            Assert.DoesNotContain(key, json);
        var plan = ConnectionTransfer.Plan(json.Replace("\"version\": 1", "\"version\": 2"), []);
        Assert.True(plan.Newer);
        var item = Assert.Single(plan.Items);
        Assert.Equal("missing-key", item.Note);
        Assert.NotEqual(p.Id, item.Profile.Id);
        Assert.Equal(p with { Id = item.Profile.Id, TlsKeyPassword = "", Password = "", SshPassword = "", TunnelPort = null }, item.Profile);
        Assert.Null(ConnectionTransfer.Plan(ConnectionTransfer.Export([p], false), []).Items.Single().Profile.Ssh);
    }

    [Fact]
    public void Conflicts_include_earlier_rows()
    {
        var other = p with { User = "reader" };
        var plan = ConnectionTransfer.Plan(ConnectionTransfer.Export([p with { Name = "Other", Host = "DB" },
            other, other, p with { Ssh = null }], true), [p]);
        Assert.Equal([ImportStatus.Exists, ImportStatus.Renamed, ImportStatus.Exists, ImportStatus.Renamed],
            plan.Items.Select(x => x.Status));
        Assert.Equal("Dev (2)", plan.Items[1].Profile.Name);
        Assert.Equal("Dev (3)", plan.Items[3].Profile.Name);
    }

    [Theory, InlineData("{"), InlineData("{}"), InlineData("[]"),
     InlineData("""{"format":"rowpeek-connections","version":1,"connections":[{}]}""")]
    public void Rejects_invalid_files(string json) => Assert.Throws<FormatException>(() => ConnectionTransfer.Plan(json, []));

    [AvaloniaFact]
    public void Preview_warns_about_tls_files_that_are_not_here()
    {
        string here = typeof(Profile).Assembly.Location;
        var json = ConnectionTransfer.Export([p with { TlsCa = here, TlsCert = "gone.crt", TlsKey = @"\\evil\share\client.key" }], true);
        var item = Assert.Single(ConnectionTransfer.Plan(json, []).Items);
        Assert.Equal(["gone.crt", @"\\evil\share\client.key"], item.MissingTls);
        var d = new ConnectionImportDialog(ConnectionTransfer.Plan(json, []));
        var texts = d.Window.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains(Lang.T("TLS file not found: {0}", "gone.crt"), texts);
        Assert.Contains(Lang.T("Network path, not checked: {0}", @"\\evil\share\client.key"), texts);
        d.Window.Close();
        // A plain connection ignores TLS paths it does not use.
        Assert.Empty(Assert.Single(ConnectionTransfer.Plan(ConnectionTransfer.Export([p with { Remote = false, TlsCert = "gone.crt" }], true), []).Items).MissingTls);
    }

    [Fact]
    public async Task Files_past_the_size_limit_are_refused_before_parsing()
    {
        var json = ConnectionTransfer.Export([p], true);
        using (var small = new MemoryStream(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(json)).ToArray()))
            Assert.Equal(json, await ConnectionTransfer.ReadFile(small));
        using var large = new MemoryStream(new byte[ConnectionTransfer.MaxFileMegabytes * 1024 * 1024 + 1]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ConnectionTransfer.ReadFile(large));
        Assert.Equal(Lang.T("The file is larger than {0} MB, so it is not a RowPeek connections file.", ConnectionTransfer.MaxFileMegabytes), error.Message);
    }

    [AvaloniaFact]
    public void Preview_selects_only_new_and_renamed_profiles()
    {
        var json = ConnectionTransfer.Export([p, p with { Host = "other" },
            p with { Name = "Prod", Database = "prod" }], true);
        var d = new ConnectionImportDialog(ConnectionTransfer.Plan(json, [p]));
        Assert.Equal(["Dev (2)", "Prod"], d.Selected.Select(x => x.Name));
        d.Window.Close();
    }

    [Fact]
    public void Driver_passwords_are_omitted()
    {
        var profile = p with { DriverParameters = new Dictionary<string, string>
            { ["Certificate Password"] = "secret-cert", ["Application Name"] = "test-app" } };
        var json = ConnectionTransfer.Export([profile], true);
        Assert.DoesNotContain("secret-cert", json);
        Assert.Contains("test-app", json);
    }

    [Fact]
    public void Parameters_the_driver_refuses_are_dropped_not_fatal()
    {
        // SslCa became reserved with client certificates; an older profile may still hold it.
        var profile = p with { DriverParameters = new Dictionary<string, string> { ["SslCa"] = "/old/ca.pem", ["Keep Alive"] = "10" } };
        var json = ConnectionTransfer.Export([profile], true);
        Assert.DoesNotContain("/old/ca.pem", json);
        var imported = Assert.Single(ConnectionTransfer.Plan(json.Replace("\"Keep Alive\"", "\"No Such Key\": \"1\", \"Keep Alive\""), []).Items).Profile;
        Assert.Equal(["Keep Alive"], imported.DriverParameters!.Keys);
    }

    [Fact]
    public void Import_drops_local_infile_and_never_probes_network_paths()
    {
        var profile = p with { DriverParameters = new Dictionary<string, string> { ["AllowLoadLocalInfile"] = "true", ["Keep Alive"] = "10" } };
        var imported = Assert.Single(ConnectionTransfer.Plan(ConnectionTransfer.Export([profile], true), []).Items).Profile;
        Assert.Equal(["Keep Alive"], imported.DriverParameters!.Keys);
        // Probing \\host\share sends the Windows login hash to that host before the user agreed to anything.
        foreach (var path in new[] { @"\\evil\share\k", "//evil/share/k", @"\\?\UNC\evil\share\k" })
            Assert.True(ConnectionTransfer.IsNetworkPath(path), path);
        foreach (var path in new[] { @"C:\keys\id", "/home/me/.ssh/id", "id_rsa" })
            Assert.False(ConnectionTransfer.IsNetworkPath(path), path);
        var json = ConnectionTransfer.Export([p with { Ssh = p.Ssh! with { KeyFile = @"\\evil\share\k" } }], true);
        Assert.Equal(@"\\evil\share\k", Assert.Single(ConnectionTransfer.Plan(json, []).Items).Note);
    }

    [Theory, InlineData("\"ConnectTimeout\": 15", "\"ConnectTimeout\": 0"), InlineData("\"ConnectTimeout\": 15", "\"ConnectTimeout\": 2147483647"),
     InlineData("\"QueryTimeout\": 0", "\"QueryTimeout\": 86401")]
    public void Rejects_timeouts_the_dialog_refuses(string from, string to)
    {
        var json = ConnectionTransfer.Export([p], true);
        Assert.Contains(from, json);
        Assert.Throws<FormatException>(() => ConnectionTransfer.Plan(json.Replace(from, to), []));
    }

    [AvaloniaFact]
    public void Filter_limits_selection()
    {
        var sqlite = new Profile(Guid.NewGuid(), "Disk", Engine.SQLite, "", 0, "", "test.db", false);
        var d = new ConnectionExportDialog([p, sqlite]);
        d.Filter.Text = "Disk";
        d.SelectVisible(true);
        Assert.Equal(sqlite, Assert.Single(ConnectionTransfer.Plan(d.Json(), []).Items).Profile with { Id = sqlite.Id });
        d.Window.Close();
    }
}
