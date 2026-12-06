using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Microsoft.Data.Sqlite;
using RowPeek;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var setup = db.CreateCommand();
        setup.CommandText = """
            CREATE TABLE stock(site INTEGER,sku INTEGER,title TEXT,PRIMARY KEY(site,sku));
            INSERT INTO stock VALUES(1,1,'Alpha'),(2,1,'Bravo'),(3,2,'Charlie');
            CREATE TABLE audit(message TEXT);
            INSERT INTO audit VALUES('Entry');
            ATTACH DATABASE ':memory:' AS aux;
            CREATE TABLE aux.notes(id INTEGER PRIMARY KEY, body TEXT DEFAULT 'draft');
            INSERT INTO aux.notes(body) VALUES('first');
            """;
        setup.ExecuteNonQuery();
        var profile = new Profile(Guid.NewGuid(), "Fixture", Engine.SQLite, "", 0, "", ":memory:", false);
        var window = new MainWindow();
        window.Show();
        var host = window.FindControl<ContentControl>("documents")!;
        window.FindControl<TextBlock>("hint")!.IsVisible = false;
        Exception? failure = null;
        Func<Func<CancellationToken, Task>, Task> work = async job =>
        {
            try { await job(CancellationToken.None); } catch (Exception e) { failure = e; }
        };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        void Assert(bool value, string message) { if (!value) throw new Exception("FAIL · " + message + (failure == null ? "" : " · " + failure.Message)); }
        void Click(Button b)
        {
            Assert(b.IsEffectivelyEnabled, "Button is disabled: " + ToolTip.GetTip(b));
            b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout();
        }
        string Stored(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar() switch { null => "<none>", DBNull => "<NULL>", var v => Convert.ToString(v)! };
        }

        // Theme dictionaries must define the same keys, so a new theme cannot miss a colour.
        var palette = Application.Current!.Resources.MergedDictionaries.OfType<ResourceDictionary>().Single();
        var dark = ((ResourceDictionary)palette.ThemeDictionaries[ThemeVariant.Dark]).Keys.Cast<object>().Select(k => k.ToString()).ToHashSet();
        var light = ((ResourceDictionary)palette.ThemeDictionaries[ThemeVariant.Light]).Keys.Cast<object>().Select(k => k.ToString()).ToHashSet();
        Assert(dark.SetEquals(light) && dark.Contains("TextControlBackground"), "Theme dictionaries share all keys");

        // SQLite: attached schemas are listed and their keys found.
        var tables = profile.Tables(db, default).GetAwaiter().GetResult();
        Assert(tables.Contains(new TableName("main", "stock")) && tables.Contains(new TableName("aux", "notes")), "SQLite schemas listed");

        // Filter parser: whitelisted functions pass, anything else is rejected.
        using (var probe = db.CreateCommand())
        {
            Assert(TableSql.Predicate(probe, profile, "lower(title) = 'beta'", ["title"]) == "LOWER( \"title\" ) = @v0", "Function in filter");
            bool rejected = false;
            try { TableSql.Predicate(probe, profile, "load_extension('x')", ["title"]); } catch (FormatException) { rejected = true; }
            Assert(rejected, "Unknown function rejected");
        }

        var page = new DataPage(profile, db, new TableName("main", "stock"), work);
        host.Content = page;
        page.Load(0, CancellationToken.None).GetAwaiter().GetResult();
        Layout();
        var grid = page.GetVisualDescendants().OfType<DataGrid>().Single();
        List<TableRow> Rows() => grid.ItemsSource.Cast<TableRow>().ToList();
        void Apply() { page.ApplyFilters().GetAwaiter().GetResult(); Layout(); }
        Button Header(int column, string tool) => ((Grid)grid.Columns[column].Header!).Children.OfType<Button>().Single(b => Equals(b.Tag, tool));

        page.where.Text = "sku = 1 AND title LIKE '%a%'";
        page.orderBy.Text = "site DESC";
        Apply();
        Assert((long)Rows()[0][0].Original == 2, "ORDER BY DESC");
        page.orderBy.Text = "site ASC";
        Apply();
        Assert((long)Rows()[0][0].Original == 1 && Rows().Count == 2, "ORDER BY ASC + server filter");
        page.orderBy.Text = "bad ???";
        Apply();
        Assert(failure != null && Rows().Count == 2, "Invalid ORDER BY preserves page");
        failure = null;
        page.orderBy.Text = "";
        Apply();
        Click(Header(0, "sort"));
        Click(Header(0, "sort"));
        Assert((long)Rows()[0][0].Original == 2, "Descending header sort");
        Click(Header(0, "sort"));
        Assert(page.orderBy.Text == "", "Third header click clears sort");

        // Inline edit, revert, submit.
        Click(Header(0, "sort")); Click(Header(0, "sort"));
        grid.SelectedItem = Rows()[0]; grid.CurrentColumn = grid.Columns[2]; grid.Focus();
        Assert(grid.BeginEdit(), "Begin cell edit");
        Layout();
        var editor = grid.GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible && t.Classes.Contains("cellEditor"));
        editor.Text = "BETA";
        grid.CommitEdit(); Layout();
        Assert(page.HasChanges && Stored("SELECT title FROM stock WHERE site=2") == "Bravo", "Inline edit is staged");
        Click(page.undo);
        Assert(!page.HasChanges && Rows()[0][2].Text == "Bravo", "Revert");
        Rows()[0][2].Set("Beta");
        Click(page.save);
        Assert(failure == null && Stored("SELECT title FROM stock WHERE site=2") == "Beta" && Stored("SELECT title FROM stock WHERE site=1") == "Alpha", "Submit targets composite key");

        // Conflict rolls back every staged change.
        Rows()[0][2].Set("Two");
        Rows()[1][2].Set("One");
        setup.CommandText = "UPDATE stock SET title='External' WHERE site=1";
        setup.ExecuteNonQuery(); Click(page.save);
        Assert(failure != null && Stored("SELECT title FROM stock WHERE site=2") == "Beta" && page.HasChanges, "Atomic conflict rollback");
        failure = null; Click(page.undo);

        // NULL versus empty string.
        page.where.Text = "site = 2"; Apply();
        Rows()[0][2].Set(null); Click(page.save); Assert(Stored("SELECT title FROM stock WHERE site=2") == "<NULL>", "SQL NULL");
        Rows()[0][2].Set(""); Click(page.save); Assert(Stored("SELECT title FROM stock WHERE site=2") == "", "Empty string");
        page.where.Text = "site = "; Apply(); Assert(failure != null && Rows().Count == 1, "Invalid predicate preserves page");
        failure = null;

        // Insert, revert of a new row, delete.
        page.where.Text = ""; Apply();
        Click(page.addRow);
        Assert(Rows().Count == 4 && Rows()[3].Inserted && Rows()[3][2].Display == "<default>", "New row staged");
        Click(page.undo);
        Assert(Rows().Count == 3 && !page.HasChanges, "Revert drops new row");
        Click(page.addRow);
        Rows()[3][0].Set("4"); Rows()[3][1].Set("9"); Rows()[3][2].Set("Delta");
        Click(page.save);
        Assert(failure == null && Stored("SELECT title FROM stock WHERE site=4 AND sku=9") == "Delta", "Insert row");
        grid.SelectedItem = Rows().Single(r => (long)r[0].Original == 4);
        Click(page.removeRow);
        Assert(Rows().Single(r => (long)r[0].Original == 4).Deleted && Stored("SELECT count(*) FROM stock") == "4", "Delete is staged");
        Click(page.save);
        Assert(failure == null && Stored("SELECT count(*) FROM stock") == "3", "Delete row");

        // Density reapplies after the page was detached (tab switch) and attached again.
        string density = UiSettings.Density;
        host.Content = null; Layout(); host.Content = page; Layout();
        UiSettings.SaveDensity(density == "compact" ? "comfortable" : "compact");
        double changed = grid.RowHeight;
        UiSettings.SaveDensity(density);
        Assert(changed == (density == "compact" ? 28 : 24), "Density after reattach");

        // Read-only table and attached schema table.
        var readOnly = new DataPage(profile, db, new TableName("main", "audit"), work);
        host.Content = readOnly; readOnly.Load(0, default).GetAwaiter().GetResult(); Layout();
        Assert(readOnly.GetVisualDescendants().OfType<DataGrid>().Single().IsReadOnly && !readOnly.addRow.IsEnabled, "No primary key");
        var notes = new DataPage(profile, db, new TableName("aux", "notes"), work);
        host.Content = notes; notes.Load(0, default).GetAwaiter().GetResult(); Layout();
        Assert(!notes.GetVisualDescendants().OfType<DataGrid>().Single().IsReadOnly, "Attached schema key");
        Click(notes.addRow); Click(notes.save);
        Assert(failure == null && Stored("SELECT body FROM aux.notes WHERE id=2") == "draft", "Insert with defaults");

        // SQL console: last result set with columns is shown.
        var consolePage = new ConsolePage(profile, db, null, work);
        host.Content = consolePage; Layout();
        consolePage.GetVisualDescendants().OfType<TextEditor>().Single().Text = "SELECT 1 AS a; SELECT 'x' AS b, NULL AS c;";
        Click(consolePage.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        var results = consolePage.GetVisualDescendants().OfType<DataGrid>().Single();
        Assert(failure == null && results.Columns.Count == 2 && ((TextBlock)results.Columns[0].Header!).Text == "b", "Multiple result sets");

        if (args.Contains("--engines")) EngineCheck.RunAll(host, Layout);

        window.Close();
        Console.WriteLine("PASS · themes, SQLite schemas, filter functions, WHERE/ORDER BY, header sort, edit/revert/submit, composite key, conflict rollback, NULL/empty, insert/delete rows, density reattach, read-only, SQL result sets");
    }
}
