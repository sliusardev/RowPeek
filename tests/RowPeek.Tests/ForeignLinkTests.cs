using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ForeignLinkTests
{
    private const string Schema = """
        CREATE TABLE "Users"(id INTEGER PRIMARY KEY, name TEXT);
        INSERT INTO "Users" VALUES(1, 'Ada'), (2, 'Linus');
        CREATE TABLE orders(id INTEGER PRIMARY KEY, user_id INTEGER REFERENCES users(id), "the note" TEXT);
        INSERT INTO orders VALUES(10, 1, 'a'), (11, 2, 'b'), (12, 1, 'c'), (13, NULL, 'd');
        CREATE TABLE lines(order_id INTEGER, n INTEGER, PRIMARY KEY(order_id, n), FOREIGN KEY(order_id) REFERENCES orders);
        CREATE TABLE staff(id INTEGER PRIMARY KEY, boss INTEGER REFERENCES staff(id));
        """;

    [Fact]
    public async Task Sqlite_links_point_both_ways_and_match_parent_names_without_case()
    {
        using var db = new Sqlite();
        db.Exec(Schema);
        var profile = db.Profile;

        var orders = await ForeignLinks.Load(db.Db, profile, new TableName("main", "orders"), default);
        var up = Assert.Single(orders, l => l.Child.Table == "orders");
        Assert.Equal(new TableName("main", "Users"), up.Parent); // the table's real name, not the one REFERENCES spells
        Assert.Equal(["user_id"], up.ChildColumns);
        Assert.Equal(["id"], up.ParentColumns);
        var down = Assert.Single(orders, l => l.Child.Table == "lines");
        Assert.Equal(["id"], down.ParentColumns); // REFERENCES orders: the primary key

        var staff = Assert.Single(await ForeignLinks.Load(db.Db, profile, new TableName("main", "staff"), default));
        Assert.Equal(staff.Child, staff.Parent);
        Assert.Empty(await ForeignLinks.Load(db.Db, profile, new TableName("main", "audit"), default));
    }

    [Fact]
    public void Filter_names_are_quoted_only_when_the_parser_needs_it()
    {
        Assert.Equal("user_id", DataPage.FilterIdentifier("user_id"));
        Assert.Equal("ім_я", DataPage.FilterIdentifier("ім_я"));
        Assert.Equal("\"the note\"", DataPage.FilterIdentifier("the note"));
        Assert.Equal("\"in\"", DataPage.FilterIdentifier("in"));
        Assert.Equal("\"a\"\"b\"", DataPage.FilterIdentifier("a\"b"));
    }

    private static async Task<(MainWindow Window, MainWindow.Session Session)> Connected()
    {
        var profile = MainWindowTests.FileDatabase();
        using (var c = new SqliteConnection($"Data Source={profile.Database};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE users;" + Schema;
            cmd.ExecuteNonQuery();
        }
        var window = new MainWindow();
        window.Show();
        var session = window.AddSession(profile);
        await window.Connect(session);
        Dispatcher.UIThread.RunJobs();
        return (window, session);
    }

    private static DataPage Selected(MainWindow w) => (DataPage)((TabItem)w.tabs.SelectedItem!).Content!;

    private static void Select(DataPage page, TableRow row, string column)
    {
        var grid = page.Grid();
        grid.SelectedItem = row;
        grid.CurrentColumn = grid.Columns[page.Column(column)];
    }

    [AvaloniaFact]
    public async Task Foreign_key_cell_opens_the_parent_row_and_the_parent_opens_its_child_rows()
    {
        var (window, s) = await Connected();
        try
        {
            await window.OpenTable(s, new TableName("main", "orders"));
            var orders = Selected(window);
            var rows = orders.Rows();
            Select(orders, rows[0], "the note");
            Assert.Null(orders.CurrentParentLink());

            Select(orders, rows[3], "user_id"); // NULL: nothing to go to
            var link = orders.CurrentParentLink();
            Assert.NotNull(link);
            Assert.Null(orders.ParentFilter(link, rows[3]));
            Assert.Equal("id = 2", orders.ParentFilter(link, rows[1]));

            Select(orders, rows[1], "user_id");
            await orders.OpenParent();
            Dispatcher.UIThread.RunJobs();
            var users = Selected(window);
            Assert.Equal(new TableName("main", "Users"), users.Table);
            Assert.Equal("id = 2", users.where.Text);
            Assert.Equal(["Linus"], users.Rows().Select(r => r[1].Text));

            // Back: the orders tab is reused and filtered to the user's orders.
            await window.Work(s, t => users.Show("", t));
            Dispatcher.UIThread.RunJobs();
            Select(users, users.Rows()[0], "name");
            var child = Assert.Single(users.Incoming());
            await users.OpenChildren(child);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(orders, Selected(window));
            Assert.Equal("user_id = 1", orders.where.Text);
            Assert.Equal([10L, 12L], orders.Rows().Select(r => Convert.ToInt64(r[0].Original)));
            Assert.Equal(2, window.tabs.Items.Count);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Context_menu_names_the_target_table_before_it_opens()
    {
        var (window, s) = await Connected();
        try
        {
            await window.OpenTable(s, new TableName("main", "orders"));
            var orders = Selected(window);
            Select(orders, orders.Rows()[1], "user_id");
            orders.Grid().RaiseEvent(new ContextRequestedEventArgs());
            Dispatcher.UIThread.RunJobs();
            var items = orders.Grid().ContextMenu!.Items.OfType<MenuItem>().ToList();
            Assert.Equal("Go to row in Users", items[0].Header);
            Assert.True(items[0].IsVisible && items[0].IsEnabled);
            Assert.True(items[1].IsVisible);
            Assert.Equal(["lines (order_id)"], items[1].Items.OfType<MenuItem>().Select(i => i.Header));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Self_reference_filters_the_same_tab_and_header_shows_the_target()
    {
        var (window, s) = await Connected();
        try
        {
            using (var c = new SqliteConnection($"Data Source={s.Profile.Database};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO staff VALUES(1, NULL), (2, 1), (3, 1), (4, 2)";
                cmd.ExecuteNonQuery();
            }
            await window.OpenTable(s, new TableName("main", "staff"));
            var staff = Selected(window);
            var header = (Grid)staff.Grid().Columns[staff.Column("boss")].Header!;
            Assert.Equal("boss → staff (id) · Ctrl+B opens the row", ToolTip.GetTip(header.Children[1]));

            Select(staff, staff.Rows()[3], "boss");
            await staff.OpenParent();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(staff, Selected(window));
            Assert.Equal("id = 2", staff.where.Text);
            Assert.Single(staff.Rows());

            Select(staff, staff.Rows()[0], "id");
            await staff.OpenChildren(Assert.Single(staff.Incoming()));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("boss = 2", staff.where.Text);
            Assert.Equal([4L], staff.Rows().Select(r => Convert.ToInt64(r[0].Original)));
        }
        finally { window.Close(); }
    }
}
