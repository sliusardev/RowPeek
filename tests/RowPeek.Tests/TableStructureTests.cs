using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class TableStructureTests
{
    private static Profile Shop()
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        using (var db = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE users(id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, name VARCHAR(40) DEFAULT 'anon');
                CREATE TABLE orders(id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL REFERENCES users(id), total NUMERIC(10,2), note);
                CREATE INDEX orders_user ON orders(user_id, total);
                CREATE TABLE lines(order_id INTEGER, n INTEGER, PRIMARY KEY(order_id, n), FOREIGN KEY(order_id) REFERENCES orders);
                """;
            cmd.ExecuteNonQuery();
        }
        return new Profile(Guid.NewGuid(), "shop", Engine.SQLite, "", 0, "", file, false);
    }

    private static async Task<TableStructure> Load(Profile p, string table)
    {
        using var db = p.CreateConnection();
        await p.Open(db, default);
        return await TableStructure.Load(db, p, new TableName("main", table), default);
    }

    private static void Cleanup(Profile p)
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(p.Database); } catch (IOException) { }
    }

    [Fact]
    public async Task SQLite_columns_keys_foreign_keys_and_indexes()
    {
        var p = Shop();
        try
        {
            var users = await Load(p, "users");
            Assert.Equal(["id", "email", "name"], users.Columns.Select(c => c.Name));
            var id = users.Columns[0];
            Assert.True(id.PrimaryKey && id.AutoIncrement);
            Assert.Equal("INTEGER", id.Type);
            Assert.False(users.Columns[1].Nullable);
            Assert.Equal("'anon'", users.Columns[2].Default);
            Assert.Equal("VARCHAR(40)", users.Columns[2].Type);
            Assert.Contains(users.Keys, k => k.Kind == KeyKind.Primary && k.Columns.SequenceEqual(["id"]));
            Assert.Contains(users.Keys, k => k.Kind == KeyKind.Unique && k.Columns.SequenceEqual(["email"]));

            var orders = await Load(p, "orders");
            var fk = Assert.Single(orders.ForeignKeys);
            Assert.Equal(["user_id"], fk.Columns);
            Assert.Equal(new TableName("main", "users"), fk.Target);
            Assert.Equal(["id"], fk.TargetColumns);
            Assert.True(orders.Columns.Single(c => c.Name == "user_id").ForeignKey);
            Assert.Equal("ANY", orders.Columns.Single(c => c.Name == "note").Type);
            var index = Assert.Single(orders.Indexes);
            Assert.Equal(("orders_user", KeyKind.Index), (index.Name, index.Kind));
            Assert.Equal(["user_id", "total"], index.Columns);

            var lines = await Load(p, "lines");
            Assert.Equal(["order_id", "n"], lines.Keys.Single(k => k.Kind == KeyKind.Primary).Columns);
            Assert.False(lines.Columns[0].AutoIncrement); // only a lone INTEGER PRIMARY KEY is the rowid
            Assert.Equal(["id"], Assert.Single(lines.ForeignKeys).TargetColumns); // REFERENCES orders → its primary key
        }
        finally { Cleanup(p); }
    }

    [Theory]
    [InlineData("character varying(10)", "varchar(10)")]
    [InlineData("character varying", "varchar")]
    [InlineData("character(2)", "char(2)")]
    [InlineData("timestamp without time zone", "timestamp")]
    [InlineData("timestamp(3) with time zone", "timestamptz(3)")]
    [InlineData("time(0) without time zone", "time(0)")]
    [InlineData("integer[]", "integer[]")]
    [InlineData("character varying(20)[]", "varchar(20)[]")]
    public void PostgreSQL_types_are_shown_short(string full, string brief) => Assert.Equal(brief, TableStructure.ShortPostgresType(full));

    [AvaloniaFact]
    public void Headers_read_like_DataGrip()
    {
        var col = MainWindow.ColumnHeader(new ColumnInfo("email", "VARCHAR(255)", false, null, false, false, "login"));
        var text = ((TextBlock)((DockPanel)col).Children[1]).Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text).ToList();
        Assert.Equal(["email", "  varchar(255) not null"], text);
        Assert.Contains("login", (string)ToolTip.GetTip(col)!);

        var fk = MainWindow.KeyHeader(new KeyInfo("orders_user_fk", KeyKind.Foreign, ["user_id"], new TableName("app", "users"), ["id"]), new TableName("app", "orders"));
        Assert.Contains("(user_id) → users(id)", (string)ToolTip.GetTip(fk)!);
        var other = MainWindow.KeyHeader(new KeyInfo("fk", KeyKind.Foreign, ["a"], new TableName("auth", "users"), ["id"]), new TableName("app", "orders"));
        Assert.Contains("→ auth.users(id)", (string)ToolTip.GetTip(other)!);
    }

    [AvaloniaFact]
    public async Task Expanding_a_table_in_the_explorer_lists_its_structure()
    {
        var p = Shop();
        var w = new MainWindow();
        w.Show();
        try
        {
            var s = w.AddSession(p);
            await w.Connect(s);
            Dispatcher.UIThread.RunJobs();
            var orders = s.Node.Items.OfType<TreeViewItem>().Single().Items.OfType<TreeViewItem>()
                .Single(i => ((MainWindow.TableNode)i.Tag!).Table.Table == "orders");
            Assert.Single(orders.Items); // "Loading…" until expanded
            await w.LoadStructure(s, orders, new TableName("main", "orders"));
            var folders = orders.Items.OfType<TreeViewItem>().Select(i => ((MainWindow.FolderNode)i.Tag!).Kind).ToList();
            Assert.Equal([MainWindow.ColumnsFolder, MainWindow.KeysFolder, MainWindow.ForeignKeysFolder, MainWindow.IndexesFolder], folders);
            var columns = (TreeViewItem)orders.Items[0]!;
            Assert.True(columns.IsExpanded);
            Assert.Equal(["id", "user_id", "total", "note"], columns.Items.OfType<TreeViewItem>().Select(i => ((MainWindow.ColumnNode)i.Tag!).Column.Name));
            Assert.False(s.Busy);

            // A column's menu opens its table and copies its name, not the connection's menu.
            var menu = w.ContextMenuFor((TreeViewItem)columns.Items[1]!);
            Assert.Equal([Lang.T("Open table"), Lang.T("Copy name")], menu.Items.OfType<MenuItem>().Select(m => (string?)m.Header));

            // Searching still finds tables, not columns.
            w.treeSearch.Text = "user";
            Assert.True(s.Node.Items.OfType<TreeViewItem>().Single().Items.OfType<TreeViewItem>()
                .Single(i => ((MainWindow.TableNode)i.Tag!).Table.Table == "users").IsVisible);
            Assert.False(orders.IsVisible);
        }
        finally { w.Close(); Cleanup(p); }
    }

    [AvaloniaFact]
    public async Task Expanding_while_busy_waits_for_the_next_try()
    {
        var p = Shop();
        var w = new MainWindow();
        w.Show();
        try
        {
            var s = w.AddSession(p);
            await w.Connect(s);
            var users = s.Node.Items.OfType<TreeViewItem>().Single().Items.OfType<TreeViewItem>().First();
            s.Operation = new CancellationTokenSource();
            users.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(users.IsExpanded);
            Assert.Single(users.Items);
            s.Operation = null;
            users.IsExpanded = true;
            for (int i = 0; i < 50 && users.Items.Count == 1; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
            Assert.True(users.Items.Count > 1);
        }
        finally { w.Close(); Cleanup(p); }
    }

    [Fact]
    public void Matching_columns_are_listed_briefly()
    {
        Assert.Null(MainWindow.ColumnList([]));
        Assert.Equal("email", MainWindow.ColumnList(["email"]));
        Assert.Equal("a, b, c +2", MainWindow.ColumnList(["a", "b", "c", "d", "e"]));
    }

    [AvaloniaFact]
    public async Task The_search_can_find_tables_by_column_name()
    {
        var p = Shop();
        var w = new MainWindow();
        w.Show();
        bool before = UiSettings.SearchColumns;
        try
        {
            UiSettings.SaveSearchColumns(false);
            var s = w.AddSession(p);
            await w.Connect(s);
            var schema = s.Node.Items.OfType<TreeViewItem>().Single();
            TreeViewItem Table(string name) => schema.Items.OfType<TreeViewItem>().Single(i => ((MainWindow.TableNode)i.Tag!).Table.Table == name);

            w.treeSearch.Text = "email";
            Assert.True(w.treeNoMatches.IsVisible); // table names only by default
            Assert.Null(s.ColumnNames);

            w.treeSearchColumns.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.True(UiSettings.SearchColumns);
            Assert.True(w.treeSearchColumns.Classes.Contains("active"));
            for (int i = 0; i < 100 && s.ColumnNames == null; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
            Assert.NotNull(s.ColumnNames);
            Assert.False(s.Busy);
            Assert.True(Table("users").IsVisible);
            Assert.False(Table("orders").IsVisible);
            Assert.Equal("email", ((MainWindow.HeaderState)((Control)Table("users").Header!).Tag!).Detail);
            Assert.False(w.treeNoMatches.IsVisible);

            w.treeSearch.Text = "user";
            Assert.True(Table("users").IsVisible);
            Assert.True(Table("orders").IsVisible); // user_id
            Assert.Null(((MainWindow.HeaderState)((Control)Table("users").Header!).Tag!).Detail);
            Assert.Equal("user_id", ((MainWindow.HeaderState)((Control)Table("orders").Header!).Tag!).Detail);

            w.treeSearch.Text = "";
            Assert.Null(((MainWindow.HeaderState)((Control)Table("orders").Header!).Tag!).Detail);
        }
        finally { UiSettings.SaveSearchColumns(before); w.Close(); Cleanup(p); }
    }

    [AvaloniaFact]
    public async Task A_click_on_a_table_name_opens_it_and_the_arrow_only_expands()
    {
        var p = Shop();
        var w = new MainWindow { Width = 1100, Height = 700 };
        w.Show();
        try
        {
            var s = w.AddSession(p);
            await w.Connect(s);
            Dispatcher.UIThread.RunJobs();
            var schema = s.Node.Items.OfType<TreeViewItem>().Single();
            TreeViewItem Table(string name) => schema.Items.OfType<TreeViewItem>().Single(i => ((MainWindow.TableNode)i.Tag!).Table.Table == name);
            string? Open() => (w.tabs.SelectedItem as TabItem)?.Tag is MainWindow.Document { Table: { } t } ? t.Table : null;
            var label = (Avalonia.Visual)((DockPanel)Table("users").Header!).Children[1];

            await w.OpenOnClick(label, KeyModifiers.Control); // Ctrl+click selects for multi-table actions
            Assert.Null(Open());
            await w.OpenOnClick(Table("users"), KeyModifiers.None); // the row outside its name: the expander
            Assert.Null(Open());

            // A click lands on the header presenter around the name (what a real click hits) or on the name itself.
            w.UpdateLayout();
            var presenter = Table("users").GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
                .First(c => c.Name == "PART_HeaderPresenter");
            await w.OpenOnClick(presenter, KeyModifiers.None);
            Assert.Equal("users", Open());
            await w.OpenOnClick(label, KeyModifiers.None);
            Assert.Equal("users", Open());
            Assert.Equal(1, w.tabs.Items.Count);
            Assert.False(Table("users").IsExpanded);

            // The arrow only expands.
            var arrow = Table("lines").GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First();
            await w.OpenOnClick(arrow, KeyModifiers.None);
            Assert.Equal("users", Open());

            // Expanding a table does not open it.
            Table("orders").IsExpanded = true;
            for (int i = 0; i < 50 && Table("orders").Items.Count == 1; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
            Assert.True(Table("orders").Items.Count > 1);
            Assert.Equal("users", Open());
        }
        finally { w.Close(); Cleanup(p); }
    }
}
