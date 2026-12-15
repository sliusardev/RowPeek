using System.Data.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// A developer's everyday tasks, each from start to end through the main window, on SQLite always and on live
/// MySQL and PostgreSQL with ROWPEEK_ENGINES=1 (ROWPEEK_MYSQL_PORT picks MariaDB or Percona). Every step leaves a
/// screenshot in TestResults/screens/usage in the dark and the light theme.
public partial class UsageScenarioTests
{
    public static TheoryData<string> Engines()
    {
        var data = new TheoryData<string> { "sqlite" };
        if (Environment.GetEnvironmentVariable("ROWPEEK_ENGINES") == "1") { data.Add("mysql"); data.Add("postgresql"); }
        return data;
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Find_a_table_filter_sort_and_page(string engine)
    {
        using var lab = await Lab.Start(engine, "find");
        for (int i = 0; i < 40; i++) lab.Exec($"CREATE TABLE {lab.T($"audit_{i:00}")} (id int PRIMARY KEY, note varchar(20))");
        await lab.RefreshTree();
        var w = lab.Window;
        // Ctrl+F in the tree, type part of the name, Enter opens the first match.
        lab.Session.Node.Focus();
        lab.Key(Key.F, RawInputModifiers.Control);
        Assert.True(w.treeSearch.IsFocused);
        w.KeyTextInput("order_it");
        lab.Shot("search");
        lab.Key(Key.Enter);
        await lab.Idle();
        var page = lab.Page("order_items");
        lab.Shot("opened");
        Assert.NotEmpty(page.Rows());
        // WHERE typed by hand.
        page.where.Text = "qty >= 3 AND product_id < 10";
        await page.ApplyFilters();
        await lab.Idle();
        Assert.Null(lab.Error());
        Assert.All(page.Rows(), r => Assert.True(Convert.ToInt32(r[2].Value) >= 3));
        lab.Shot("where");
        // Sort by a column, twice for descending.
        await lab.Click(page.HeaderTool("qty", "sort"));
        await lab.Click(page.HeaderTool("qty", "sort"));
        var qty = page.Rows().Select(r => Convert.ToInt32(r[2].Value)).ToList();
        Assert.Equal(qty.OrderByDescending(x => x), qty);
        lab.Shot("sorted");
        // Paging through a large table.
        page.where.Text = "";
        await page.ApplyFilters();
        await lab.Idle();
        var first = page.Rows()[0][0].Value;
        await lab.Click(lab.Tool(page, "Next page"));
        Assert.NotEqual(first, page.Rows()[0][0].Value);
        lab.Shot("page2");
        await lab.Click(lab.Tool(page, "Previous page"));
        Assert.Equal(first, page.Rows()[0][0].Value);
        // The filter builder.
        ((Avalonia.Controls.Primitives.ToggleButton)lab.Tool(page, "Filter builder")).IsChecked = true;
        await lab.Idle();
        var bar = page.builder;
        Assert.True(bar.IsVisible);
        var row = bar.GetVisualDescendants().OfType<StackPanel>().First(p => p.Tag != null).Children;
        ((ComboBox)row[1]).SelectedItem = "qty";
        ((ComboBox)row[2]).SelectedItem = "=";
        ((TextBox)row[3]).Text = "4";
        await lab.Idle(); // text changes reach the builder through the dispatcher, as typing does
        await lab.Click(bar.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Lang.T("Apply"))));
        Assert.Null(lab.Error());
        Assert.Equal("qty = 4", page.where.Text);
        Assert.NotEmpty(page.Rows());
        Assert.All(page.Rows(), r => Assert.Equal("4", r[2].Value));
        lab.Shot("builder");
        Assert.Null(lab.Error());
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Edit_rows_and_save(string engine)
    {
        using var lab = await Lab.Start(engine, "edit");
        await lab.Window.OpenTable(lab.Session, lab.Name("customers"));
        await lab.Idle();
        var page = lab.Page("customers");
        page.where.Text = "email = 'user7@example.com'";
        await page.ApplyFilters();
        await lab.Idle();
        var row = Assert.Single(page.Rows());
        int C(string name) => page.Column(name);
        row[C("name")].Set("Seven Changed");
        row[C("city")].Set(null);
        row[C("born")].Set("1990-02-28");
        row[C("prefs")].Set("{\"theme\": \"light\", \"tags\": [\"x\", \"y\"]}");
        row[C("vip")].Set(lab.Bool(true));
        lab.Shot("edited");
        // Undo puts everything back.
        await lab.Click(page.undo);
        Assert.False(page.HasChanges);
        Assert.Equal("Name 7", row[C("name")].Value);
        row[C("name")].Set("Seven Changed");
        row[C("city")].Set(null);
        row[C("born")].Set("1990-02-28");
        row[C("prefs")].Set("{\"theme\": \"light\", \"tags\": [\"x\", \"y\"]}");
        row[C("vip")].Set(lab.Bool(true));
        await lab.Save(page, "preview");
        Assert.Null(lab.Error());
        Assert.False(page.HasChanges);
        Assert.Equal("Seven Changed", lab.Scalar($"SELECT name FROM {lab.T("customers")} WHERE email = 'user7@example.com'"));
        Assert.Equal("<NULL>", lab.Scalar($"SELECT city FROM {lab.T("customers")} WHERE email = 'user7@example.com'"));
        Assert.Equal("1990-02-28", lab.Scalar($"SELECT born FROM {lab.T("customers")} WHERE email = 'user7@example.com'"));
        Assert.Contains("light", lab.Scalar($"SELECT prefs FROM {lab.T("customers")} WHERE email = 'user7@example.com'"));
        lab.Shot("saved");
        // A new row with only the required values, then deleting another.
        await lab.Click(page.addRow);
        var added = page.Rows().Single(r => r.Inserted);
        added[C("email")].Set("new@example.com");
        added[C("name")].Set("Newcomer");
        lab.Shot("added");
        await lab.Save(page);
        Assert.Null(lab.Error());
        Assert.Equal("1", lab.Scalar($"SELECT count(*) FROM {lab.T("customers")} WHERE email = 'new@example.com'"));
        Assert.Equal("0", lab.Scalar($"SELECT {(engine == "postgresql" ? "vip::int" : "vip")} FROM {lab.T("customers")} WHERE email = 'new@example.com'"));
        page.where.Text = "email = 'new@example.com'";
        await page.ApplyFilters();
        await lab.Idle();
        var fresh = Assert.Single(page.Rows());
        Assert.NotEqual("<null>", fresh[C("created_at")].Display);
        page.Grid().SelectedItem = fresh;
        await lab.Click(page.removeRow);
        lab.Shot("deleting");
        await lab.Save(page);
        Assert.Null(lab.Error());
        Assert.Equal("0", lab.Scalar($"SELECT count(*) FROM {lab.T("customers")} WHERE email = 'new@example.com'"));
        // A row other rows refer to cannot go; the user sees why and the edit stays to undo.
        page.where.Text = "id = 1";
        await page.ApplyFilters();
        await lab.Idle();
        page.Grid().SelectedItem = Assert.Single(page.Rows());
        await lab.Click(page.removeRow);
        await lab.Save(page);
        lab.Shot("blocked");
        Assert.NotNull(lab.Error() ?? lab.LogError());
        if (lab.Postgres) Assert.Contains("(id)=(1)", lab.Error()); // which key, not "Detail redacted"
        // The log's headline trims before its tools instead of running under them.
        var tools = lab.Window.logPanel.clear.Parent!;
        var headline = lab.Window.logPanel.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.Contains(lab.LogError()!) == true);
        Assert.True(headline.TranslatePoint(new(headline.Bounds.Width, 0), lab.Window)!.Value.X <= ((Visual)tools).TranslatePoint(default, lab.Window)!.Value.X + 1);
        Assert.True(page.HasChanges);
        Assert.Equal("1", lab.Scalar($"SELECT count(*) FROM {lab.T("customers")} WHERE id = 1"));
        page.Revert();
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Follow_foreign_keys_there_and_back(string engine)
    {
        using var lab = await Lab.Start(engine, "links");
        var w = lab.Window;
        await w.OpenTable(lab.Session, lab.Name("orders"));
        await lab.Idle();
        var orders = lab.Page("orders");
        orders.where.Text = "id = 5";
        await orders.ApplyFilters();
        await lab.Idle();
        var order = Assert.Single(orders.Rows());
        string customer = order[orders.Column("customer_id")].Value!;
        var grid = orders.Grid();
        grid.SelectedItem = order;
        grid.CurrentColumn = grid.Columns[orders.Column("customer_id")];
        lab.Shot("order");
        await orders.OpenParent();
        await lab.Idle();
        var customers = lab.Page("customers");
        Assert.Equal(customer, Assert.Single(customers.Rows())[0].Value);
        Assert.Contains(customer, customers.where.Text);
        lab.Shot("parent");
        // Back to every order of that customer.
        customers.Grid().SelectedItem = customers.Rows()[0];
        var link = Assert.Single(customers.Incoming(), l => l.Child.Table.Equals("orders", StringComparison.OrdinalIgnoreCase));
        await customers.OpenChildren(link);
        await lab.Idle();
        Assert.Same(orders, lab.Page("orders"));
        Assert.Equal(lab.Count("orders", $"customer_id = {customer}"), orders.Rows().Count);
        Assert.All(orders.Rows(), r => Assert.Equal(customer, r[orders.Column("customer_id")].Value));
        lab.Shot("children");
        Assert.Null(lab.Error());
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Fix_a_connection_that_fails(string engine)
    {
        using var lab = await Lab.Start(engine, "connect", connect: false);
        var w = lab.Window;
        var good = lab.Session.Profile;
        // A wrong port (or a missing file): the reason shows in the status bar and nothing half-opens.
        var broken = engine == "sqlite" ? good with { Database = Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid() + ".db") }
            : good with { Port = 1 };
        broken.Password = good.Password;
        lab.Session.Profile = broken;
        await w.Connect(lab.Session);
        await lab.Idle();
        lab.Shot("refused");
        Assert.Null(lab.Session.Database);
        Assert.Equal("Text.Error", lab.Session.StatusTone);
        string reason = lab.Session.Status!();
        // The reason names what to check: the file, or the host and port nothing answers at.
        Assert.Contains(engine == "sqlite" ? Lang.T("File not found: {0}", broken.Database) : Lang.T("Nothing answers at {0}. Is the server running, and is the port right?", $"{broken.Host}:1"), reason);
        if (engine == "sqlite") Assert.False(File.Exists(broken.Database), "a mistyped path must not create an empty database");
        // The Log keeps the failed attempt after the status bar has moved on.
        var failed = w.log.Operations.Last();
        Assert.Equal((Lang.T("Connecting"), OperationState.Failed), (failed.Title, failed.State));
        Assert.Contains(reason.Split(" · ")[^1], failed.Summary);
        lab.Session.Profile = good;
        await w.Connect(lab.Session);
        await lab.Idle();
        Assert.NotNull(lab.Session.Database);
        Assert.Equal("Text.Success", lab.StatusTone());
        lab.Shot("connected");
        if (engine != "mysql") return;
        // A wrong password asks again instead of failing; the right one connects.
        await w.Disconnect(lab.Session);
        lab.Exec("DROP USER IF EXISTS 'rp_dev'@'%'");
        lab.Exec("CREATE USER 'rp_dev'@'%' IDENTIFIED BY 'right-one'");
        lab.Exec($"GRANT ALL ON {Lab.Scratch}.* TO 'rp_dev'@'%'");
        try
        {
            lab.Session.Profile = good with { User = "rp_dev", SavePassword = false };
            var connecting = w.Connect(lab.Session);
            foreach (var attempt in new[] { "wrong", "right-one" })
            {
                var prompt = await lab.WaitForDialog();
                lab.ShotOf(prompt, "password-" + attempt);
                prompt.GetVisualDescendants().OfType<TextBox>().Single().Text = attempt;
                await lab.Click(Lab.Primary(prompt));
            }
            await connecting;
            await lab.Idle();
            Assert.NotNull(lab.Session.Database);
        }
        finally { lab.Exec("DROP USER IF EXISTS 'rp_dev'@'%'"); }
    }
}

