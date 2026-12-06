using System.Data.Common;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;

/// Runs the table-editor scenario against live MySQL and PostgreSQL servers.
/// Uses a throw-away database (MySQL) / schema (PostgreSQL) named rowpeek_check and drops it afterwards.
/// Connection: ROWPEEK_MYSQL_HOST/PORT/USER/PASSWORD and ROWPEEK_PG_HOST/PORT/USER/PASSWORD/DATABASE
/// (defaults: 127.0.0.1, root / postgres, empty password).
internal static class EngineCheck
{
    private const string Scratch = "rowpeek_check";

    private static int pending;

    /// Network drivers resume awaits on the UI thread, so tests pump the dispatcher instead of blocking it.
    private static void Wait(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Database operation did not finish within 60 s");
            Dispatcher.UIThread.RunJobs(); Thread.Sleep(2);
        }
        task.GetAwaiter().GetResult();
    }

    private static T Wait<T>(Task<T> task) { Wait((Task)task); return task.Result; }

    /// Waits until every operation started by a button click has finished.
    private static void Settle()
    {
        Dispatcher.UIThread.RunJobs();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (pending > 0)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("UI operation did not finish within 60 s");
            Dispatcher.UIThread.RunJobs(); Thread.Sleep(2);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    public static void RunAll(ContentControl host, Action layout)
    {
        var mysql = new Profile(Guid.NewGuid(), "mysql-check", Engine.MySQL, Env("ROWPEEK_MYSQL_HOST", "127.0.0.1"),
            int.Parse(Env("ROWPEEK_MYSQL_PORT", "3306")), Env("ROWPEEK_MYSQL_USER", "root"), "", false)
        { Password = Env("ROWPEEK_MYSQL_PASSWORD", "") };
        var pg = new Profile(Guid.NewGuid(), "pg-check", Engine.PostgreSQL, Env("ROWPEEK_PG_HOST", "127.0.0.1"),
            int.Parse(Env("ROWPEEK_PG_PORT", "5432")), Env("ROWPEEK_PG_USER", "postgres"), Env("ROWPEEK_PG_DATABASE", "postgres"), false)
        { Password = Env("ROWPEEK_PG_PASSWORD", "") };
        Run(mysql, host, layout);
        Run(pg, host, layout);
    }

    private static void Exec(DbConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Scalar(DbConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() switch
        {
            null => "<none>", DBNull => "<NULL>", bool b => b ? "1" : "0", DateTime d => d.ToString("yyyy-MM-dd"),
            MySqlConnector.MySqlDateTime m => m.IsValidDateTime ? m.GetDateTime().ToString("yyyy-MM-dd") : "0000-00-00",
            var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!
        };
    }

    /// MyISAM: no transactions, so conflicts must be caught before the first write; zero dates must load.
    private static void CheckNonTransactional(Profile profile, DbConnection db, DbConnection setupDb, ContentControl host, Action layout,
        Func<Func<CancellationToken, Task>, Task> work, Func<Exception?> failure, Action reset, Action<bool, string> assert, Action<Button> click)
    {
        string t = $"`{Scratch}`.`legacy`";
        Exec(setupDb, $"CREATE TABLE {t}(id INT PRIMARY KEY, title VARCHAR(20), d DATE NULL) ENGINE=MyISAM");
        Exec(setupDb, "SET SESSION sql_mode = ''");
        Exec(setupDb, $"INSERT INTO {t} VALUES(1,'a','0000-00-00'),(2,'b','2020-01-01')");
        var page = new DataPage(profile, db, new TableName(Scratch, "legacy"), work);
        host.Content = page;
        Wait(page.Load(0, default));
        layout();
        var grid = page.GetVisualDescendants().OfType<DataGrid>().Single();
        var rows = grid.ItemsSource.Cast<TableRow>().ToList();
        assert(failure() == null && rows[0][2].Display == "0000-00-00", "MyISAM zero date loads");
        var state = page.GetVisualDescendants().OfType<TextBlock>().First(b => ToolTip.GetTip(b) is string);
        assert(state.Text == Lang.T("No transactions · changes cannot be rolled back"), "Non-transactional warning");
        rows[0][1].Set("A1");
        rows[1][1].Set("B1");
        Exec(setupDb, $"UPDATE {t} SET title='external' WHERE id=2");
        click(page.save);
        assert(failure() != null && Scalar(setupDb, $"SELECT title FROM {t} WHERE id=1") == "a", "MyISAM conflict caught before any write");
        reset();
        click(page.undo); click(page.refresh);
        rows = grid.ItemsSource.Cast<TableRow>().ToList();
        rows[0][1].Set("A2");
        click(page.save);
        assert(failure() == null && Scalar(setupDb, $"SELECT title FROM {t} WHERE id=1") == "A2", "MyISAM update");
    }

    private static void Run(Profile admin, ContentControl host, Action layout)
    {
        bool my = admin.Engine == Engine.MySQL;
        string q(string id) => admin.Quote(id);
        using var setupDb = admin.CreateConnection();
        setupDb.Open();
        if (my)
        {
            Exec(setupDb, $"DROP DATABASE IF EXISTS {Scratch}");
            Exec(setupDb, $"CREATE DATABASE {Scratch}");
        }
        else
        {
            Exec(setupDb, $"DROP SCHEMA IF EXISTS {Scratch} CASCADE");
            Exec(setupDb, $"CREATE SCHEMA {Scratch}");
        }
        var profile = my ? admin with { Database = Scratch.ToUpperInvariant() } : admin; // MySQL: database name case differs on purpose
        profile.Password = admin.Password;
        string t = $"{q(Scratch)}.{q("stock")}";
        string boolType = my ? "TINYINT(1)" : "BOOLEAN";
        Exec(setupDb, $"""
            CREATE TABLE {t}(site INT NOT NULL, sku INT NOT NULL, title VARCHAR(40) NULL, active {boolType} NOT NULL DEFAULT {(my ? "1" : "TRUE")},
              note VARCHAR(20) NOT NULL DEFAULT 'n/a', created DATE NULL, {q("first name")} VARCHAR(20) NULL, PRIMARY KEY(site, sku))
            """);
        Exec(setupDb, $"INSERT INTO {t}(site,sku,title,active,created,{q("first name")}) VALUES(1,1,'Alpha',{(my ? "1" : "TRUE")},'2020-01-05','Zed'),"
            + $"(2,1,'Bravo',{(my ? "0" : "FALSE")},'2021-02-06','Amy'),(3,2,'Charlie',{(my ? "1" : "TRUE")},'2022-03-07','Bob')");

        Exception? failure = null;
        Func<Func<CancellationToken, Task>, Task> work = async job =>
        {
            pending++;
            try { await job(CancellationToken.None); } catch (Exception e) { failure = e; }
            finally { pending--; }
        };
        string name = profile.Engine.ToString();
        void Assert(bool value, string message)
        {
            if (!value) throw new Exception($"FAIL · {name} · {message}" + (failure == null ? "" : " · " + failure.Message));
        }
        void Click(Button b) { Assert(b.IsEffectivelyEnabled, "Button disabled: " + ToolTip.GetTip(b)); b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Settle(); layout(); }

        using var db = profile.CreateConnection();
        db.Open();
        var tables = Wait(profile.Tables(db, default));
        Assert(tables.Contains(new TableName(Scratch, "stock")), "Explorer lists table (MySQL database name case-insensitive)");

        var page = new DataPage(profile, db, new TableName(Scratch, "stock"), work);
        host.Content = page;
        Wait(page.Load(0, default));
        layout();
        var grid = page.GetVisualDescendants().OfType<DataGrid>().Single();
        List<TableRow> Rows() => grid.ItemsSource.Cast<TableRow>().ToList();
        void Apply() { Wait(page.ApplyFilters()); layout(); }
        TableRow Site(int site) => Rows().Single(r => Convert.ToInt32(r[0].Original) == site);
        int Col(string c) => Enumerable.Range(0, grid.Columns.Count).Single(i => ((TextBlock)((Grid)grid.Columns[i].Header!).Children[1]).Text == c);

        Assert(Rows().Count == 3 && !grid.IsReadOnly, "Composite key detected");
        Assert(Site(1)[Col("created")].Display == "2020-01-05", "DATE shown without time");
        Assert(Site(1)[Col("active")].Display is "true" or "1", "Boolean shown");

        page.where.Text = "lower(title) = 'bravo' AND created < now() AND active = FALSE";
        Apply();
        Assert(failure == null && Rows().Count == 1 && Convert.ToInt32(Rows()[0][0].Original) == 2, "Functions and boolean literal in WHERE");
        page.where.Text = "substring(title, 1, 2) = 'Ch' OR trim(title) = 'Alpha'"; Apply();
        Assert(failure == null && Rows().Count == 2, "SUBSTRING/TRIM in WHERE");
        page.where.Text = ""; page.orderBy.Text = "\"first name\" DESC"; Apply();
        Assert(failure == null && Rows()[0][Col("first name")].Text == "Zed", "ORDER BY quoted column with a space");
        Click(page.refresh);
        Assert(failure == null && page.orderBy.Text == "\"first name\" DESC", "Refresh keeps sort on spaced column");
        page.orderBy.Text = ""; Apply();

        // Updates: text, NULL, empty string, boolean, date.
        Site(2)[Col("title")].Set("Beta");
        Site(2)[Col("active")].Set("true");
        Site(2)[Col("created")].Set("2024-12-31");
        Site(3)[Col("title")].Set(null);
        Site(1)[Col("title")].Set("");
        Click(page.save);
        Assert(failure == null, "Submit updates");
        Assert(Scalar(setupDb, $"SELECT title FROM {t} WHERE site=2") == "Beta", "Text update");
        Assert(Scalar(setupDb, $"SELECT active FROM {t} WHERE site=2") == "1", "Boolean update");
        Assert(Scalar(setupDb, $"SELECT created FROM {t} WHERE site=2") == "2024-12-31", "Date update");
        Assert(Scalar(setupDb, $"SELECT title FROM {t} WHERE site=3") == "<NULL>", "NULL update");
        Assert(Scalar(setupDb, $"SELECT title FROM {t} WHERE site=1") == "", "Empty string update");

        // Conflict rolls back the whole transaction.
        Site(1)[Col("title")].Set("One");
        Site(2)[Col("title")].Set("Two");
        Exec(setupDb, $"UPDATE {t} SET title='External' WHERE site=2");
        Click(page.save);
        Assert(failure != null && Scalar(setupDb, $"SELECT title FROM {t} WHERE site=1") == "" && page.HasChanges, "Atomic conflict rollback");
        failure = null; Click(page.undo); Click(page.refresh);

        // Insert keeps column defaults; Escape-style reset returns a cell to <default>.
        Click(page.addRow);
        var added = Rows()[^1];
        added[Col("note")].Set("typed");
        added[Col("note")].ResetToDefault();
        Assert(added[Col("note")].Display == "<default>" && !added[Col("note")].Assigned, "Reset to default");
        added[0].Set("9"); added[1].Set("9"); added[Col("title")].Set("Nine");
        Click(page.save);
        Assert(failure == null && Scalar(setupDb, $"SELECT note FROM {t} WHERE site=9") == "n/a"
            && Scalar(setupDb, $"SELECT active FROM {t} WHERE site=9") == "1", "Insert uses defaults");

        // Delete.
        grid.SelectedItem = Site(9);
        Click(page.removeRow);
        Click(page.save);
        Assert(failure == null && Scalar(setupDb, $"SELECT count(*) FROM {t}") == "3", "Delete row");

        // SQL console: multiple result sets, then a statement without columns clears the grid.
        var console = new ConsolePage(profile, db, null, work);
        host.Content = console; layout();
        var editor = console.GetVisualDescendants().OfType<TextEditor>().Single();
        var run = console.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run"));
        var results = console.GetVisualDescendants().OfType<DataGrid>().Single();
        editor.Text = $"SELECT 1 AS a; SELECT title AS b FROM {t} ORDER BY site;";
        Click(run);
        Assert(failure == null && results.Columns.Count == 1 && ((TextBlock)results.Columns[0].Header!).Text == "b", "Multiple result sets");
        editor.Text = $"UPDATE {t} SET note = 'x' WHERE site = 1";
        Click(run);
        Assert(failure == null && results.Columns.Count == 0, "Non-query clears results");

        if (my) CheckNonTransactional(profile, db, setupDb, host, layout, work, () => failure, () => failure = null, Assert, Click);

        host.Content = null;
        if (my) Exec(setupDb, $"DROP DATABASE {Scratch}");
        else Exec(setupDb, $"DROP SCHEMA {Scratch} CASCADE");
        Console.WriteLine($"         server: {Scalar(setupDb, "SELECT version()")}");
        Console.WriteLine($"PASS · {name} · keys, DATE/bool, WHERE functions, spaced ORDER BY, refresh, updates, NULL/empty, conflict rollback, insert defaults, delete, SQL result sets");
    }
}
