using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpExplorerTests
{
    internal static async Task<(MainWindow W, MainWindow.Session S)> Connected()
    {
        var w = new MainWindow();
        w.Show();
        var s = w.AddSession(MainWindowTests.FileDatabase());
        await w.Connect(s);
        Dispatcher.UIThread.RunJobs();
        return (w, s);
    }

    internal static List<string> Tables(MainWindow.Session s) => s.Node.Items.OfType<TreeViewItem>()
        .SelectMany(i => i.Items.OfType<TreeViewItem>()).Select(i => i.Tag).OfType<MainWindow.TableNode>().Select(t => t.Table.Table).ToList();

    private static List<string> Menu(ContextMenu menu) => menu.Items.OfType<MenuItem>().Select(m => (string)m.Header!).ToList();

    private static TreeViewItem SchemaItem(MainWindow.Session s) => s.Node.Items.OfType<TreeViewItem>().First(i => i.Tag is MainWindow.SchemaNode);

    [AvaloniaFact]
    public async Task Schema_menu_has_the_standard_commands()
    {
        var (w, s) = await Connected();
        try
        {
            var items = Menu(w.ContextMenuFor(SchemaItem(s)));
            foreach (var key in new[] { "Open SQL console", "Generate DDL to console", "Copy name", "Run SQL file…", "Export schema…",
                         "Empty all tables…", "Drop all tables…", "Refresh" })
                Assert.Contains(Lang.T(key), items);
            var table = SchemaItem(s).Items.OfType<TreeViewItem>().First();
            var tableItems = Menu(w.ContextMenuFor(table));
            Assert.Contains(Lang.T("Generate DDL to console"), tableItems);
            Assert.Contains(Lang.T("Copy name"), tableItems);
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public async Task Schema_tables_are_emptied_then_dropped_after_confirmation()
    {
        var (w, s) = await Connected();
        try
        {
            DropDialog? shown = null;
            await w.ClearSchema(s, "main", true, d => { shown = d; return Task.FromResult<IReadOnlyList<string>?>(d.Statements); });
            Assert.Equal(Tables(s).Count, shown!.Statements.Count(sql => sql.StartsWith("DELETE FROM")));
            using (var cmd = s.Database!.CreateCommand())
            {
                cmd.CommandText = "SELECT (SELECT count(*) FROM users) + (SELECT count(*) FROM posts)";
                Assert.Equal(0L, cmd.ExecuteScalar());
            }
            await w.ClearSchema(s, "main", false, d => Task.FromResult<IReadOnlyList<string>?>(d.Statements));
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(Tables(s));
            await w.ClearSchema(s, "main", false, d => throw new InvalidOperationException("no dialog without tables"));
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public async Task Generate_ddl_opens_a_console_with_the_create_statements()
    {
        var (w, s) = await Connected();
        try
        {
            await w.GenerateDdl(s, [], "main");
            var page = (ConsolePage)((TabItem)w.tabs.SelectedItem!).Content!;
            string text = page.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().First().Text;
            Assert.Contains("CREATE TABLE", text);
            Assert.Contains("users", text);
            Assert.Contains("posts", text);
            Assert.DoesNotContain("INSERT", text);
            Assert.Equal(OperationState.Succeeded, w.log.Operations[^1].State);
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public async Task Import_runs_in_the_background_and_refreshes_the_tree()
    {
        var (w, s) = await Connected();
        string dump = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        File.WriteAllText(dump, "CREATE TABLE imported (id INTEGER);\nINSERT INTO imported VALUES (1), (2);\n");
        try
        {
            await w.ImportFile(s, "main", d => { d.file.Text = dump; return Task.FromResult(d.Request); });
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("imported", Tables(s));
            var op = w.log.Operations[^1];
            Assert.Equal(OperationState.Succeeded, op.State);
            Assert.Contains(Path.GetFileName(dump), op.Title);
            Assert.Empty(s.Jobs);
        }
        finally { w.Close(); File.Delete(dump); }
    }

    [AvaloniaFact]
    public async Task Jobs_leave_the_session_usable_and_can_be_stopped()
    {
        var (w, s) = await Connected();
        var started = new TaskCompletionSource();
        var job = w.RunJob(s, "slow", async (op, db, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        await started.Task;
        Assert.False(s.Busy);
        Assert.Single(s.Jobs);
        var op = w.log.Operations[^1];
        Assert.NotNull(op.Stop);
        op.Stop!();
        await job;
        Assert.Equal(OperationState.Cancelled, op.State);
        Assert.Empty(s.Jobs);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Failed_jobs_are_logged_not_thrown()
    {
        var (w, s) = await Connected();
        await w.RunJob(s, "broken", (op, db, token) => throw new InvalidOperationException("boom"));
        var op = w.log.Operations[^1];
        Assert.Equal(OperationState.Failed, op.State);
        Assert.Contains(op.Entries(), e => e.Kind == LogKind.Error && e.Text.Contains("boom"));
        w.Close();
    }

    [AvaloniaFact]
    public async Task Sqlite_job_connections_see_attached_schemas()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        try
        {
            await w.CreateSchema(s, d => { d.name.Text = "spare"; d.file!.Text = file; return Task.FromResult(d.Sql); });
            using var db = await w.OpenJobConnection(s, default);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM pragma_database_list WHERE name = 'spare'";
            Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
        }
        finally
        {
            w.Close();
            SqliteConnection.ClearAllPools();
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Connection_and_schema_menus_offer_run_sql_file()
    {
        var (w, s) = await Connected();
        Assert.Contains(Lang.T("Run SQL file…"), Menu(w.ContextMenuFor(s.Node)));
        var schemaNode = s.Node.Items.OfType<TreeViewItem>().First(i => i.Tag is MainWindow.SchemaNode);
        Assert.Contains(Lang.T("Run SQL file…"), Menu(w.ContextMenuFor(schemaNode)));
        w.Close();
    }

    [AvaloniaFact]
    public async Task Closing_during_a_job_asks_and_then_stops_it()
    {
        var (w, s) = await Connected();
        var started = new TaskCompletionSource();
        var job = w.RunJob(s, "slow", async (op, db, token) => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); });
        await started.Task;
        w.confirmQuit = () => Task.FromResult(false);
        w.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.True(w.IsVisible);
        Assert.Single(s.Jobs);
        w.confirmQuit = () => Task.FromResult(true);
        w.Close();
        await job;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(OperationState.Cancelled, w.log.Operations[^1].State);
    }

    [AvaloniaFact]
    public async Task Table_schema_and_connection_menus_offer_export()
    {
        var (w, s) = await Connected();
        Assert.Contains(Lang.T("Export database…"), Menu(w.ContextMenuFor(s.Node)));
        var schemaNode = s.Node.Items.OfType<TreeViewItem>().First(i => i.Tag is MainWindow.SchemaNode);
        Assert.Contains(Lang.T("Export schema…"), Menu(w.ContextMenuFor(schemaNode)));
        var tables = schemaNode.Items.OfType<TreeViewItem>().ToList();
        Assert.Contains(Lang.T("Export table…"), Menu(w.ContextMenuFor(tables[0])));
        var tree = w.FindControl<TreeView>("tree")!;
        foreach (var t in tables) tree.SelectedItems.Add(t);
        Assert.Contains(Lang.T("Export tables ({0})…", tables.Count), Menu(w.ContextMenuFor(tables[0])));
        w.Close();
    }

    [AvaloniaFact]
    public async Task Export_writes_a_dump_that_imports_into_a_new_file()
    {
        var (w, s) = await Connected();
        string dump = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        var copy = MainWindowTests.FileDatabase("copy");
        try
        {
            ExportDialog? shown = null;
            await w.ExportTables(s, [], "main", false, d =>
            {
                shown = d;
                d.folder.Text = Path.GetDirectoryName(dump);
                d.fileName.Text = Path.GetFileName(dump);
                return Task.FromResult(d.Request);
            });
            Assert.Equal(2, shown!.checks.Values.Count(c => c.IsChecked == true));
            var op = w.log.Operations[^1];
            Assert.Equal(OperationState.Succeeded, op.State);
            Assert.Contains(Path.GetFileName(dump), op.Title);
            Assert.Contains(op.Entries(), e => e.Kind == LogKind.Success && e.Text.Contains(dump));

            using var db = (SqliteConnection)copy.CreateConnection(bulk: true);
            db.Open();
            using (var drop = db.CreateCommand()) { drop.CommandText = "DROP TABLE users; DROP TABLE posts"; drop.ExecuteNonQuery(); }
            var result = await new DumpImporter(copy, db, new OperationLog().Start("import", "t")).Run(dump, new ImportOptions(), default);
            Assert.Equal(0, result.Failed);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT group_concat(name, ',') FROM (SELECT name FROM users ORDER BY id)";
            Assert.Equal("Ada,Linus", cmd.ExecuteScalar());
            cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'posts'";
            Assert.Equal(1L, cmd.ExecuteScalar());
        }
        finally
        {
            w.Close();
            SqliteConnection.ClearAllPools();
            File.Delete(dump);
            try { File.Delete(copy.Database); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Export_dialog_remembers_the_last_options_in_the_window()
    {
        var (w, s) = await Connected();
        string dump = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        try
        {
            await w.ExportTables(s, [], "main", false, d =>
            {
                Assert.Equal("1000", d.rows.Text);
                d.content.SelectedIndex = 1;
                d.insert.SelectedIndex = 1;
                d.rows.Text = "250";
                d.folder.Text = Path.GetDirectoryName(dump);
                d.fileName.Text = Path.GetFileName(dump);
                return Task.FromResult(d.Request);
            });
            Assert.Equal(OperationState.Succeeded, w.log.Operations[^1].State);
            ExportChoices? second = null;
            await w.ExportTables(s, [], "main", false, d =>
            {
                second = d.Choices;
                Assert.Equal(Path.GetDirectoryName(dump), d.folder.Text); // the folder is remembered, the file name is new
                return Task.FromResult<ExportRequest?>(null);
            });
            Assert.Equal(new ExportChoices(1, true, 1, "250", false, false, true, Path.GetDirectoryName(dump)!), second);
        }
        finally
        {
            w.Close();
            File.Delete(dump);
        }
    }

    [AvaloniaFact]
    public async Task Import_offers_no_read_only_database()
    {
        var (w, s) = await Connected();
        string aux = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        using (var create = new SqliteConnection($"Data Source={aux};Pooling=False")) create.Open();
        try
        {
            using (var cmd = s.Database!.CreateCommand())
            {
                cmd.CommandText = $"ATTACH DATABASE '{aux}' AS aux; CREATE TABLE aux.notes(id INTEGER)";
                cmd.ExecuteNonQuery();
            }
            s.Profile = s.Profile.WithSchemaReadOnly("aux", true);
            ImportDialog? shown = null;
            await w.ImportFile(s, "main", d => { shown = d; return Task.FromResult<ImportRequest?>(null); });
            Assert.NotNull(shown);
            var targets = shown!.target.ItemsSource!.Cast<TableName>().ToList();
            Assert.NotEmpty(targets);
            Assert.DoesNotContain(targets, t => t.Schema == "aux");
        }
        finally { w.Close(); SqliteConnection.ClearAllPools(); File.Delete(aux); }
    }
}