/// One scenario's world: a realistic little shop database on one engine and a main window connected to it.
internal sealed class Lab : IDisposable
{
    public const string Scratch = "rowpeek_usage";
    public string Engine { get; }
    public string Scenario { get; }
    public MainWindow Window { get; }
    public MainWindow.Session Session { get; }
    public string Schema => Engine == "sqlite" ? "main" : Scratch;
    private DbConnection admin;
    private readonly DbConnection main;
    private readonly string? file;
    private readonly Profile profile;
    private readonly List<(string Name, DbConnection? Connection, string? File)> extras = [];
    private string scratch = Scratch;
    private int step;

    private static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    private Lab(string engine, string scenario)
    {
        Engine = engine;
        Scenario = scenario;
        switch (engine)
        {
            case "sqlite":
                file = Path.Combine(Path.GetTempPath(), $"rowpeek-usage-{Guid.NewGuid():N}.db");
                profile = new Profile(Guid.NewGuid(), "shop", RowPeek.Engine.SQLite, "", 0, "", file, false);
                admin = SqliteFile(file);
                break;
            case "mysql":
                var root = new Profile(Guid.NewGuid(), "shop", RowPeek.Engine.MySQL, Env("ROWPEEK_MYSQL_HOST", "127.0.0.1"),
                    int.Parse(Env("ROWPEEK_MYSQL_PORT", "3306")), Env("ROWPEEK_MYSQL_USER", "root"), "", false) { Password = Env("ROWPEEK_MYSQL_PASSWORD", "") };
                admin = root.CreateConnection();
                admin.Open();
                Exec($"DROP DATABASE IF EXISTS {Scratch}");
                Exec($"CREATE DATABASE {Scratch}");
                Exec($"USE {Scratch}");
                profile = root with { Database = Scratch };
                profile.Password = root.Password;
                break;
            default:
                var pg = new Profile(Guid.NewGuid(), "shop", RowPeek.Engine.PostgreSQL, Env("ROWPEEK_PG_HOST", "127.0.0.1"),
                    int.Parse(Env("ROWPEEK_PG_PORT", "5432")), Env("ROWPEEK_PG_USER", "postgres"), Env("ROWPEEK_PG_DATABASE", "postgres"), false)
                    { Password = Env("ROWPEEK_PG_PASSWORD", "") };
                admin = pg.CreateConnection();
                admin.Open();
                Exec($"DROP SCHEMA IF EXISTS {Scratch} CASCADE");
                Exec($"CREATE SCHEMA {Scratch}");
                profile = pg;
                break;
        }
        main = admin;
        Seed();
        Window = new MainWindow { Width = 1400, Height = 860 };
        Window.Show();
        Session = Window.AddSession(profile);
        Window.tree.SelectedItem = Session.Node;
    }

