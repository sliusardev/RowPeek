using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// Renders the README pictures on a small shop database to TestResults/screens/readme (dark and light);
/// copy the ones the README uses to docs/screenshots by hand.
public class ReadmeScreenshots
{
    private static readonly string Dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens", "readme");

    [AvaloniaFact]
    public async Task Render_table_editor_and_console()
    {
        Directory.CreateDirectory(Dir);
        string file = ShopDatabase();
        bool log = UiSettings.LogOpen;
        var window = new MainWindow { Width = 1520, Height = 860 };
        window.Show();
        try
        {
            var shop = window.AddSession(new Profile(Guid.NewGuid(), "shop-local", Engine.SQLite, "", 0, "", file, false) with { Color = ConnectionColor.Green });
            window.AddSession(new Profile(Guid.NewGuid(), "analytics", Engine.PostgreSQL, "10.0.4.12", 5432, "postgres", "crm", true)
                with { Tier = DeploymentTier.Staging });
            window.AddSession(new Profile(Guid.NewGuid(), "shop-production", Engine.MySQL, "db.example.com", 3306, "app", "shop", true)
                with { Color = ConnectionColor.Red, Tier = DeploymentTier.Production });
            await window.Connect(shop);
            window.current = shop;
            await window.OpenTable(shop, new TableName("main", "customers"));
            await window.OpenTable(shop, new TableName("main", "orders"));
            var orders = (DataPage)window.tabs.SelectedContent!;
            orders.where.Text = "status <> 'cancelled'";
            orders.orderBy.Text = "total DESC";
            await orders.ApplyFilters();
            await Settle(window);
            orders.Rows()[1][2].Set("shipped");
            orders.Grid().SelectedIndex = 1;
            if (window.logPanel.IsOpen) window.logPanel.toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle(window);
            Shoot(window, "table");

            window.NewConsole(shop, null, """
                -- Best customers by revenue
                SELECT c.name,
                       c.country,
                       COUNT(o.id)            AS orders,
                       ROUND(SUM(o.total), 2) AS spent
                FROM customers c
                JOIN orders o ON o.customer_id = c.id
                WHERE o.status <> 'cancelled'
                GROUP BY c.id
                ORDER BY spent DESC;
                """);
            await Settle(window);
            var console = (ConsolePage)window.tabs.SelectedContent!;
            console.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 100 && console.results.ItemsSource is null; i++) await Settle(window);
            window.logPanel.Open(window.log.Operations.Last());
            await Settle(window);
            Shoot(window, "console");
            ((DataPage)((TabItem)window.tabs.Items[1]!).Content!).undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        finally
        {
            window.Close();
            UiSettings.SaveLog(log, UiSettings.LogHeight);
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    private static async Task Settle(Window window)
    {
        for (int i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(40);
        }
        window.UpdateLayout();
    }

    private static void Shoot(Window window, string name)
    {
        foreach (var (variant, theme) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            ScreenshotTests.Capture(window).Save(Path.Combine(Dir, $"{name}-{theme}.png"));
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
    }

    /// A small shop: customers, products and a few dozen orders with items.
    private static string ShopDatabase()
    {
        // Inside the repository, so the path in the status bar names no user folder.
        string folder = Path.Combine(TestApp.RepoRoot, "TestResults", "demo");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "shop.db");
        File.Delete(file);
        using var db = new SqliteConnection($"Data Source={file};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE customers(id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL UNIQUE, country TEXT, created_at TEXT NOT NULL);
            CREATE TABLE products(id INTEGER PRIMARY KEY, sku TEXT NOT NULL UNIQUE, title TEXT NOT NULL, price NUMERIC NOT NULL, stock INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE orders(id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers(id), status TEXT NOT NULL DEFAULT 'new',
                total NUMERIC NOT NULL, created_at TEXT NOT NULL, note TEXT);
            CREATE TABLE order_items(order_id INTEGER NOT NULL REFERENCES orders(id), product_id INTEGER NOT NULL REFERENCES products(id),
                quantity INTEGER NOT NULL, price NUMERIC NOT NULL, PRIMARY KEY(order_id, product_id));
            CREATE INDEX orders_status_created ON orders(status, created_at);
            CREATE VIEW revenue_by_month AS SELECT substr(created_at, 1, 7) AS month, SUM(total) AS revenue FROM orders GROUP BY 1;
            """;
        cmd.ExecuteNonQuery();
        string[] names = ["Ada Lovelace", "Linus Torvalds", "Grace Hopper", "Margaret Hamilton", "Dennis Ritchie", "Barbara Liskov",
            "Ken Thompson", "Radia Perlman", "Guido van Rossum", "Frances Allen", "Anders Hejlsberg", "Hedy Lamarr"];
        string[] countries = ["UK", "FI", "US", "US", "US", "US", "US", "US", "NL", "US", "DK", "AT"];
        (string Sku, string Title, decimal Price)[] products =
        [
            ("KB-101", "Mechanical keyboard", 129.00m), ("MS-220", "Wireless mouse", 39.90m), ("MN-270", "27\" 4K monitor", 349.00m),
            ("HD-500", "Noise-cancelling headphones", 219.50m), ("DK-010", "USB-C dock", 89.00m), ("CB-002", "Braided USB-C cable", 12.90m),
            ("ST-330", "Laptop stand", 45.00m), ("WC-108", "1080p webcam", 64.99m)
        ];
        string[] statuses = ["paid", "shipped", "delivered", "new", "paid", "delivered", "cancelled", "shipped"];
        string?[] notes = [null, "Gift wrap, please", null, null, "Leave at the reception", null, null, "Call before delivery"];
        var random = new Random(7);
        using var tx = db.BeginTransaction();
        void Exec(string sql, params object?[] values)
        {
            using var c = db.CreateCommand();
            c.Transaction = tx;
            c.CommandText = sql;
            for (int i = 0; i < values.Length; i++) c.Parameters.AddWithValue($"$p{i}", values[i] ?? DBNull.Value);
            c.ExecuteNonQuery();
        }
        for (int i = 0; i < names.Length; i++)
            Exec("INSERT INTO customers(name, email, country, created_at) VALUES($p0, $p1, $p2, $p3)", names[i],
                names[i].ToLowerInvariant().Replace(' ', '.') + "@example.com", countries[i], $"2025-{1 + i % 12:00}-{3 + i * 2:00} 10:{i * 4:00}:00");
        foreach (var p in products)
            Exec("INSERT INTO products(sku, title, price, stock) VALUES($p0, $p1, $p2, $p3)", p.Sku, p.Title, p.Price, random.Next(0, 240));
        for (int order = 1; order <= 48; order++)
        {
            var items = Enumerable.Range(0, products.Length).OrderBy(_ => random.Next()).Take(random.Next(1, 4))
                .Select(i => (Product: i + 1, Quantity: random.Next(1, 4), products[i].Price)).ToList();
            decimal total = items.Sum(i => i.Quantity * i.Price);
            Exec("INSERT INTO orders(customer_id, status, total, created_at, note) VALUES($p0, $p1, $p2, $p3, $p4)", random.Next(1, names.Length + 1),
                statuses[order % statuses.Length], total, $"2026-{1 + order / 5:00}-{1 + order * 7 % 28:00} {8 + order % 12:00}:{order * 13 % 60:00}:00",
                notes[order % notes.Length]);
            foreach (var item in items)
                Exec("INSERT INTO order_items(order_id, product_id, quantity, price) VALUES($p0, $p1, $p2, $p3)", order, item.Product, item.Quantity, item.Price);
        }
        tx.Commit();
        return file;
    }
}
