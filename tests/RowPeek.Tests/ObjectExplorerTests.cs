using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ObjectExplorerTests
{
    private static async Task<(MainWindow W, MainWindow.Session S)> Connected()
    {
        var w = new MainWindow();
        w.Show();
        var s = w.AddSession(MainWindowTests.FileDatabase());
        await w.Connect(s);
        Dispatcher.UIThread.RunJobs();
        return (w, s);
    }

    private static List<string> Tables(MainWindow.Session s) => s.Node.Items.OfType<TreeViewItem>()
        .SelectMany(i => i.Items.OfType<TreeViewItem>()).Select(i => ((MainWindow.TableNode)i.Tag!).Table.Table).ToList();

    private static void Cleanup(string file)
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(file); } catch (IOException) { }
    }

    [AvaloniaFact]
    public async Task Attach_creates_a_schema_and_logs_it()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        try
        {
            await w.CreateSchema(s, d => { d.name.Text = "spare"; d.file!.Text = file; return Task.FromResult(d.Sql); });
            Assert.Contains(s.Node.Items.OfType<TreeViewItem>(), i => i.Tag is MainWindow.SchemaNode { Schema: "spare" });
            Assert.Equal(OperationState.Succeeded, w.log.Operations[^1].State);
            Assert.True(File.Exists(file));
            Assert.Contains(w.log.Operations[^1].Entries(), e => e.Text == Lang.T("Created database file {0}", file));
        }
        finally { w.Close(); Cleanup(file); }
    }

    [AvaloniaFact]
    public async Task Console_edits_protect_tables_and_clean_results_are_invalidated()
    {
        var (w, s) = await Connected();
        var console = w.NewConsole(s, null, "SELECT * FROM users")!;
        await console.RunSaved();
        var result = Assert.IsType<DataPage>(console.ResultEditor);
        result.Rows()[0][1].Set("Grace");
        TableName[] tables = [new("main", "users")];
        foreach (bool truncate in new[] { true, false })
            await w.DropTables(s, tables, truncate, _ => throw new Exception("Unexpected confirmation"));
        Assert.True(console.HasChanges);
        result.Revert();
        await w.DropTables(s, tables, true, d => Task.FromResult<IReadOnlyList<string>?>(d.Statements));
        Assert.Null(console.ResultEditor);
        Assert.Null(console.results.Shown);
        Assert.Single(w.tabs.Items);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Dropping_a_table_closes_its_tab_and_refreshes_the_tree()
    {
        var (w, s) = await Connected();
        await w.OpenTable(s, new TableName("main", "users"));
        DropDialog? seen = null;
        await w.DropTables(s, [new TableName("main", "users")], false, d =>
        {
            seen = d;
            d.confirm!.Text = "users";
            return Task.FromResult<IReadOnlyList<string>?>(d.Statements);
        });
        Assert.NotNull(seen);
        Assert.Equal(["posts"], Tables(s));
        Assert.Empty(w.tabs.Items);
        Assert.Contains(w.log.Operations[^1].Entries(), e => e.Text == "DROP TABLE \"main\".\"users\"");
        w.Close();
    }

    [AvaloniaFact]
    public async Task Truncate_reloads_the_open_table_and_warns_about_unsaved_changes()
    {
        var (w, s) = await Connected();
        await w.OpenTable(s, new TableName("main", "users"));
        var page = (DataPage)w.tabs.SelectedContent!;
        page.Rows()[0][1].Set("Grace");
        await w.DropTables(s, [new TableName("main", "users")], true, d =>
        {
            Assert.Contains(d.Window.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == Lang.T("Unsaved changes in {0} will be lost.", "users"));
            d.confirm!.Text = "users";
            return Task.FromResult<IReadOnlyList<string>?>(d.Statements);
        });
        Assert.Single(w.tabs.Items);
        Assert.Empty(page.Rows());
        Assert.False(page.HasChanges);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Cancelled_dialog_changes_nothing()
    {
        var (w, s) = await Connected();
        await w.DropTables(s, [new TableName("main", "users"), new TableName("main", "posts")], false,
            _ => Task.FromResult<IReadOnlyList<string>?>(null));
        Assert.Equal(["posts", "users"], Tables(s));
        Assert.Empty(w.log.Operations);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Protected_schema_has_disabled_menu_items_and_detach_works_for_others()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        try
        {
        await w.CreateSchema(s, d => { d.name.Text = "spare"; d.file!.Text = file; return Task.FromResult(d.Sql); });
        var main = s.Node.Items.OfType<TreeViewItem>().Single(i => i.Tag is MainWindow.SchemaNode { Schema: "main" });
        var drop = w.ContextMenuFor(main).Items.OfType<MenuItem>().Single(m => (string?)m.Header == Lang.T("Drop schema…"));
        Assert.False(drop.IsEnabled);
        var console = w.NewConsole(s, null, "SELECT * FROM spare.items")!;
        await w.Work(s, async token =>
        {
            using var cmd = s.Database!.CreateCommand();
            cmd.CommandText = "CREATE TABLE spare.items(id INTEGER PRIMARY KEY, title TEXT); INSERT INTO spare.items VALUES (1,'a')";
            await cmd.ExecuteNonQueryAsync(token);
        });
        await console.RunSaved();
        var result = Assert.IsType<DataPage>(console.ResultEditor);
        result.Rows()[0][1].Set("b");
        await w.DropSchema(s, "spare", _ => throw new Exception("Unexpected confirmation"));
        Assert.True(console.HasChanges);
        result.Revert();
        await w.DropSchema(s, "spare", d => Task.FromResult<IReadOnlyList<string>?>(d.Statements));
        Assert.Null(console.ResultEditor);
        Assert.DoesNotContain(s.Node.Items.OfType<TreeViewItem>(), i => i.Tag is MainWindow.SchemaNode { Schema: "spare" });
        }
        finally { w.Close(); Cleanup(file); }
    }

    [AvaloniaFact]
    public async Task Multi_selection_offers_bulk_actions()
    {
        var (w, s) = await Connected();
        var tree = w.FindControl<TreeView>("tree")!;
        var items = s.Node.Items.OfType<TreeViewItem>().Single().Items.OfType<TreeViewItem>().ToList();
        foreach (var i in items) tree.SelectedItems.Add(i);
        Assert.Equal(2, w.SelectedTables(s).Count);
        var headers = w.ContextMenuFor(items[0]).Items.OfType<MenuItem>().Select(m => (string?)m.Header).ToList();
        Assert.Contains(Lang.T("Drop tables ({0})…", 2), headers);
        Assert.Contains(Lang.T("Empty tables ({0})…", 2), headers);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Failed_drop_closes_only_dropped_tabs_and_refreshes_the_tree()
    {
        var (w, s) = await Connected();
        await w.OpenTable(s, new TableName("main", "posts"));
        await w.OpenTable(s, new TableName("main", "users"));
        var users = (DataPage)w.tabs.SelectedContent!;
        users.Rows()[0][1].Set("edited");
        await w.DropTables(s, [new TableName("main", "posts")], false,
            _ => Task.FromResult<IReadOnlyList<string>?>(["DROP TABLE \"main\".\"posts\"", "DROP TABLE \"main\".\"ghost\""]));
        Assert.Equal(["users"], Tables(s));
        Assert.Single(w.tabs.Items);
        Assert.True(users.HasChanges);
        Assert.Equal(OperationState.Failed, w.log.Operations[^1].State);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Failed_truncate_keeps_unsaved_edits()
    {
        var (w, s) = await Connected();
        await w.OpenTable(s, new TableName("main", "users"));
        var page = (DataPage)w.tabs.SelectedContent!;
        page.Rows()[0][1].Set("Grace");
        await w.DropTables(s, [new TableName("main", "users")], true,
            _ => Task.FromResult<IReadOnlyList<string>?>(["DELETE FROM \"main\".\"ghost\""]));
        Assert.True(page.HasChanges);
        Assert.Equal(OperationState.Failed, w.log.Operations[^1].State);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Delete_key_flow_drops_the_selected_table()
    {
        var (w, s) = await Connected();
        var tree = w.FindControl<TreeView>("tree")!;
        var item = s.Node.Items.OfType<TreeViewItem>().Single().Items.OfType<TreeViewItem>().Single(i => ((MainWindow.TableNode)i.Tag!).Table.Table == "posts");
        tree.SelectedItem = item;
        DropDialog? seen = null;
        await w.DropSelected((MainWindow.TableNode)item.Tag!, d => { seen = d; if (d.confirm != null) d.confirm.Text = "posts"; return Task.FromResult<IReadOnlyList<string>?>(d.Statements); });
        Assert.NotNull(seen);
        Assert.Equal(["users"], Tables(s));
        w.Close();
    }

    [AvaloniaFact]
    public async Task Dropping_a_protected_schema_does_nothing()
    {
        var (w, s) = await Connected();
        bool asked = false;
        await w.DropSchema(s, "main", _ => { asked = true; return Task.FromResult<IReadOnlyList<string>?>(null); });
        Assert.False(asked);
        Assert.Empty(w.log.Operations);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Attaching_a_missing_file_creates_it()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        try
        {
            Assert.False(File.Exists(file));
            await w.CreateSchema(s, d => { d.name.Text = "fresh"; d.file!.Text = file; return Task.FromResult(d.Sql); });
            Assert.True(File.Exists(file));
            Assert.Contains(s.Node.Items.OfType<TreeViewItem>(), i => i.Tag is MainWindow.SchemaNode { Schema: "fresh" });
        }
        finally { w.Close(); Cleanup(file); }
    }

    private static SqliteConnection Open(string file)
    {
        var c = new SqliteConnection($"Data Source={file};Pooling=False");
        c.Open();
        return c;
    }

    [AvaloniaFact]
    public async Task Same_named_tables_in_two_schemas_get_qualified_labels()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        try
        {
            using (var c = Open(file)) { using var cmd = c.CreateCommand(); cmd.CommandText = "CREATE TABLE users(id INTEGER)"; cmd.ExecuteNonQuery(); }
            await w.CreateSchema(s, d => { d.name.Text = "other"; d.file!.Text = file; return Task.FromResult(d.Sql); });
            var tree = w.FindControl<TreeView>("tree")!;
            var nodes = s.Node.Items.OfType<TreeViewItem>().SelectMany(i => i.Items.OfType<TreeViewItem>())
                .Where(i => ((MainWindow.TableNode)i.Tag!).Table.Table == "users").ToList();
            Assert.Equal(2, nodes.Count);
            tree.SelectedItem = nodes[0];
            DropDialog? seen = null;
            await w.DropTables(s, [((MainWindow.TableNode)nodes[0].Tag!).Table], false, d => { seen = d; return Task.FromResult<IReadOnlyList<string>?>(null); });
            Assert.NotNull(seen);
            var schema = ((MainWindow.TableNode)nodes[0].Tag!).Table.Schema;
            Assert.Equal($"{schema}.users", seen!.Expected);
        }
        finally { w.Close(); Cleanup(file); }
    }

    [AvaloniaFact]
    public async Task Failed_attach_removes_the_file_it_created()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        try
        {
            // "main" is already in use, so the ATTACH fails after the file was created.
            await w.CreateSchema(s, d => { d.name.Text = "main"; d.file!.Text = file; return Task.FromResult(d.Sql); });
            Assert.Equal(OperationState.Failed, w.log.Operations[^1].State);
            Assert.False(File.Exists(file));
        }
        finally { w.Close(); Cleanup(file); }
    }

    [AvaloniaFact]
    public async Task Delete_with_mixed_selection_targets_the_tables()
    {
        var (w, s) = await Connected();
        var tree = w.FindControl<TreeView>("tree")!;
        var table = s.Node.Items.OfType<TreeViewItem>().Single().Items.OfType<TreeViewItem>().First();
        tree.SelectedItems.Clear();
        tree.SelectedItems.Add(s.Node);
        tree.SelectedItems.Add(table);
        Assert.Equal(table.Tag, w.DeleteTarget(s.Node));
        w.Close();
    }

    [AvaloniaFact]
    public async Task Expanded_schemas_survive_refresh()
    {
        var (w, s) = await Connected();
        var schema = s.Node.Items.OfType<TreeViewItem>().Single();
        schema.IsExpanded = false;
        await w.RefreshTree(s);
        s.Node.Items.OfType<TreeViewItem>().Single().IsExpanded = true;
        await w.RefreshTree(s);
        Assert.True(s.Node.Items.OfType<TreeViewItem>().Single().IsExpanded);
        w.Close();
    }

    [AvaloniaFact]
    public void PostgreSQL_schema_names_differing_in_case_are_separate_nodes()
    {
        var w = new MainWindow();
        w.Show();
        var s = w.AddSession(new Profile(Guid.NewGuid(), "pg", Engine.PostgreSQL, "127.0.0.1", 5432, "u", "d", false));
        w.FillTree(s, ["foo", "Foo"], [new TableName("foo", "a"), new TableName("Foo", "b")]);
        var nodes = s.Node.Items.OfType<TreeViewItem>().ToList();
        Assert.Equal(2, nodes.Count);
        Assert.Equal("foo", ((MainWindow.SchemaNode)nodes[0].Tag!).Schema);
        Assert.Equal("Foo", ((MainWindow.SchemaNode)nodes[1].Tag!).Schema);
        Assert.Equal(["a"], nodes[0].Items.OfType<TreeViewItem>().Select(i => ((MainWindow.TableNode)i.Tag!).Table.Table));
        Assert.Equal(["b"], nodes[1].Items.OfType<TreeViewItem>().Select(i => ((MainWindow.TableNode)i.Tag!).Table.Table));
        w.Close();
    }
}
