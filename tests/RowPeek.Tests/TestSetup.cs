using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(RowPeek.Tests.TestApp))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace RowPeek.Tests;

public static class TestApp
{
    /// Every test run gets its own data directory, so the user's real profiles and settings are never touched.
    [ModuleInitializer]
    internal static void IsolateData()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rowpeek-tests-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("ROWPEEK_DATA_DIR", dir);
        Secrets.Store = new MemorySecretStore(); // never the user's real keychain
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    /// Repository root (folder with RowPeek.csproj), for source-level guard tests and artifacts.
    public static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RowPeek.csproj"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
        }
    }
}

/// An in-memory stand-in for the operating system's password store.
internal sealed class MemorySecretStore : ISecretStore
{
    public Dictionary<string, string> Items { get; } = [];
    public bool Broken { get; set; }
    public string Name => Lang.T("Windows Credential Manager");
    public string? Read(string key) => Broken ? throw new InvalidOperationException("locked") : Items.GetValueOrDefault(key);
    public void Write(string key, string secret) { if (Broken) throw new InvalidOperationException("locked"); Items[key] = secret; }
    public void Delete(string key) { if (Broken) throw new InvalidOperationException("locked"); Items.Remove(key); }
}

/// Hosts a page in a headless window and tracks every database operation it starts.
internal sealed class Ui : IDisposable
{
    private readonly List<Task> operations = [];
    public Window Window { get; } = new() { Width = 1400, Height = 800 };
    public Exception? Failure { get; set; }

    public Ui() => Window.Show();

    public Func<Func<CancellationToken, Task>, Task> Work => job =>
    {
        var task = Run(job);
        operations.Add(task);
        return task;
    };

    private async Task Run(Func<CancellationToken, Task> job)
    {
        try { await job(CancellationToken.None); }
        catch (Exception e) { Failure = e; }
    }

    public async Task Idle()
    {
        Dispatcher.UIThread.RunJobs();
        while (operations.Any(t => !t.IsCompleted)) await Task.WhenAll(operations.ToArray());
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
    }

    public async Task Click(Button button)
    {
        Assert.True(button.IsEffectivelyEnabled, "Button is disabled: " + ToolTip.GetTip(button));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Idle();
    }

    public async Task<DataPage> Open(Profile profile, System.Data.Common.DbConnection db, string schema, string table)
    {
        var page = new DataPage(profile, db, new TableName(schema, table), Work)
        {
            ConfirmChanges = (_, _) => Task.FromResult(true)
        };
        Window.Content = page;
        await page.Load(0, default);
        await Idle();
        return page;
    }

    public void Dispose() => Window.Close();
}

internal static class PageExtensions
{
    private static string Temp(ExportFormat format) =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rowpeek-export-" + Guid.NewGuid() + "." + ResultExport.Extension(format));

    /// Exports the result on show through the dialog's own request into a temporary file and returns its text.
    public static async Task<string> ExportTo(this ConsolePage page, Ui ui, ExportFormat format, Action<ResultExportDialog>? choose = null)
    {
        string file = Temp(format);
        page.AskExport = dialog => { choose?.Invoke(dialog); dialog.path.Text = file; return Task.FromResult(dialog.Request); };
        try
        {
            await page.ExportResult(format);
            await ui.Idle();
            Assert.Null(ui.Failure);
            return File.ReadAllText(file);
        }
        finally { File.Delete(file); }
    }

    public static DataGrid Grid(this Control page) => page.GetVisualDescendants().OfType<DataGrid>().Single();
    public static List<TableRow> Rows(this DataPage page) => page.Grid().ItemsSource.Cast<TableRow>().ToList();

    public static Button HeaderTool(this DataPage page, string column, string tool)
    {
        var header = page.Grid().Columns.Select(c => (Grid)c.Header!)
            .Single(h => ((TextBlock)h.Children[1]).Text == column);
        return header.Children.OfType<Button>().Single(b => Equals(b.Tag, tool));
    }

    public static int Column(this DataPage page, string column) =>
        page.Grid().Columns.Select((c, i) => (c, i)).Single(x => ((TextBlock)((Grid)x.c.Header!).Children[1]).Text == column).i;
}

/// In-memory SQLite database shared by the table-editor tests.
internal sealed class Sqlite : IDisposable
{
    public SqliteConnection Db { get; } = new("Data Source=:memory:");
    public Profile Profile { get; } = new(Guid.NewGuid(), "fixture", Engine.SQLite, "", 0, "", ":memory:", false);

    public Sqlite()
    {
        Db.Open();
        Exec("""
            CREATE TABLE stock(site INTEGER, sku INTEGER, title TEXT, "first name" TEXT, PRIMARY KEY(site, sku));
            INSERT INTO stock VALUES(1,1,'Alpha','Zed'),(2,1,'Bravo','Amy'),(3,2,'Charlie','Bob');
            CREATE TABLE audit(message TEXT);
            INSERT INTO audit VALUES('Entry');
            CREATE TABLE many(id INTEGER PRIMARY KEY, n INTEGER, note TEXT NOT NULL DEFAULT 'n/a', blob BLOB);
            WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 250)
            INSERT INTO many(id, n) SELECT x, x * 10 FROM c;
            ATTACH DATABASE ':memory:' AS aux;
            CREATE TABLE aux.notes(id INTEGER PRIMARY KEY, body TEXT DEFAULT 'draft');
            INSERT INTO aux.notes(body) VALUES('first');
            """);
    }

    public void Exec(string sql)
    {
        using var cmd = Db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public string Scalar(string sql)
    {
        using var cmd = Db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() switch { null => "<none>", DBNull => "<NULL>", var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)! };
    }

    public void Dispose() => Db.Dispose();
}
