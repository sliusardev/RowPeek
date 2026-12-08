using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ReadOnlyTests
{
    private static Profile Shop(bool readOnly = false, params string[] schemas) =>
        new(Guid.NewGuid(), "shop", Engine.MySQL, "127.0.0.1", 3306, "root", "", false, true, readOnly, schemas.Length == 0 ? null : schemas);

    [Theory]
    [InlineData("SET SESSION TRANSACTION READ WRITE", true)]
    [InlineData("begin  read\nwrite", true)]
    [InlineData("SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE", true)]
    [InlineData("SET @@session.tx_read_only = 0", true)]
    [InlineData("SELECT set_config('default_transaction_read_only', 'off', false)", true)]
    [InlineData("SELECT * FROM readers WHERE note = 'write'", false)]
    public void Sql_that_switches_a_session_to_read_write_is_recognised(string sql, bool switches) =>
        Assert.Equal(switches, Profile.SwitchesReadOnly(sql));

    [Fact]
    public void A_connection_or_a_listed_database_is_read_only()
    {
        Assert.False(Shop().IsReadOnly("store"));
        Assert.True(Shop(true).IsReadOnly("store"));
        Assert.True(Shop(true).IsReadOnly(null));
        var p = Shop(false, "Store");
        Assert.True(p.IsReadOnly("store")); // MySQL database names compare without case
        Assert.False(p.IsReadOnly("blog"));
        Assert.False(p.IsReadOnly(null));
    }

    [Fact]
    public void Marking_and_unmarking_a_database_keeps_the_others()
    {
        var p = Shop().WithSchemaReadOnly("store", true).WithSchemaReadOnly("blog", true).WithSchemaReadOnly("STORE", true);
        Assert.Equal(["blog", "STORE"], p.ReadOnlySchemas);
        p = p.WithSchemaReadOnly("blog", false).WithSchemaReadOnly("store", false);
        Assert.Null(p.ReadOnlySchemas);
    }

    [Fact]
    public void Settings_survive_saving_and_old_profiles_still_load()
    {
        var p = Shop(true, "store");
        var back = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(p))!;
        Assert.True(back.ReadOnly);
        Assert.Equal(["store"], back.ReadOnlySchemas);
        var old = JsonSerializer.Deserialize<Profile>("""{"Id":"6f1c0e1e-1b7a-4f0e-9d39-2a0b1d3c4e5f","Name":"x","Engine":0,"Host":"h","Port":3306,"User":"u","Database":"","Remote":false}""")!;
        Assert.False(old.ReadOnly);
        Assert.Null(old.ReadOnlySchemas);
    }

    [Fact]
    public async Task A_read_only_SQLite_connection_refuses_writes()
    {
        var p = MainWindowTests.FileDatabase() with { ReadOnly = true };
        try
        {
            using (var db = p.CreateConnection())
            {
                await p.Open(db, default);
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM users";
                Assert.Equal(2L, await cmd.ExecuteScalarAsync());
                cmd.CommandText = "DELETE FROM users";
                await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
            }
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(p.Database); }
    }

    private static async Task<(MainWindow W, MainWindow.Session S)> Connected(Profile p)
    {
        var w = new MainWindow();
        w.Show();
        var s = w.AddSession(p);
        await w.Connect(s);
        Dispatcher.UIThread.RunJobs();
        return (w, s);
    }

    private static void Cleanup(MainWindow w, Profile p)
    {
        w.Close();
        SqliteConnection.ClearAllPools();
        try { File.Delete(p.Database); } catch (IOException) { }
    }

    private static bool Enabled(ContextMenu menu, string key) =>
        menu.Items.OfType<MenuItem>().Single(m => (string?)m.Header == Lang.T(key)).IsEnabled;

    [AvaloniaFact]
    public async Task A_read_only_connection_locks_tables_menus_and_drops()
    {
        var p = MainWindowTests.FileDatabase() with { ReadOnly = true };
        var (w, s) = await Connected(p);
        try
        {
            await w.OpenTable(s, new TableName("main", "users"));
            var page = Assert.IsType<DataPage>(w.tabs.SelectedContent);
            Assert.True(page.Locked);
            Assert.True(page.Grid().IsReadOnly);
            Assert.Equal(Lang.T("Read-only"), page.state.Text);

            var schema = s.Node.Items.OfType<TreeViewItem>().Single();
            var menu = w.ContextMenuFor(schema);
            Assert.False(Enabled(menu, "Drop all tables…"));
            Assert.False(Enabled(menu, "Run SQL file…"));
            Assert.True(Enabled(menu, "Export schema…"));
            Assert.False(Enabled(w.ContextMenuFor(schema.Items.OfType<TreeViewItem>().First()), "Drop table…"));

            bool asked = false;
            await w.DropTables(s, [new TableName("main", "users")], false, _ => { asked = true; return Task.FromResult<IReadOnlyList<string>?>(null); });
            Assert.False(asked);
            Assert.Contains(Lang.T("The connection is read-only."), w.status.Text);
        }
        finally { Cleanup(w, p); }
    }

    [AvaloniaFact]
    public async Task Database_settings_mark_one_database_read_only()
    {
        var p = MainWindowTests.FileDatabase();
        var (w, s) = await Connected(p);
        try
        {
            await w.OpenTable(s, new TableName("main", "users"));
            var page = Assert.IsType<DataPage>(w.tabs.SelectedContent);
            Assert.False(page.Locked);

            SchemaSettingsDialog? seen = null;
            await w.SchemaSettings(s, "main", d => { seen = d; d.readOnly.IsChecked = true; return Task.FromResult<bool?>(true); });
            Assert.NotNull(seen);
            Assert.True(seen!.readOnly.IsEnabled);
            Assert.True(s.Profile.IsReadOnly("main"));
            Assert.True(page.Locked);
            Assert.True(ProfileStore.Load().Single(x => x.Id == p.Id).IsReadOnly("main")); // remembered
            var schema = s.Node.Items.OfType<TreeViewItem>().Single();
            Assert.True(((MainWindow.HeaderState)((Control)schema.Header!).Tag!).Locked);
            Assert.False(Enabled(w.ContextMenuFor(schema), "Empty all tables…"));

            await w.SchemaSettings(s, "main", _ => Task.FromResult<bool?>(false));
            Assert.False(s.Profile.IsReadOnly("main"));
            Assert.False(page.Locked);
            Assert.False(((MainWindow.HeaderState)((Control)schema.Header!).Tag!).Locked);
        }
        finally { ProfileStore.Delete(p.Id); Cleanup(w, p); }
    }

    [AvaloniaFact]
    public async Task A_database_with_unsaved_edits_is_not_locked()
    {
        var p = MainWindowTests.FileDatabase();
        var (w, s) = await Connected(p);
        try
        {
            await w.OpenTable(s, new TableName("main", "users"));
            var page = (DataPage)w.tabs.SelectedContent!;
            page.Rows()[0][1].Set("Grace");
            await w.SchemaSettings(s, "main", _ => Task.FromResult<bool?>(true));
            Assert.False(s.Profile.IsReadOnly("main"));
            Assert.False(page.Locked);
        }
        finally { page_undo(w); Cleanup(w, p); }

        static void page_undo(MainWindow w) =>
            ((DataPage)w.tabs.SelectedContent!).undo.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }

    [AvaloniaFact]
    public void The_settings_dialog_cannot_unlock_a_read_only_connection()
    {
        var d = new SchemaSettingsDialog(Shop(true), "store", 12);
        Assert.True(d.readOnly.IsChecked);
        Assert.False(d.readOnly.IsEnabled);
        Assert.False(d.ok.IsEnabled);
    }

    [AvaloniaFact]
    public void The_connection_dialog_shows_and_keeps_the_read_only_choice()
    {
        var d = new ProfileDialog(Shop(true, "store"));
        Assert.True(d.readOnly.IsChecked);
        d.Close();
    }
}
