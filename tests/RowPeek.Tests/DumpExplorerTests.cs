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
        .SelectMany(i => i.Items.OfType<TreeViewItem>()).Select(i => ((MainWindow.TableNode)i.Tag!).Table.Table).ToList();

    private static List<string> Menu(ContextMenu menu) => menu.Items.OfType<MenuItem>().Select(m => (string)m.Header!).ToList();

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
}
