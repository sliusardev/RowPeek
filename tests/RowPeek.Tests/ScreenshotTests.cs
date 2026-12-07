using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// Renders the main window, the dump dialogs and an import log to TestResults/screens for visual review (dark and light).
public class ScreenshotTests
{
    [AvaloniaFact]
    public async Task Render_main_window()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        var window = new MainWindow { Width = 1600, Height = 900 };
        window.Show();
        var s = window.AddSession(MainWindowTests.FileDatabase("localhost"));
        window.AddSession(new Profile(Guid.NewGuid(), "prod-replica", Engine.PostgreSQL, "10.0.4.12", 5432, "postgres", "crm", true));
        window.AddSession(new Profile(Guid.NewGuid(), "legacy-shop", Engine.MySQL, "127.0.0.1", 3306, "root", "shop", false));
        await window.Connect(s);
        await window.OpenTable(s, new TableName("main", "posts"));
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

    /// The headless renderer may not have produced a frame yet (null), e.g. right after a theme change or under load
    /// in a full test run: lay the window out, run the dispatcher and tick the render timer again, waiting a little
    /// longer each time, before giving up.
    internal static Avalonia.Media.Imaging.WriteableBitmap Capture(Window window)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            window.InvalidateVisual();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (window.CaptureRenderedFrame() is { } frame) return frame;
            Thread.Sleep(Math.Min(10 * (attempt + 1), 100));
        }
        throw new InvalidOperationException("The headless renderer produced no frame.");
    }
}
