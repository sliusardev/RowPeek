using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class SecretsTests
{
    private static MemorySecretStore Memory => (MemorySecretStore)Secrets.Store!;

    private static Profile Shop(bool save, SshSettings? ssh = null) =>
        new(Guid.NewGuid(), "shop", Engine.MySQL, "db", 3306, "app", "shop", false, Ssh: ssh, SavePassword: save);

    [Fact]
    public void Saved_passwords_come_back_and_are_forgotten()
    {
        var p = Shop(true, new SshSettings("bastion", 22, "deploy", null));
        p = p with { Remote = true, TlsCert = "client.pfx", TlsKeyPassword = "key-pw" };
        p.Password = "db-pw";
        p.SshPassword = "ssh-pw";
        Secrets.Save(p);

        var later = p with { };
        later.TlsKeyPassword = later.Password = later.SshPassword = "";
        Assert.True(Secrets.Load(later));
        Assert.Equal("key-pw", later.TlsKeyPassword);
        Assert.Equal("db-pw", later.Password);
        Assert.Equal("ssh-pw", later.SshPassword);

        later.Password = "typed";
        Secrets.Load(later); // a password already known is not replaced
        Assert.Equal("typed", later.Password);

        Secrets.Save(p with { SavePassword = false }); // turning the option off removes them
        Assert.DoesNotContain(Memory.Items.Keys, k => k.Contains(p.Id.ToString()));
    }

    [Fact]
    public void An_empty_password_removes_the_entry_and_profiles_without_the_option_read_nothing()
    {
        var p = Shop(true);
        p.Password = "pw";
        Secrets.Save(p);
        p.Password = "";
        Secrets.Save(p);
        Assert.DoesNotContain(Memory.Items.Keys, k => k.Contains(p.Id.ToString()));

        Memory.Items[$"RowPeek/{p.Id}/db"] = "stale";
        var off = Shop(false) with { Id = p.Id };
        Assert.True(Secrets.Load(off));
        Assert.Equal("", off.Password);
        Secrets.Forget(p.Id);
        Assert.DoesNotContain(Memory.Items.Keys, k => k.Contains(p.Id.ToString()));
    }

    [Fact]
    public void Passwords_that_were_never_read_are_not_cleared()
    {
        var p = Shop(true, new SshSettings("bastion", 22, "deploy", null));
        p = p with { Remote = true, TlsCert = "client.pfx", TlsKeyPassword = "key-pw" };
        p.Password = "db-pw";
        p.SshPassword = "ssh-pw";
        Secrets.Save(p);
        // The store was locked when the settings dialog opened, so its fields came up empty: saving keeps the entries.
        var edited = p with { Name = "renamed" };
        edited.Password = edited.SshPassword = "";
        Secrets.Save(edited, clearEmpty: false);
        Assert.Equal("db-pw", Memory.Items[$"RowPeek/{p.Id}/db"]);
        Assert.Equal("ssh-pw", Memory.Items[$"RowPeek/{p.Id}/ssh"]);
        edited.Password = "new";
        Secrets.Save(edited, clearEmpty: false);
        Assert.Equal("new", Memory.Items[$"RowPeek/{p.Id}/db"]);
        Secrets.Forget(p.Id);
    }

    [AvaloniaFact]
    public async Task A_warning_left_by_an_operation_stays_in_the_status_bar()
    {
        var w = new MainWindow();
        w.Show();
        try
        {
            var s = w.AddSession(Shop(false));
            await w.Work(s, _ => Task.CompletedTask);
            Assert.Null(s.Status);
            await w.Work(s, _ => { s.Status = () => "warning"; return Task.CompletedTask; });
            Assert.Equal("warning", s.Status?.Invoke());
        }
        finally { w.Close(); }
    }

    [Fact]
    public void A_locked_store_is_reported_not_thrown_on_load()
    {
        var p = Shop(true);
        p.Password = "pw";
        Memory.Broken = true;
        try
        {
            var fresh = Shop(true);
            Assert.False(Secrets.Load(fresh));
            Assert.Equal("", fresh.Password);
            Assert.Throws<InvalidOperationException>(() => Secrets.Save(p));
        }
        finally { Memory.Broken = false; }
    }

    [Fact]
    public void The_option_is_kept_in_the_profile_but_no_password_is()
    {
        var p = Shop(true);
        p.Password = "very-secret";
        string json = JsonSerializer.Serialize(p);
        Assert.DoesNotContain("very-secret", json);
        Assert.True(JsonSerializer.Deserialize<Profile>(json)!.SavePassword);
        var legacy = JsonSerializer.Deserialize<Profile>("""{"Id":"6f1c1b8e-6f43-4f7e-9f8f-1f2e3d4c5b6a","Name":"old","Engine":0,"Host":"h","Port":3306,"User":"u","Database":"d","Remote":false}""")!;
        Assert.False(legacy.SavePassword);
    }

    [AvaloniaFact]
    public void The_profile_dialog_reads_the_option_and_disables_it_without_a_store()
    {
        var d = new ProfileDialog(Shop(true));
        Assert.True(d.savePassword.IsEnabled);
        Assert.True(d.savePassword.IsChecked);
        Assert.True(d.saveSshPassword.IsChecked);
        // Both boxes stand for the one setting: clearing the SSH one clears the other too.
        d.saveSshPassword.IsChecked = false;
        Assert.False(d.savePassword.IsChecked);
        Assert.False(d.Read(true)!.SavePassword);
        d.savePassword.IsChecked = true;
        Assert.True(d.saveSshPassword.IsChecked);
        Assert.True(d.Read(true)!.SavePassword);
        d.Close();

        var store = Secrets.Store;
        Secrets.Store = null;
        try
        {
            var none = new ProfileDialog(Shop(true));
            Assert.False(none.savePassword.IsEnabled);
            Assert.False(none.saveSshPassword.IsEnabled);
            // A run without a store (e.g. secret-tool missing from PATH) does not turn the setting off for good.
            Assert.True(none.Read(true)!.SavePassword);
            Assert.False(new ProfileDialog(Shop(false)).Read(true)!.SavePassword);
            none.Close();
        }
        finally { Secrets.Store = store; }
    }

    [AvaloniaFact]
    public async Task The_password_prompt_returns_the_save_choice()
    {
        var owner = new Window();
        owner.Show();
        var prompt = Dialogs.PasswordWindow(Shop(false), "Access denied");
        var result = prompt.ShowDialog<PasswordAnswer?>(owner);
        var save = prompt.GetLogicalDescendants().OfType<CheckBox>().Single();
        Assert.True(save.IsVisible);
        Assert.False(save.IsChecked);
        save.IsChecked = true;
        prompt.GetLogicalDescendants().OfType<TextBox>().Single().Text = "pw";
        prompt.GetLogicalDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(new PasswordAnswer("pw", true), await result);
        owner.Close();
    }

    [Fact]
    public void Windows_credential_manager_round_trip()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new WindowsCredentialStore();
        string key = $"RowPeek/test/{Guid.NewGuid()}";
        try
        {
            Assert.Null(store.Read(key));
            store.Write(key, "пароль ✓ 1");
            Assert.Equal("пароль ✓ 1", store.Read(key));
            store.Write(key, "second");
            Assert.Equal("second", store.Read(key));
        }
        finally { store.Delete(key); }
        Assert.Null(store.Read(key));
        store.Delete(key); // deleting a missing entry is not an error
    }

    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task A_saved_password_connects_without_asking(string engine)
    {
        string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;
        var p = engine == "mysql"
            ? new Profile(Guid.NewGuid(), "mysql", Engine.MySQL, Env("ROWPEEK_MYSQL_HOST", "127.0.0.1"), int.Parse(Env("ROWPEEK_MYSQL_PORT", "3306")),
                Env("ROWPEEK_MYSQL_USER", "root"), "", false, SavePassword: true)
            : new Profile(Guid.NewGuid(), "pg", Engine.PostgreSQL, Env("ROWPEEK_PG_HOST", "127.0.0.1"), int.Parse(Env("ROWPEEK_PG_PORT", "5432")),
                Env("ROWPEEK_PG_USER", "postgres"), Env("ROWPEEK_PG_DATABASE", "postgres"), false, SavePassword: true);
        string password = Env(engine == "mysql" ? "ROWPEEK_MYSQL_PASSWORD" : "ROWPEEK_PG_PASSWORD", "");
        Memory.Items[$"RowPeek/{p.Id}/db"] = password;
        var w = new MainWindow();
        w.Show();
        try
        {
            var s = w.AddSession(p);
            await w.Connect(s);
            Assert.NotNull(s.Database);
            Assert.Equal(password, s.Profile.Password);
        }
        finally { w.Close(); Secrets.Forget(p.Id); }
    }
}
