using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace RowPeek.Tests;

public class SchemaObjectsTests
{
    [AvaloniaFact]
    public async Task Lazy_folders_search_and_read_only_view()
    {
        using var f = new Sqlite();
        f.Exec("CREATE VIEW inventory AS SELECT * FROM many; CREATE TRIGGER log_insert AFTER INSERT ON many BEGIN INSERT INTO audit VALUES('added'); END");
        var w = new MainWindow();
        w.Show();
        var s = w.AddSession(f.Profile);
        s.Database = f.Db;
        var (schemas, tables) = await w.Catalog(s, default);
        w.FillTree(s, schemas, tables);
        var groups = s.Node.Items.OfType<TreeViewItem>().ToList();
        Assert.IsType<MainWindow.TableNode>(Assert.Single(groups[1].Items.OfType<TreeViewItem>()).Tag);
        var views = groups[0].Items.OfType<TreeViewItem>().ElementAt(1);
        Assert.False(((TreeViewItem)views.Items[0]!).IsEnabled);
        await w.ReadFolder(s, views);
        w.FindControl<TextBox>("treeSearch")!.Text = "inventory";
        Assert.IsType<MainWindow.ObjectNode>(w.FirstMatch()!.Tag);
        await s.WhenIdle;
        await w.OpenTable(s, new("main", "inventory"), view: true);
        Assert.True(w.tabs.SelectedContent != null, s.Status?.Invoke());
        var page = Assert.IsType<DataPage>(w.tabs.SelectedContent);
        page.Locked = false;
        Assert.True(page.Locked);
        foreach (var kind in new[] { "views", "triggers" })
        {
            var obj = Assert.Single(await SchemaObjects.List(f.Db, f.Profile, "main", kind, default));
            Assert.Contains(obj.Name, await SchemaObjects.Ddl(f.Db, f.Profile, obj, default));
            f.Exec(SchemaObjects.DropSql(f.Profile, obj));
            Assert.Empty(await SchemaObjects.List(f.Db, f.Profile, "main", kind, default));
        }
        w.Close();
    }
}