    public static async Task<Lab> Start(string engine, string scenario, bool connect = true)
    {
        var lab = new Lab(engine, scenario);
        if (connect)
        {
            await lab.Window.Connect(lab.Session);
            await lab.Idle();
            Assert.True(lab.Session.Database != null, lab.Session.Status?.Invoke());
        }
        return lab;
    }

    public bool MySql => Engine == "mysql";
    public bool Postgres => Engine == "postgresql";
    public string Q(string name) => profile.Quote(name);
    public string T(string table) => Engine == "sqlite" ? Q(table) : $"{Q(scratch)}.{Q(table)}";

    private static SqliteConnection SqliteFile(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON";
        cmd.ExecuteNonQuery();
        return db;
    }

    /// A second database with the same tables and rows ("prod" beside "dev"), and a profile for it.
    public Profile Second(string suffix, Action? change = null, bool seed = true)
    {
        string name = Scratch + "_" + suffix;
        Profile result;
        if (Engine == "sqlite")
        {
            string path = Path.Combine(Path.GetTempPath(), $"rowpeek-usage-{suffix}-{Guid.NewGuid():N}.db");
            admin = SqliteFile(path);
            extras.Add((name, admin, path));
            result = profile with { Id = Guid.NewGuid(), Name = suffix, Database = path };
        }
        else
        {
            Exec(MySql ? $"DROP DATABASE IF EXISTS {name}" : $"DROP SCHEMA IF EXISTS {name} CASCADE");
            Exec(MySql ? $"CREATE DATABASE {name}" : $"CREATE SCHEMA {name}");
            extras.Add((name, null, null));
            result = profile with { Id = Guid.NewGuid(), Name = suffix, Database = MySql ? name : profile.Database };
            result.Password = profile.Password;
        }
        scratch = name;
        try { if (seed) Seed(); change?.Invoke(); }
        finally { scratch = Scratch; admin = main; }
        return result;
    }
    public TableName Name(string table) => new(Schema, table);
    public string Bool(bool value) => Postgres ? (value ? "true" : "false") : value ? "1" : "0";

