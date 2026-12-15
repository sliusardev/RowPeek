using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// Renders the main window, the dump dialogs and an import log to TestResults/screens for visual review (dark and light).
public class ScreenshotTests
{
    [AvaloniaFact]
    public void Server_pages()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TestApp.RepoRoot, "TestResults", "screens")).FullName;
        var previous = Application.Current!.RequestedThemeVariant;
        var owner = new MainWindow();
        var session = new MainWindow.Session(new Profile(Guid.NewGuid(), "Reporting", Engine.PostgreSQL, "", 0, "alex", "", false));
        var host = new Window { Width = 1320, Height = 480 };
        host.Res(Window.BackgroundProperty, "Bg.Panel").Res(Window.ForegroundProperty, "Text.Primary");
        host.Show();
        try
        {
            foreach (var (variant, theme) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
            {
                Application.Current.RequestedThemeVariant = variant;
                host.Height = 740;
                host.Content = new ComparePage(SchemaDiffTests.Sample(), session.Profile, _ => { });
                Capture(host).Save(Path.Combine(dir, $"compare-{theme}.png"));
                var picker = new CompareDialog([new(session, "dev"), new(session, "prod")]);
                picker.Window.Show();
                Capture(picker.Window).Save(Path.Combine(dir, $"compare-dialog-{theme}.png"));
                picker.Window.Close();
                host.Height = 480;
                var sessions = new SessionsPage(owner, session);
                host.Content = sessions;
                sessions.Display([
                    new(485, "alex", "localhost", "sales", "RowPeek", "active", "", 0.1, "SELECT * FROM pg_stat_activity", true, false, true),
                    new(503, "service", "10.0.0.7", "sales", "worker", "active", "IO", 82, "SELECT count(*) FROM orders", false, false, false),
                    new(701, "analyst", "10.0.0.9", "sales", "psql", "active", "Lock", 720, "UPDATE orders SET state = 1", false, false, false)]);
                Capture(host).Save(Path.Combine(dir, $"sessions-{theme}.png"));
                var users = new UsersPage(owner, session);
                host.Content = users;
                var user = new Account("analyst", "", "LOGIN=true  CREATEDB=false  SUPERUSER=false");
                users.DisplayAccounts([user, new("service",""), new("alex","")]);
                var table = new GrantTarget("TABLE","public","orders");
                users.Display([new(table.ToString(), "SELECT", table)]);
                var form = users.Grant(user, [table]);
                form.Show(host);
                Capture(host).Save(Path.Combine(dir, $"users-{theme}.png"));
                Capture(form).Save(Path.Combine(dir, $"grant-{theme}.png"));
                form.Close();
            }
        }
        finally { host.Close(); owner.Close(); Application.Current.RequestedThemeVariant = previous; }
    }

    [AvaloniaFact]
    public async Task Build_apply_and_clear_a_table_filter()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        var bar = page.builder;
        bar.IsVisible = true;
        Button Button(string label) => bar.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Lang.T(label)));
        await ui.Click(Button("+ Condition"));
        await ui.Click(Button("+ Condition"));
        var rows = bar.GetVisualDescendants().OfType<StackPanel>().Where(p => p.Tag != null).ToList();
        Assert.Equal(3, rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            var controls = rows[i].Children;
            ((ComboBox)controls[1]).SelectedItem = i == 0 ? "title" : "site";
            ((ComboBox)controls[2]).SelectedItem = i == 0 ? "contains" : "=";
            ((TextBox)controls[3]).Text = i == 0 ? "Al" : i.ToString();
        }
        ((ComboBox)rows[2].Children[0]).SelectedItem = "OR";
        await ui.Click(Button("Apply"));
        Assert.Null(ui.Failure);
        Assert.Equal("title LIKE '%Al%' ESCAPE '!' AND site = 1 OR site = 2", page.where.Text);
        Assert.Equal(2, page.Rows().Count);
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        Shoot(ui.Window, dir, "filter-builder");
        page.where.Text = "site = 3";
        await ui.Idle();
        Assert.Contains(bar.GetVisualDescendants().OfType<TextBlock>(), b => b.IsVisible && b.Text == Lang.T("The WHERE text differs from these conditions; Apply will replace it."));
        await ui.Click(Button("Clear"));
        Assert.Equal("", page.where.Text);
        Assert.Equal(3, page.Rows().Count);
    }
    [AvaloniaFact]
    public async Task Render_table_column_flyout_and_copy_menu()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        var grid = page.Grid();
        grid.SelectedIndex = 0;
        var anchor = page.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), Lang.T("Columns")));
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        var previous = Application.Current!.RequestedThemeVariant;
        try
        {
            foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
            {
                Application.Current.RequestedThemeVariant = variant;
                var panel = page.LayoutPanel();
                var flyout = new Flyout { Content = panel };
                flyout.ShowAt(anchor);
                await ui.Idle();
                using (var image = Capture(panel.FindAncestorOfType<FlyoutPresenter>()!)) image.Save(Path.Combine(dir, $"grid-columns-{name}.png"));
                flyout.Hide();
                var menu = grid.ContextMenu!;
                menu.Open(grid);
                var copy = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Lang.T("Copy as")));
                copy.IsSubMenuOpen = true;
                await ui.Idle();
                var first = (MenuItem)copy.Items[0]!;
                var presenter = first.FindAncestorOfType<Border>()!;
                using (var image = Capture(presenter)) image.Save(Path.Combine(dir, $"grid-copy-{name}.png"));
                menu.Close();
            }
        }
        finally { Application.Current.RequestedThemeVariant = previous; }
    }
    [AvaloniaFact]
    public async Task Render_main_window()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        var window = new MainWindow { Width = 1600, Height = 900 };
        window.Show();
        var s = window.AddSession(MainWindowTests.FileDatabase("localhost") with { Color = ConnectionColor.Green });
        window.AddSession(new Profile(Guid.NewGuid(), "prod-replica", Engine.PostgreSQL, "10.0.4.12", 5432, "postgres", "crm", true, Color: ConnectionColor.Red));
        window.AddSession(new Profile(Guid.NewGuid(), "legacy-shop", Engine.MySQL, "127.0.0.1", 3306, "root", "shop", false));
        await window.Connect(s);
        await window.OpenTable(s, new TableName("main", "customer_subscription_billing_history"));
        await window.OpenTable(s, new TableName("main", "users"));
        ((DataPage)window.tabs.SelectedContent!).Rows()[0][1].Set("Grace");
        window.current = s;
        await window.Run(s, "Drop tables: archive", (op, _) =>
        {
            op.Statement("DROP TABLE \"main\".\"archive\"", TimeSpan.FromMilliseconds(4), 0);
            op.Add(LogKind.Success, Lang.T("Done"));
            return Task.CompletedTask;
        });
        await window.Run(s, "SQL console", (op, _) => throw new InvalidOperationException("no such table: nope"));
        window.logPanel.Open(null);
        Dispatcher.UIThread.RunJobs();
        window.logPanel.Refresh();
        foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Capture(window).Save(Path.Combine(dir, $"main-{name}.png"));
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        ((DataPage)window.tabs.SelectedContent!).undo.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var table = (DataPage)window.tabs.SelectedContent!;
        await table.ShowStructure();
        window.Width = 1400;
        using (Capture(window))
        {
            var bars = table.Structure!.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
                .Where(b => b.IsVisible && b.Orientation == Avalonia.Layout.Orientation.Horizontal && b.Bounds.Height > 0).ToList();
            Assert.True(bars.Count >= 2);
            foreach (var bar in bars)
            {
                var viewer = bar.FindAncestorOfType<ScrollViewer>()!;
                var content = (Control)viewer.Content!;
                Assert.True(content.TranslatePoint(new Point(0, content.Bounds.Height), bar)!.Value.Y <= 0);
            }
        }
        table.Structure!.AddColumn("manager_id");
        table.Structure.AddIndex(new("users_name", KeyKind.Index, ["name ASC"]));
        table.Structure.AddForeign(new("users_manager", KeyKind.Foreign, ["manager_id"], table.Table, ["id"]) { Delete = "SET NULL" });
        foreach (var (theme, suffix) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = theme;
            Capture(window).Save(Path.Combine(dir, $"structure-{suffix}.png"));
        }
        table.Structure.Revert();
        window.Width = 1600;
        await table.ShowData();
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        table.builder.IsVisible = true;
        var conditions = (ScrollViewer)table.builder.Children[1];
        var inputs = ((StackPanel)((StackPanel)conditions.Content!).Children[0]).Children;
        ((ComboBox)inputs[1]).SelectedItem = "id";
        ((ComboBox)inputs[2]).SelectedItem = "BETWEEN";
        window.NewConsole(s, null, "SELECT id, name FROM users ORDER BY name;");
        foreach (bool down in new[] { false, true })
        {
            window.SplitTab((TabItem)window.tabs.SelectedItem!, down);
            foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
            {
                Application.Current!.RequestedThemeVariant = variant;
                Capture(window).Save(Path.Combine(dir, $"split-{(down ? "down" : "right")}-{name}.png"));
                Assert.True(inputs[5].IsEffectivelyVisible && inputs[5].Bounds.Width > 0);
                var end = inputs[5].TranslatePoint(new Point(inputs[5].Bounds.Width, 0), conditions);
                Assert.NotNull(end);
                Assert.True(end.Value.X <= conditions.Bounds.Width + conditions.ScrollBarMaximum.X + 1);
            }
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        window.Close();
    }

    /// The main window at a small laptop, a common desktop and a large monitor size, in both themes and both languages.
    [AvaloniaFact]
    public async Task Render_main_window_sizes()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens", "main-window");
        Directory.CreateDirectory(dir);
        string language = Lang.Current;
        try
        {
            foreach (var lang in new[] { "en", "uk" })
            {
                Lang.Save(lang);
                var window = await MainWindowScene();
                try
                {
                    foreach (var (w, h) in new[] { (1024, 640), (1440, 900), (2560, 1440) })
                    {
                        window.Width = w; window.Height = h;
                        foreach (var (tab, page) in new[] { (2, "console"), (1, "table") })
                        {
                            window.tabs.SelectedIndex = tab;
                            foreach (var (variant, theme) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
                            {
                                Application.Current!.RequestedThemeVariant = variant;
                                using var image = Capture(window);
                                image.Save(Path.Combine(dir, $"{w}x{h}-{page}-{theme}-{lang}.png"));
                            }
                        }
                    }
                }
                finally { window.Close(); }
                // Empty states: no connections at all, then a connected database without tables.
                var empty = new MainWindow { Width = 1024, Height = 640 };
                empty.Show();
                try
                {
                    Shoot(empty, dir, $"empty-{lang}");
                    string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
                    using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False")) c.Open();
                    var blank = empty.AddSession(new Profile(Guid.NewGuid(), "scratch", Engine.SQLite, "", 0, "", file, false));
                    await empty.Connect(blank);
                    await blank.WhenIdle;
                    empty.current = blank;
                    blank.Node.IsExpanded = true;
                    empty.UpdateChrome();
                    empty.logPanel.Open(null);
                    Dispatcher.UIThread.RunJobs();
                    Shoot(empty, dir, $"empty-database-{lang}");
                    await empty.Disconnect(blank);
                }
                finally { empty.Close(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }
            }
        }
        finally { Lang.Save(language); Application.Current!.RequestedThemeVariant = ThemeVariant.Dark; }
    }

    /// Two connections (one expanded to a table's columns), an open table, a console with a result and the log open.
    internal static async Task<MainWindow> MainWindowScene()
    {
        var window = new MainWindow { Width = 1440, Height = 900 };
        window.Show();
        var profile = MainWindowTests.FileDatabase("localhost") with { Color = ConnectionColor.Green };
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={profile.Database};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE customer_subscription_billing_history(id INTEGER PRIMARY KEY)";
            cmd.ExecuteNonQuery();
        }
        var s = window.AddSession(profile);
        window.AddSession(new Profile(Guid.NewGuid(), "prod-replica-eu-central-analytics", Engine.PostgreSQL, "10.0.4.12", 5432, "postgres", "crm", true,
            Color: ConnectionColor.Red, Tier: DeploymentTier.Production));
        await window.Connect(s);
        window.current = s;
        async Task Idle() { await s.WhenIdle; Dispatcher.UIThread.RunJobs(); await s.WhenIdle; }
        await Idle();
        var users = Descendants(s.Node).First(i => i.Tag is MainWindow.TableNode { Table.Table: "users" });
        for (var parent = users.Parent as TreeViewItem; parent != null; parent = parent.Parent as TreeViewItem) parent.IsExpanded = true;
        users.IsExpanded = true;
        await Idle();
        if (users.Items is [TreeViewItem { IsEnabled: false }]) await window.LoadStructure(s, users, new TableName("main", "users"));
        users.IsExpanded = true;
        await Idle();
        await window.OpenTable(s, new TableName("main", "customer_subscription_billing_history"));
        await Idle();
        await window.OpenTable(s, new TableName("main", "users"));
        await Idle();
        var console = window.NewConsole(s, null, "SELECT id, name FROM users ORDER BY name;")!;
        Dispatcher.UIThread.RunJobs();
        console.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 100 && console.ResultEditor == null; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
        await Idle();
        await window.Run(s, "Drop tables: archive", (op, _) =>
        {
            op.Statement("DROP TABLE \"main\".\"archive\"", TimeSpan.FromMilliseconds(4), 0);
            op.Statement("SELECT u.id, u.name, p.title FROM users u JOIN posts p ON p.id = u.id WHERE u.name LIKE 'A%' AND p.title IS NOT NULL ORDER BY u.name, p.title DESC LIMIT 500",
                TimeSpan.FromMilliseconds(12), 2);
            op.Add(LogKind.Success, Lang.T("Done"));
            return Task.CompletedTask;
        });
        await window.Run(s, "SQL console", (op, _) => throw new InvalidOperationException("no such table: nope"));
        window.logPanel.Open(null);
        Dispatcher.UIThread.RunJobs();
        window.logPanel.Refresh();
        return window;
    }

    private static IEnumerable<TreeViewItem> Descendants(TreeViewItem item) =>
        item.Items.OfType<TreeViewItem>().SelectMany(c => new[] { c }.Concat(Descendants(c)));

    [AvaloniaFact]
    public void Render_connection_dialog_with_ssh()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        var p = new Profile(Guid.NewGuid(), "shop-production", Engine.MySQL, "127.0.0.1", 3306, "app", "shop", false, true, false, null,
            new SshSettings("bastion.example.com", 22, "deploy", null, "SHA256:q3vX0d1mZp7c4Yk2Hn8sW5tR6uJ9aB0eF1gL2iO3pQ4"));
        var dialog = new ProfileDialog(p);
        dialog.Show();
        foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Capture(dialog).Save(Path.Combine(dir, $"connection-ssh-{name}.png"));
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        dialog.Close();
    }

    [AvaloniaFact]
    public async Task Render_console_database_picker()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        var window = new MainWindow { Width = 1100, Height = 600 };
        window.Show();
        var s = window.AddSession(MainWindowTests.FileDatabase("local"));
        await window.Connect(s);
        // Shown as a MySQL server with several databases, opened from fit360.users; fit360 is marked read-only.
        var page = new ConsolePage(s.Profile with { Engine = Engine.MySQL, ReadOnlySchemas = ["fit360"] },s.Database!, new TableName("fit360", "users"), _ => Task.CompletedTask,
            null, "SELECT * FROM users;", ["blog", "fit360", "shop"], history: QueryHistoryTests.Fresh());
        window.tabs.Items.Add(new TabItem { Header = "console_1", Content = page });
        window.tabs.SelectedIndex = window.tabs.Items.Count - 1;
        Dispatcher.UIThread.RunJobs();
        foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Capture(window).Save(Path.Combine(dir, $"console-database-{name}.png"));
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        window.Close();
    }

    [AvaloniaFact]
    public async Task Render_statement_under_cursor()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        ui.Window.Width = 900; ui.Window.Height = 480;
        var theme = Application.Current!.RequestedThemeVariant;
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work, text: "SELECT COUNT(*) FROM stock;\n\nSELECT site, sku, title\nFROM stock\nORDER BY site;");
        ui.Window.Content = page;
        await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First();
        page.ConfirmDiscard = () => Task.FromResult(true);
        editor.CaretOffset = editor.Text.IndexOf("ORDER", StringComparison.Ordinal);
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
            {
                Application.Current.RequestedThemeVariant = variant;
                await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
                Capture(ui.Window).Save(Path.Combine(dir, $"statement-{name}.png"));
                page.ResultEditor!.Rows()[0][2].Set("Updated");
                await ui.Idle();
                Capture(ui.Window).Save(Path.Combine(dir, $"editable-{name}.png"));
                ui.Window.Width = 1200;
                await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("explain")));
                page.Plan.Show(QueryPlan.FromPostgresJson(QueryPlanTests.Fixture("pg.json")), "plan", true);
                await ui.Idle();
                Capture(ui.Window).Save(Path.Combine(dir, $"plan-{name}.png"));
                await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == Lang.T("Result")));
                ui.Window.Width = 900;
                await ui.Idle();
            }
        }
        finally { Application.Current.RequestedThemeVariant = theme; }
    }

    [AvaloniaFact]
    public async Task Render_formatted_sql()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        ui.Window.Width = 900; ui.Window.Height = 480;
        var theme = Application.Current!.RequestedThemeVariant;
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work, text: "select s.site,s.title,count(*) n,case when s.site>1 then 'many' else 'one' end k from stock s left join sites t on t.id=s.site where s.title like 'A%' and (s.site=1 or s.site=2) group by s.site,s.title order by n desc");
        ui.Window.Content = page;
        await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First();
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("format")));
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
            {
                Application.Current.RequestedThemeVariant = variant;
                await ui.Idle();
                Capture(ui.Window).Save(Path.Combine(dir, $"format-{name}.png"));
            }
        }
        finally { Application.Current.RequestedThemeVariant = theme; }
    }

    [AvaloniaFact]
    public async Task Render_objects()
    {
        using var f = new Sqlite();
        f.Exec("CREATE VIEW inventory AS\nSELECT id, note FROM many\nWHERE n > 10");
        var window = new MainWindow { Width = 1280, Height = 720 };
        window.Show();
        var s = window.AddSession(f.Profile);
        s.Database = f.Db;
        var (schemas, tables) = await window.Catalog(s, default);
        window.FillTree(s, schemas, tables);
        var schema = (TreeViewItem)s.Node.Items[0]!;
        schema.IsExpanded = true;
        var folder = (TreeViewItem)schema.Items[1]!;
        await window.ReadFolder(s, folder);
        folder.IsExpanded = true;
        await window.ShowDdl(s, ((MainWindow.ObjectNode)((TreeViewItem)folder.Items[0]!).Tag!).Object);
        var dir = Directory.CreateDirectory(Path.Combine(TestApp.RepoRoot, "TestResults", "screens"));
        var old = Application.Current!.RequestedThemeVariant;
        foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current.RequestedThemeVariant = variant;
            Dispatcher.UIThread.RunJobs();
            Capture(window).Save(Path.Combine(dir.FullName, $"objects-{name}.png"));
        }
        Application.Current.RequestedThemeVariant = old;
        window.Close();
    }

    [AvaloniaFact]
    public void Render_table_structure()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        var window = new MainWindow { Width = 1100, Height = 700 };
        window.Show();
        var shop = window.AddSession(new Profile(Guid.NewGuid(), "shop-production", Engine.MySQL, "127.0.0.1", 3306, "root", "", false));
        window.FillTree(shop, ["shop"], [new("shop", "customers"), new("shop", "orders"), new("shop", "order_items"), new("shop", "products")]);
        window.UpdateChrome();
        var orders = shop.Node.Items.OfType<TreeViewItem>().Single().Items.OfType<TreeViewItem>().Single(i => ((MainWindow.TableNode)i.Tag!).Table.Table == "orders");
        var t = new TableName("shop", "orders");
        window.FillStructure(shop, orders, t, new TableStructure(
            [
                new ColumnInfo("id", "bigint unsigned", false, null, true, true, null),
                new ColumnInfo("customer_id", "int", false, null, false, false, null, true),
                new ColumnInfo("status", "enum('new','paid','shipped')", false, "'new'", false, false, "Order state"),
                new ColumnInfo("total", "decimal(10,2)", false, "0.00", false, false, null),
                new ColumnInfo("note", "varchar(255)", true, null, false, false, null),
                new ColumnInfo("created_at", "timestamp", false, "CURRENT_TIMESTAMP", false, false, null)
            ],
            [new KeyInfo("PRIMARY", KeyKind.Primary, ["id"])],
            [new KeyInfo("orders_customer_fk", KeyKind.Foreign, ["customer_id"], new TableName("shop", "customers"), ["id"])],
            [new KeyInfo("PRIMARY", KeyKind.UniqueIndex, ["id"]), new KeyInfo("orders_status_created", KeyKind.Index, ["status", "created_at"])]));
        orders.IsExpanded = true;
        foreach (var folder in orders.Items.OfType<TreeViewItem>()) folder.IsExpanded = true;
        Dispatcher.UIThread.RunJobs();
        foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Capture(window).Save(Path.Combine(dir, $"structure-{name}.png"));
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        window.Close();
    }

    [AvaloniaFact]
    public void Render_explorer_search()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        var window = new MainWindow { Width = 1100, Height = 640 };
        window.Show();
        var shop = window.AddSession(new Profile(Guid.NewGuid(), "shop-production", Engine.MySQL, "127.0.0.1", 3306, "root", "", false));
        window.AddSession(new Profile(Guid.NewGuid(), "analytics", Engine.PostgreSQL, "10.0.4.12", 5432, "postgres", "crm", true));
        string[] names = ["customers", "customer_addresses", "orders", "order_items", "order_status_history_with_a_very_long_name",
            "payments", "products", "product_reviews", "refunds", "shipments", "settings", "users"];
        shop.Profile = shop.Profile.WithSchemaReadOnly("shop_archive", true);
        window.FillTree(shop, ["shop", "shop_archive", "blog"],
            [.. names.Select(n => new TableName("shop", n)), new("shop_archive", "orders_2023"), new("shop_archive", "orders_2024"),
             new("blog", "posts"), new("blog", "comments")]);
        window.UpdateChrome();
        foreach (var (query, file) in new[] { ("order", "search"), ("nothing-here", "search-empty") })
        {
            window.treeSearch.Text = query;
            Dispatcher.UIThread.RunJobs();
            foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
            {
                Application.Current!.RequestedThemeVariant = variant;
                Capture(window).Save(Path.Combine(dir, $"{file}-{name}.png"));
            }
        }
        bool columns = UiSettings.SearchColumns;
        UiSettings.SaveSearchColumns(true);
        shop.ColumnNames = new()
        {
            [new("shop", "customers")] = ["id", "email", "email_verified_at", "name"],
            [new("shop", "users")] = ["id", "email", "password"],
            [new("shop", "orders")] = ["id", "customer_id", "billing_email", "total"],
            [new("shop", "settings")] = ["key", "value"]
        };
        window.treeSearch.Text = "email";
        Dispatcher.UIThread.RunJobs();
        foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Capture(window).Save(Path.Combine(dir, $"search-columns-{name}.png"));
        }
        UiSettings.SaveSearchColumns(columns);
        window.treeSearch.Text = "order";
        window.SearchIn(new MainWindow.SchemaNode(shop, "shop"));
        Dispatcher.UIThread.RunJobs();
        foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Capture(window).Save(Path.Combine(dir, $"search-scoped-{name}.png"));
        }
        var settings = new SchemaSettingsDialog(shop.Profile, "shop_archive", 2);
        settings.Window.Show();
        foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Capture(settings.Window).Save(Path.Combine(dir, $"schema-settings-{name}.png"));
        }
        settings.Window.Close();
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        window.Close();
    }

    [AvaloniaFact]
    public async Task Render_row_form()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var theme = Application.Current!.RequestedThemeVariant;
        bool open = UiSettings.RowFormOpen, value = UiSettings.ValueOpen;
        try
        {
            db.Exec("UPDATE stock SET title=NULL WHERE site=2");
            var page = await ui.Open(db.Profile, db.Db, "main", "stock");
            page.Grid().SelectedIndex = 1;
            page.Rows()[1][3].Set("The revised customer name spans several lines in the record view, so the full value can be reviewed here.");
            page.showForm.IsChecked = true;
            string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
            Directory.CreateDirectory(dir);
            foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
            {
                Application.Current.RequestedThemeVariant = variant;
                Capture(ui.Window).Save(Path.Combine(dir, $"row-form-{name}.png"));
            }
        }
        finally
        {
            Application.Current.RequestedThemeVariant = theme;
            UiSettings.SaveRowForm(open, UiSettings.RowFormWidth);
            UiSettings.SaveValuePanel(value, UiSettings.ValueWidth);
        }
    }

    [AvaloniaFact]
    public async Task Render_dump_dialogs_and_import_log()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        string folder = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        string dump = Path.Combine(folder, "shop.sql");
        File.WriteAllText(dump, """
            -- shop dump
            CREATE TABLE orders (id INTEGER PRIMARY KEY, customer TEXT, total REAL);
            INSERT INTO orders VALUES (1, 'Ada', 12.5), (2, 'Linus', 7.0);
            INSERT INTO orders VALUES (3, 'Grace', 30.25);

            INSERT INTO refunds VALUES (1, 3, 30.25);
            UPDATE orders SET total = 0 WHERE id = 3;
            CREATE INDEX orders_customer ON orders (customer);
            """);
        var window = new MainWindow { Width = 1400, Height = 800 };
        window.Show();
        var s = window.AddSession(MainWindowTests.FileDatabase("localhost"));
        try
        {
            await window.Connect(s);
            window.current = s;
            await window.ImportFile(s, "main", d =>
            {
                d.file.Text = @"D:\dumps\shop.sql";
                d.continueOnError.IsChecked = true;
                Shoot(d.Window, dir, "import");
                d.file.Text = dump;
                return Task.FromResult(d.Request);
            });
            await window.ExportTables(s, [new TableName("main", "orders"), new TableName("main", "users")], null, false, d =>
            {
                d.folder.Text = @"D:\dumps";
                d.fileName.Text = "localhost.sql";
                d.insert.SelectedIndex = 1;
                d.compress.IsChecked = true;
                Shoot(d.Window, dir, "export");
                return Task.FromResult<ExportRequest?>(null);
            });
            await window.ClearSchema(s, "main", true, d =>
            {
                Shoot(d.Window, dir, "empty-schema");
                return Task.FromResult<IReadOnlyList<string>?>(null);
            });
            var import = window.log.Operations.Last(o => o.Title.Contains("Import"));
            Assert.Contains(import.Entries(), e => e.Kind == LogKind.Error);
            window.logPanel.Open(import);
            Dispatcher.UIThread.RunJobs();
            window.logPanel.Refresh();
            Shoot(window, dir, "import-log");
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }

    [AvaloniaFact]
    public async Task Render_every_dialog()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens", "dialogs");
        Directory.CreateDirectory(dir);
        var mysql = new Profile(Guid.NewGuid(), "local", Engine.MySQL, "127.0.0.1", 3306, "root", "", false);
        var pg = new Profile(Guid.NewGuid(), "analytics", Engine.PostgreSQL, "10.0.4.12", 5432, "postgres", "crm", true);
        var sqlite = new Profile(Guid.NewGuid(), "notes", Engine.SQLite, "", 0, "", @"D:\data\notes.sqlite", false);
        var ssh = mysql with { Name = "shop-production", Color = ConnectionColor.Red, Ssh = new SshSettings("bastion.example.com", 22, "deploy", null, "SHA256:q3vX0d1mZp7c4Yk2Hn8sW5tR6uJ9aB0eF1gL2iO3pQ4") };
        Shoot(new ProfileDialog(null), dir, "profile-new");
        var fromUrl = new ProfileDialog(null);
        fromUrl.ApplyUrl("postgres://demo@primary,backup/shop?sslmode=require");
        Shoot(fromUrl, dir, "profile-url");
        Shoot(new ProfileDialog(mysql), dir, "profile-mysql");
        Shoot(new ProfileDialog(mysql with { Remote = true, TlsCa = "ca.crt", TlsCert = "client.pem", TlsKey = "client.key" }), dir, "profile-tls");
        Profile[] connections = [mysql, sqlite, mysql with { Host = "staging" }];
        Shoot(new ConnectionExportDialog(connections).Window, dir, "connections-export");
        var plan = ConnectionTransfer.Plan(ConnectionTransfer.Export(connections, true), [mysql]);
        Shoot(new ConnectionImportDialog(plan).Window, dir, "connections-import");
        Shoot(new ProfileDialog(sqlite with { Tier = DeploymentTier.Production }), dir, "profile-production");
        var production = mysql with { Tier = DeploymentTier.Production };
        var guarded = SafeModeGate.Check(production, "SELECT 1; DELETE FROM orders", "shop")!;
        Shoot(SqlPreviewDialog.Create(Lang.T("Run on {0}?", production.Name), guarded.Summary, new(guarded.Sql, null),
            "Run", true, guarded.Banner, false, guarded.Warning), dir, "safe-run");
        var badges = new MainWindow();
        var prodSession = badges.AddSession(production);
        badges.AddSession(pg with { Tier = DeploymentTier.Staging });
        badges.current = prodSession;
        badges.UpdateChrome();
        Shoot(badges, dir, "environments");
        badges.Close();
        Shoot(new ProfileDialog(ssh), dir, "profile-ssh");
        Shoot(new ProfileDialog(sqlite), dir, "profile-sqlite");
        ShootAdvanced(pg, dir, "profile-advanced");
        Shoot(SchemaDialog.Create(mysql).Window, dir, "new-database");
        Shoot(SchemaDialog.Create(sqlite).Window, dir, "attach-database");
        TableName[] tables = [new("shop", "orders"), new("shop", "order_items"), new("shop", "customers")];
        Shoot(new DropDialog(pg, DropKind.DropTables, "shop", tables,
            [new("orders", new SchemaOps.RowInfo(true, 1200)), new("order_items", new SchemaOps.RowInfo(true, 5400)), new("customers", new SchemaOps.RowInfo(false, 0))],
            ["orders"]).Window, dir, "drop-tables");
        Shoot(new SchemaSettingsDialog(mysql, "shop", 12).Window, dir, "schema-settings");
        Shoot(new ImportDialog(mysql, ["blog", "shop"], "shop", tables).Window, dir, "import");
        using var fixture = new Sqlite();
        var structure = await TableStructure.Load(fixture.Db, fixture.Profile, new("main", "many"), default);
        var csvImport = new CsvImportDialog(new("main", "many"), structure.Columns);
        string csvFile = Path.Combine(dir, "orders-sample.csv");
        try
        {
            File.WriteAllText(csvFile, "n,note\n120,First delivery\n240,Second delivery");
            csvImport.path.Text = csvFile;
            await csvImport.Reading;
            Assert.True(csvImport.ok.IsEnabled);
            Shoot(csvImport.Window, dir, "import-csv");
        }
        finally { File.Delete(csvFile); }
        Shoot(new ExportDialog(mysql, tables, tables, ["shop"], false).Window, dir, "export");
        Shoot(new ResultExportDialog(Lang.T("Export {0}", "orders"), ExportFormat.Csv, "orders", "`shop`.`orders`", true).Window, dir, "export-rows");
        var jsonRows = new ResultExportDialog(Lang.T("Export result"), ExportFormat.Insert, "orders", "`shop`.`orders`");
        Shoot(jsonRows.Window, dir, "export-rows-insert");
        var review = new ReviewSql("UPDATE \"public\".\"stock\" SET \"quantity\" = 12 WHERE \"id\" = 42;", null);
        Shoot(SqlPreviewDialog.Create(Lang.T("Review changes"), "1 update · table public.stock", review), dir, "review");
        Shoot(SqlPreviewDialog.Create(Lang.T("Review changes"), "1 update · table public.stock", review, danger: true, warning: "Production database"), dir, "review-danger");
        Shoot(Dialogs.ConfirmWindow(Lang.T("Disconnect"), "Close the connection to shop-production? Unsaved changes in 2 tabs will be lost.", "Disconnect", true), dir, "confirm");
        Shoot(Dialogs.PasswordWindow(ssh, "Access denied for user 'root'@'localhost' (using password: NO)"), dir, "password");
        var saved = new SavedQueries(SavedQueriesTests.FileName());
        var query = saved.Save(SavedQueriesTests.Sample(mysql.Id));
        saved.Save(SavedQueriesTests.Sample(null) with { Name = "Customers", Folder = "", Sql = "SELECT * FROM customers" });
        Shoot(SaveQueryDialog.Create(saved, mysql, query.Sql, "shop", query), dir, "save-query");
        Shoot(new SavedQueriesWindow(saved, mysql), dir, "saved-queries");
        var history = SampleHistory(mysql, pg);
        Shoot(new HistoryWindow(history, mysql), dir, "history");
        // Ukrainian labels are longer: they must still fit beside their fields.
        string language = Lang.Current;
        Lang.Save("uk");
        try
        {
            Shoot(new ProfileDialog(ssh), dir, "profile-ssh-uk");
            Shoot(new ProfileDialog(mysql), dir, "profile-mysql-uk");
            ShootAdvanced(pg, dir, "profile-advanced-uk");
            Shoot(new ExportDialog(mysql, tables, tables, ["shop"], false).Window, dir, "export-uk");
            Shoot(new ResultExportDialog(Lang.T("Export {0}", "orders"), ExportFormat.Csv, "orders", "`shop`.`orders`", true).Window, dir, "export-rows-uk");
            Shoot(new ImportDialog(mysql, ["blog", "shop"], "shop", tables).Window, dir, "import-uk");
            var all = new HistoryWindow(history, mysql);
            all.connection.SelectedIndex = 0;
            Shoot(all, dir, "history-all-uk");
        }
        finally { Lang.Save(language); }
    }

    /// A few days of console runs on two connections, one of them failed and one stopped.
    private static QueryHistory SampleHistory(Profile mysql, Profile pg)
    {
        var history = QueryHistoryTests.Fresh();
        var now = DateTimeOffset.Now;
        void Add(Profile p, string? db, string sql, int minutesAgo, long ms, long? rows, QueryOutcome outcome = QueryOutcome.Succeeded, string? error = null) =>
            history.Add(new QueryRecord(now.AddMinutes(-minutesAgo), p.Id, p.Name, db, sql, ms, rows, outcome, error));
        Add(pg, "public", "SELECT date_trunc('day', created_at) AS day, count(*) FROM orders GROUP BY 1 ORDER BY 1 DESC", 60 * 30, 412, 30);
        Add(mysql, "shop", "UPDATE customers SET email = lower(email) WHERE email <> lower(email)", 60 * 26, 38, 17);
        Add(mysql, "shop", "SELECT * FROM order_items WHERE order_id IN (SELECT id FROM orders WHERE status = 'pending')", 95, 1840, 100,
            QueryOutcome.Cancelled);
        Add(pg, "public", "SELECT pg_size_pretty(pg_total_relation_size('events'))", 40, 6, 1);
        Add(mysql, "shop", "SELECT c.name, SUM(o.total) AS spent\nFROM customers c\nJOIN orders o ON o.customer_id = c.id\nGROUP BY c.name\nORDER BY spent DESC\nLIMIT 20", 12, 74, 20);
        Add(mysql, "shop", "SELECT * FROM order_item", 3, 2, null, QueryOutcome.Failed, "Table 'shop.order_item' doesn't exist");
        Add(mysql, "shop", "SELECT id, status, total FROM orders ORDER BY created_at DESC", 1, 9, 100);
        return history;
    }

    /// The connection dialog scrolled to its Advanced part, with one driver parameter the driver does not know.
    private static void ShootAdvanced(Profile p, string dir, string name)
    {
        var d = new ProfileDialog(p with { QueryTimeout = 300, DriverParameters = new Dictionary<string, string> { ["Application Name"] = "rowpeek" } });
        d.parameters.Text += "\nStatement Timout=60";
        d.Show();
        d.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
        Dispatcher.UIThread.RunJobs();
        Shoot(d, dir, name);
        d.Close();
    }

    /// Saves the window in the dark and the light theme as {name}-dark.png and {name}-light.png; a dialog window is shown and closed here.
    private static void Shoot(Window window, string dir, string name)
    {
        bool dialog = !window.IsVisible;
        if (dialog) window.Show();
        try
        {
            foreach (var (variant, theme) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
            {
                Application.Current!.RequestedThemeVariant = variant;
                Capture(window).Save(Path.Combine(dir, $"{name}-{theme}.png"));
            }
        }
        finally
        {
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            if (dialog) window.Hide();
        }
    }

    /// A picture of the window as it is laid out now.
    internal static Avalonia.Media.Imaging.Bitmap Capture(Control window)
    {
        // Drawn straight to a bitmap: the headless compositor sometimes stops producing frames in a full run.
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var size = new PixelSize((int)Math.Ceiling(window.Bounds.Width), (int)Math.Ceiling(window.Bounds.Height));
        var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size);
        bitmap.Render(window);
        return bitmap;
    }
}
