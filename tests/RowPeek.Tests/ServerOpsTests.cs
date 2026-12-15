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

    [AvaloniaFact]
    public void Session_and_user_confirmations_name_a_production_connection()
    {
        using var sqlite = new Sqlite();
        var owner = new MainWindow();
        var server = owner.AddSession(sqlite.Profile with { Id = Guid.NewGuid(), Name = "shop", Engine = Engine.MySQL, Tier = DeploymentTier.Production });
        var sessions = new SessionsPage(owner, server);
        var row = new ServerSession(7, "app", "10.0.0.1", "orders", "Query", "", "", 3, "SELECT 1", false, false, false);
        string message = sessions.StopMessage(row, true);
        Assert.StartsWith($"{Lang.T("Production")} · shop · orders", message);
        Assert.Contains(Lang.T("Close session {0} ({1})? Its open transaction is rolled back.", 7, "app"), message);
        Assert.Equal($"{Lang.T("Production")} · shop · app@%", new UsersPage(owner, server).Banner("app@%"));
        owner.Close();
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Quotes_accounts_and_masks_secrets(bool mysql)
    {
        var p = new Profile(Guid.Empty, "", mysql ? Engine.MySQL : Engine.PostgreSQL, "", 0, "", "", false);
        var ops = new ServerOps(p);
        var user = new Account("o'brien\"x", "%");
        string name = mysql ? "`o'brien\"x`@`%`" : "\"o'brien\"\"x\"";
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
        // PostgreSQL needs USAGE on a schema before a table right in it works; a revoke leaves the schema alone.
        string usage = $"GRANT USAGE ON SCHEMA \"sales\" TO {name};";
        if (mysql) Assert.DoesNotContain("USAGE", ops.Grant(user, target, ["SELECT"]).Sql);
        else
        {
            Assert.StartsWith(usage, ops.Grant(user, target, ["SELECT"]).Sql);
            Assert.StartsWith(usage, ops.Grant(user, new GrantTarget("ALL TABLES", "sales"), ["SELECT"]).Sql);
            Assert.DoesNotContain("USAGE", ops.Grant(user, target, ["SELECT"], true).Sql);
            Assert.DoesNotContain("USAGE", ops.Grant(user, new GrantTarget("TABLE", "public", "t"), ["SELECT"]).Sql);
        }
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
            if (!server.MySql)
            {
                // CONNECT comes through PUBLIC: listed, but not as the role's own grant it could revoke.
                var inherited = await ops.Privileges(db, user, default);
                Assert.Contains(inherited, x => x.Target == null && x.Object.EndsWith("(PUBLIC)") && x.Rights.Contains("CONNECT"));
                Assert.DoesNotContain(inherited, x => x.Target?.Kind == "DATABASE");
                await Apply(ops.Grant(user, new("DATABASE", p.Database), ["CREATE"]));
                Assert.Contains(await ops.Privileges(db, user, default), x => x.Target == new GrantTarget("DATABASE", p.Database) && x.Rights == "CREATE");
                await Apply(ops.Grant(user, new("DATABASE", p.Database), ["CREATE"], true));
            }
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

    [EngineTheory, InlineData("mysql")]
    public async Task MariaDb_roles_are_named_without_a_host_and_have_no_password(string engine)
    {
        using var server = new Server(engine);
        var ops = new ServerOps(server.Profile);
        var log = new OperationLog().Start("test", "");
        bool maria = server.Db.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
        server.Exec("CREATE ROLE rp_role");
        try
        {
            var role = Assert.Single(await ops.Users(server.Db, default), a => a.Name == "rp_role");
            Assert.Equal(maria, role.Role);
            if (!maria) return;
            Assert.Equal("", role.Host);
            Assert.Throws<InvalidOperationException>(() => ops.Password(role, "x", false));
            server.Exec($"CREATE TABLE {server.Table("rr")}(id int)");
            var target = new GrantTarget("TABLE", Scratch, "rr");
            await ops.Apply(server.Db, ops.Grant(role, target, ["SELECT"]), log, default);
            Assert.Contains(await ops.Privileges(server.Db, role, default), x => x.Target == target);
            Assert.Equal("DROP ROLE `rp_role`;", ops.Drop(role).Sql);
            await ops.Apply(server.Db, ops.Drop(role), log, default);
            Assert.DoesNotContain(await ops.Users(server.Db, default), a => a.Name == "rp_role");
        }
        finally { server.Exec("DROP ROLE IF EXISTS rp_role"); }
    }

    [EngineTheory, InlineData("mysql")]
    public async Task Accounts_with_quotes_and_backslashes_work_under_no_backslash_escapes(string engine)
    {
        using var server = new Server(engine);
        var p = server.Profile;
        var ops = new ServerOps(p);
        var db = server.Db;
        var log = new OperationLog().Start("test", "");
        server.Exec("SET SESSION sql_mode = CONCAT(@@SESSION.sql_mode, ',NO_BACKSLASH_ESCAPES')");
        var user = new Account("rp_o'b\\x", "%");
        const string secret = "Rp24!se\\cr'et";
        var target = new GrantTarget("TABLE", Scratch, "nbe");
        server.Exec($"CREATE TABLE {server.Table("nbe")}(id INT)");
        Task Apply(AdminSql sql) => ops.Apply(db, sql, log, default);
        await Apply(ops.Password(user, secret, true));
        try
        {
            Assert.Contains("NO_BACKSLASH_ESCAPES", server.Scalar("SELECT @@SESSION.sql_mode"));
            Assert.Contains(await ops.Users(db, default), x => x.Name == user.Name);
            await Apply(ops.Grant(user, target, ["SELECT"]));
            Assert.Contains(await ops.Privileges(db, user, default), x => x.Target == target && x.Rights.Contains("SELECT"));
            using var login = (p with { User = user.Name, Password = secret }).CreateConnection();
            await login.OpenAsync();
        }
        finally
        {
            server.Exec($"DROP TABLE {server.Table("nbe")}");
            await Apply(ops.Drop(user));
        }
    }
}