    private void Seed()
    {
        string id = Engine switch { "mysql" => "int AUTO_INCREMENT PRIMARY KEY", "postgresql" => "int GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY", _ => "INTEGER PRIMARY KEY" };
        string json = Engine switch { "mysql" => "json", "postgresql" => "jsonb", _ => "text" };
        string stamp = Engine == "postgresql" ? "timestamp DEFAULT now()" : Engine == "mysql" ? "datetime DEFAULT CURRENT_TIMESTAMP" : "text DEFAULT CURRENT_TIMESTAMP";
        string boolean = Engine == "postgresql" ? "boolean" : "smallint";
        Exec($"""
            CREATE TABLE {T("customers")} (
              id {id}, email varchar(190) NOT NULL UNIQUE, name varchar(100) NOT NULL, city varchar(60),
              born date, vip {boolean} NOT NULL DEFAULT {(Postgres ? "false" : "0")}, prefs {json}, created_at {stamp})
            """);
        Exec($"CREATE TABLE {T("products")} (id {id}, sku varchar(30) NOT NULL UNIQUE, title varchar(120) NOT NULL, price decimal(10,2) NOT NULL)");
        Exec($"""
            CREATE TABLE {T("orders")} (
              id {id}, customer_id int NOT NULL, placed_on date NOT NULL,
              status varchar(20) NOT NULL DEFAULT 'new', total decimal(10,2),
              FOREIGN KEY (customer_id) REFERENCES {T("customers")}(id))
            """);
        Exec($"""
            CREATE TABLE {T("order_items")} (
              order_id int NOT NULL, product_id int NOT NULL, qty int NOT NULL,
              PRIMARY KEY (order_id, product_id),
              FOREIGN KEY (order_id) REFERENCES {T("orders")}(id), FOREIGN KEY (product_id) REFERENCES {T("products")}(id))
            """);
        string[] cities = ["Kyiv", "Lviv", "Odesa", "Dnipro", "Kharkiv"];
        string[] states = ["new", "paid", "shipped", "cancelled"];
        Insert("customers", "id, email, name, city, born, vip, prefs", Enumerable.Range(1, 300).Select(i =>
            $"({i}, 'user{i}@example.com', 'Name {i}', {(i % 7 == 0 ? "NULL" : $"'{cities[i % 5]}'")}, '{1960 + i % 40}-{1 + i % 12:00}-{1 + i % 28:00}', {(i % 10 == 0 ? Bool(true) : Bool(false))}, {(i % 3 == 0 ? "'{\"theme\": \"dark\"}'" : "NULL")})"));
        Insert("products", "id, sku, title, price", Enumerable.Range(1, 40).Select(i => $"({i}, 'SKU-{i:000}', 'Product {i}', {Inv(i * 3 + 0.99m)})"));
        Insert("orders", "id, customer_id, placed_on, status, total", Enumerable.Range(1, 1200).Select(i =>
            $"({i}, {1 + i * 7 % 300}, '2025-{1 + i % 12:00}-{1 + i % 28:00}', '{states[i % 4]}', {Inv(i % 500 + 0.5m)})"));
        Insert("order_items", "order_id, product_id, qty", Enumerable.Range(1, 1200).SelectMany(i =>
            new[] { $"({i}, {1 + i % 40}, {1 + i % 5})", $"({i}, {1 + (i + 13) % 40}, {1 + (i + 2) % 5})" }));
        if (Postgres)
            foreach (var t in new[] { "customers", "products", "orders" })
                Exec($"SELECT setval(pg_get_serial_sequence('{scratch}.{t}', 'id'), (SELECT max(id) FROM {T(t)}))");
    }

