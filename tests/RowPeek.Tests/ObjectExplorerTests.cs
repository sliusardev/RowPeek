using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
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

    [AvaloniaFact]
    public async Task Attach_creates_a_schema_and_logs_it()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        File.WriteAllBytes(file, []); // profiles open SQLite read-write without "create", so ATTACH needs an existing file
        await w.CreateSchema(s, d => { d.name.Text = "spare"; d.file!.Text = file; return Task.FromResult(d.Sql); });
        Assert.Contains(s.Node.Items.OfType<TreeViewItem>(), i => i.Tag is MainWindow.SchemaNode { Schema: "spare" });
        Assert.Equal(OperationState.Succeeded, w.log.Operations[^1].State);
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
        File.WriteAllBytes(file, []); // profiles open SQLite read-write without "create", so ATTACH needs an existing file
        await w.CreateSchema(s, d => { d.name.Text = "spare"; d.file!.Text = file; return Task.FromResult(d.Sql); });
        var main = s.Node.Items.OfType<TreeViewItem>().Single(i => i.Tag is MainWindow.SchemaNode { Schema: "main" });
        var drop = w.ContextMenuFor(main).Items.OfType<MenuItem>().Single(m => (string?)m.Header == Lang.T("Drop schema…"));
        Assert.False(drop.IsEnabled);
        await w.DropSchema(s, "spare", d => Task.FromResult<IReadOnlyList<string>?>(d.Statements));
        Assert.DoesNotContain(s.Node.Items.OfType<TreeViewItem>(), i => i.Tag is MainWindow.SchemaNode { Schema: "spare" });
        w.Close();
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
}
