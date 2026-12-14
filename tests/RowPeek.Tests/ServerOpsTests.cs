using System.Data.Common;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace RowPeek.Tests;

public class ServerOpsTests
{
    [AvaloniaFact]
    public void Administration_is_hidden_for_sqlite_and_read_only_profiles_cannot_edit()
    {
        using var sqlite = new Sqlite();
        var owner = new MainWindow();
        var local = owner.AddSession(sqlite.Profile);
        var server = owner.AddSession(sqlite.Profile with { Id = Guid.NewGuid(), Engine = Engine.MySQL, ReadOnly = true });
        foreach (var session in new[] { local, server })
        {
            var menu = owner.ContextMenuFor(session.Node);
            foreach (var key in new[] { "Server sessions", "Users and roles" })
                Assert.Equal(session == server, menu.Items.OfType<MenuItem>().Any(i => Equals(i.Header, Lang.T(key))));
        }
        var page = new UsersPage(owner, server);
        var host = new Window { Content = page };
        host.Show();
        page.DisplayAccounts([new("service", "%")]);
        var buttons = page.GetVisualDescendants().OfType<Button>().Where(b => Equals(b.Content, Lang.T("New user…")));
        Assert.False(Assert.Single(buttons).IsEnabled);
        host.Close();
        owner.Close();
    }

    [AvaloniaFact]
    public async Task Refreshing_sessions_does_not_fill_the_operation_log()
    {
        // Auto refresh every 2 s would otherwise push every other operation out of the capped log.
        using var sqlite = new Sqlite();
        var owner = new MainWindow();
        var server = owner.AddSession(sqlite.Profile with { Id = Guid.NewGuid(), Engine = Engine.MySQL });
        var page = new SessionsPage(owner, server);
        for (int i = 0; i < 3; i++) await page.Refresh();
        Assert.Empty(owner.log.Operations);
        owner.Close();
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Quotes_accounts_and_masks_secrets(bool mysql)
    {
        var p = new Profile(Guid.Empty, "", mysql ? Engine.MySQL : Engine.PostgreSQL, "", 0, "", "", false);
        var ops = new ServerOps(p);
        var user = new Account("o'brien\"x", "%");
        string name = mysql ? "'o''brien\"x'@'%'" : "\"o'brien\"\"x\"";
        foreach (bool create in new[] { true, false })
        {
            var sql = ops.Password(user, "secret'word", create);
            Assert.Contains(name, sql.Sql);
            Assert.Contains("secret", sql.Sql);
            Assert.DoesNotContain("secret", sql.Display);
            Assert.Contains("'••••••'", sql.Display);
        }
        Assert.Contains(name, ops.Drop(user).Sql);
        var target = new GrantTarget("TABLE", "sales", "a.b");
        Assert.Contains(" TO " + name, ops.Grant(user, target, ["SELECT"]).Sql);
        Assert.Contains(" FROM " + name, ops.Grant(user, target, ["SELECT"], true).Sql);
        Assert.Throws<ArgumentException>(() => ops.Grant(user, target, ["SELECT; DROP"]));
    }
}

public partial class EngineTests
{
    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Server_sessions_and_permissions(string engine)
    {
        using var server = new Server(engine);
        var p = server.Profile;
        var ops = new ServerOps(p);
        var db = server.Db;
        var log = new OperationLog().Start("test", "");
        var self = (await ops.Sessions(db, default)).Single(x => x.Self);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ops.Stop(db, self.Id, false, default));
        using var other = p.CreateConnection();
        await other.OpenAsync();
        var id = (await ops.Sessions(other, default)).Single(x => x.Self).Id;
        using var cmd = other.CreateCommand();
        cmd.CommandText = server.MySql ? "SELECT 1 WHERE SLEEP(30)=0" : "SELECT pg_sleep(30)";
        var sleep = cmd.ExecuteScalarAsync();
        for (int i = 0; i < 40 && !(await ops.Sessions(db, default)).Any(x => x.Id == id && x.Query == cmd.CommandText); i++)
            await Task.Delay(50);
        // The page stops sessions over a side connection, so the session's own connection is named explicitly.
        await Assert.ThrowsAsync<InvalidOperationException>(() => ops.Stop(db, id, false, default, protectedId: id));
        await ops.Stop(db, id, false, default);
        await Assert.ThrowsAnyAsync<DbException>(() => sleep.WaitAsync(TimeSpan.FromSeconds(5)));
        cmd.CommandText = "SELECT 1";
        await cmd.ExecuteScalarAsync();
        await ops.Stop(db, id, true, default);
        await Task.Delay(200);
        await Assert.ThrowsAnyAsync<Exception>(() => cmd.ExecuteScalarAsync());

        var user = new Account("rowpeek_u1", server.MySql ? "%" : "");
        var target = new GrantTarget("TABLE", Scratch, "items");
        server.Exec($"CREATE TABLE {server.Table("items")}(id INT)");
        const string secret = "Rp24!secret'pass";
        Task Apply(AdminSql sql) => ops.Apply(db, sql, log, default);
        await Apply(ops.Password(user, secret, true));
        try
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(ops.Password(user, secret, true)));
            Assert.DoesNotContain("secret", failure.Message);
            Assert.Contains(await ops.Users(db, default), x => x.Name == user.Name);
            Assert.Contains(target, await ops.Targets(db, default));
            if (!server.MySql) await Apply(ops.Grant(user, new("SCHEMA", Scratch), ["USAGE"]));
            await Apply(ops.Grant(user, target, ["SELECT"]));
            Assert.Contains(await ops.Privileges(db, user, default), x => x.Target == target && x.Rights.Contains("SELECT"));
            var profile = p with { User = user.Name, Password = secret };
            using var login = profile.CreateConnection();
            await login.OpenAsync();
            using var query = login.CreateCommand();
            query.CommandText = $"SELECT * FROM {server.Table("items")}";
            await query.ExecuteScalarAsync();
            await Apply(ops.Grant(user, target, ["SELECT"], true));
            await Assert.ThrowsAnyAsync<DbException>(() => query.ExecuteScalarAsync());
            if (!server.MySql) await Apply(ops.Grant(user, new("SCHEMA", Scratch), ["USAGE"], true));
            await Apply(ops.Password(user, secret + "2", false));
            Assert.DoesNotContain(log.Entries(), e => e.ToString()!.Contains("secret"));
        }
        finally
        {
            server.Exec($"DROP TABLE {server.Table("items")}");
            await Apply(ops.Drop(user));
        }
    }
}