    private static string Inv(decimal d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void Insert(string table, string columns, IEnumerable<string> rows)
    {
        foreach (var chunk in rows.Chunk(300))
            Exec($"INSERT INTO {T(table)} ({columns}) VALUES {string.Join(", ", chunk)}");
    }

    public void Exec(string sql)
    {
        using var cmd = admin.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public string Scalar(string sql)
    {
        using var cmd = admin.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() switch
        {
            null => "<none>", DBNull => "<NULL>", bool b => b ? "1" : "0", DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd") : d.ToString("yyyy-MM-dd HH:mm:ss"),
            DateOnly d => d.ToString("yyyy-MM-dd"),
            MySqlConnector.MySqlDateTime m => m.GetDateTime().ToString(m.GetDateTime().TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss"),
            var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!
        };
    }

    public int Count(string table, string? where = null) =>
        int.Parse(Scalar($"SELECT count(*) FROM {T(table)}" + (where == null ? "" : " WHERE " + where)));

    public async Task Idle()
    {
        for (int i = 0; i < 6000; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (Window.sessions.All(x => !x.Busy && x.Jobs.Count == 0)) break;
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
    }

    public Task RefreshTree() => Window.RefreshTree(Session).ContinueWith(_ => Idle(), TaskScheduler.FromCurrentSynchronizationContext()).Unwrap();

    public void Key(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Window.KeyPress(key, modifiers, PhysicalKey.None, null);
        Window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
    }

    public Task Click(Button button, MainWindow.Session _) => Click(button);

    public async Task Click(Button button)
    {
        Assert.True(button.IsEffectivelyEnabled, "Button is disabled: " + ToolTip.GetTip(button));
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Idle();
    }

    public Button Tool(Control page, string tooltip) =>
        page.GetVisualDescendants().OfType<Button>().First(b => Equals(ToolTip.GetTip(b), Lang.T(tooltip)) || ToolTip.GetTip(b)?.ToString() == Lang.T(tooltip));

    public async Task Type(string text)
    {
        foreach (char c in text)
        {
            Window.KeyTextInput(c.ToString());
            await Idle();
        }
    }

    /// A key press; with a page, in its SQL editor.
    public async Task Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None, Control? page = null)
    {
        if (page != null) page.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First().TextArea.Focus();
        Window.KeyPress(key, modifiers, PhysicalKey.None, null);
        Window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        await Idle();
    }

    /// Starts an action that asks for confirmation, accepts it and waits for the action to finish.
    public async Task Accept(Func<Task> action, string shot)
    {
        var running = action();
        var dialog = await WaitForDialog();
        ShotOf(dialog, shot);
        await Click(Primary(dialog));
        await running;
        await Idle();
    }

    /// Types into one field of a column row of a structure editor, as the user does.
    public void SetField(StructurePage page, string column, string field, string value)
    {
        var list = Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(page).OfType<StackPanel>().First(p => p.Children.FirstOrDefault() is StackPanel h
            && h.Children.OfType<TextBlock>().Any(t => t.Text == Lang.T("Type")));
        var titles = ((StackPanel)list.Children[0]).Children.OfType<TextBlock>().Select(t => t.Text).ToList();
        var line = list.Children.Skip(1).OfType<StackPanel>().Single(l => l.Children[0] is Border { Child: TextBox name } && name.Text == column);
        var cell = (Border)line.Children[titles.IndexOf(Lang.T(field))];
        switch (cell.Child)
        {
            case CheckBox check: check.IsChecked = value == "1"; break;
            case AutoCompleteBox box: box.Text = value; break;
            case TextBox box: box.Text = value; break;
        }
        Dispatcher.UIThread.RunJobs();
    }

    public int CountIn(Profile other, string schema, string table)
    {
        using var db = other.CreateConnection();
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM {(Engine == "sqlite" ? Q(table) : Q(schema) + "." + Q(table))}";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// Clicks an entry of the tree's context menu for the item; its work goes on in the background.
    public Task MenuItem(TreeViewItem item, string header)
    {
        var entry = Window.ContextMenuFor(item).Items.OfType<MenuItem>().Single(i => Equals(i.Header, Lang.T(header)));
        Assert.True(entry.IsEnabled, header + " is disabled");
        entry.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
        return Idle();
    }

    public TreeViewItem SchemaItem(MainWindow.Session session, string schema) => session.Node.Items.OfType<TreeViewItem>()
        .First(i => i.Tag is MainWindow.SchemaNode n && n.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase));

    public TreeViewItem TableItem(MainWindow.Session session, string table) => session.Node.Items.OfType<TreeViewItem>()
        .SelectMany(s => s.Items.OfType<TreeViewItem>().SelectMany(i => i.Items.OfType<TreeViewItem>().Prepend(i)))
        .First(i => i.Tag is MainWindow.TableNode t && t.Table.Table.Equals(table, StringComparison.OrdinalIgnoreCase));

    public async Task<T> WaitFor<T>(Func<T?> probe) where T : class
    {
        for (int i = 0; i < 1500; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (probe() is { } found) { await Idle(); return found; }
            await Task.Delay(10);
        }
        throw new TimeoutException("Nothing appeared");
    }

    /// The server's id of the session's own connection.
    public async Task<string> SessionId()
    {
        using var cmd = Session.Database!.CreateCommand();
        cmd.CommandText = MySql ? "SELECT CONNECTION_ID()" : "SELECT pg_backend_pid()";
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    public static Button Primary(Window dialog) =>
        dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary") || b.Classes.Contains("danger"));

    /// Clicks Submit and accepts the preview of the statements, as the user does with the default settings.
    public async Task Save(DataPage page, string? shot = null)
    {
        await Click(page.save);
        var preview = await WaitForDialog();
        if (shot != null) ShotOf(preview, shot);
        await Click(Primary(preview));
        await Idle();
    }

    /// Saves a dialog window in both themes.
    public void ShotOf(Window dialog, string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(TestApp.RepoRoot, "TestResults", "screens", "usage", Scenario)).FullName;
        var app = Application.Current!;
        var previous = app.RequestedThemeVariant;
        step++;
        try
        {
            foreach (var (variant, theme) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
            {
                app.RequestedThemeVariant = variant;
                ScreenshotTests.Capture(dialog).Save(Path.Combine(dir, $"{Engine}-{step:00}-{name}-{theme}.png"));
            }
        }
        finally { app.RequestedThemeVariant = previous; }
    }

    public async Task<Window> WaitForDialog()
    {
        for (int i = 0; i < 500; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (Window.OwnedWindows.OfType<Window>().FirstOrDefault(x => x.IsVisible) is { } dialog) return dialog;
            await Task.Delay(10);
        }
        throw new TimeoutException("No dialog appeared");
    }

    /// The page of the selected document, which must show the table.
    public DataPage Page(string table)
    {
        var tab = Assert.IsType<TabItem>(Window.tabs.SelectedItem);
        var doc = Assert.IsType<MainWindow.Document>(tab.Tag);
        Assert.Equal(table, doc.Table?.Table, StringComparer.OrdinalIgnoreCase);
        return Assert.IsType<DataPage>(tab.Content);
    }

    /// The error the session reports in the status bar, if any.
    public string? Error() => Session.StatusTone == "Text.Error" ? Session.Status?.Invoke() : null;

    /// The theme key of the connection dot on the session's tree node, or null when it shows none.
    public string? Dot()
    {
        if (Session.Node.GetLogicalDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().FirstOrDefault()?.Fill is not ISolidColorBrush fill) return null;
        return new[] { "Status.Connected", "Status.Lost", "Status.Idle" }.FirstOrDefault(key =>
            Window.TryFindResource(key, Window.ActualThemeVariant, out var brush) && brush is ISolidColorBrush b && b.Color == fill.Color);
    }

    public string? LogError() => Window.log.Operations.LastOrDefault(o => o.State == OperationState.Failed)?.Summary;

    public string StatusTone() => Session.Status != null ? Session.StatusTone : Session.Database != null ? "Text.Success" : "Text.Secondary";

    /// Saves the window as it is now, in both themes.
    public void Shot(string name) => ShotOf(Window, name);

    public void Dispose()
    {
        foreach (var tab in Window.tabs.Items.OfType<TabItem>().ToList())
            if (tab.Content is DataPage page) page.Revert();
        Window.Close();
        try
        {
            foreach (var name in extras.Select(x => x.Name).Prepend(Scratch))
                if (Engine == "mysql") Exec($"DROP DATABASE IF EXISTS {name}");
                else if (Engine == "postgresql") Exec($"DROP SCHEMA IF EXISTS {name} CASCADE");
        }
        finally
        {
            admin.Dispose();
            foreach (var (_, connection, path) in extras)
            {
                connection?.Dispose();
                if (path != null) { SqliteConnection.ClearAllPools(); try { File.Delete(path); } catch (IOException) { } }
            }
            if (file != null) { SqliteConnection.ClearAllPools(); try { File.Delete(file); } catch (IOException) { } }
        }
    }
}
