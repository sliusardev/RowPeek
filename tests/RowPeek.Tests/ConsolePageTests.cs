using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ConsolePageTests
{
    [AvaloniaFact]
    public async Task Explain_uses_caret_then_selection()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var log = new OperationLog();
        var history = QueryHistoryTests.Fresh();
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work, log, history: history,
            text: "SELECT * FROM stock; SELECT * FROM stock WHERE site=1");
        ui.Window.Content = page;
        await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        var button = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("explain"));
        editor.CaretOffset = 4;
        await ui.Click(button);
        Assert.Contains("SCAN stock", page.Plan.Text);
        editor.Select(21, editor.Text.Length - 21);
        await ui.Click(button);
        Assert.Contains("SEARCH stock USING INDEX", page.Plan.Text);
        Assert.Empty(history.Load());
        Assert.All(log.Operations, op => Assert.Equal(Lang.T("Explain"), op.Title));
        Assert.False(((MenuItem)button.ContextMenu!.Items[1]!).IsEnabled);
        Assert.True(page.Plan.IsVisible);
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        Assert.True(page.Plan.IsVisible);
        Assert.Null(ui.Failure);
    }

    [AvaloniaFact]
    public async Task Saved_selection_inserts_and_opened_query_updates_in_place()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var store = new SavedQueries(SavedQueriesTests.FileName());
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work, text: "SELECT 1; SELECT 2", saved: store);
        ui.Window.Content = page;
        await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        await page.UseSaved(new(SavedQueriesTests.Sample(db.Profile.Id) with { Sql = " " }, true, false));
        Assert.Equal("SELECT 1; SELECT 2", editor.Text);
        Assert.Null(page.results.Shown);
        editor.Select(10, 8);
        void Save() => editor.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
            Key = Avalonia.Input.Key.S, KeyModifiers = Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift });
        Save();
        await ui.Idle();
        await ui.Click(Assert.Single(ui.Window.OwnedWindows.OfType<Window>()).GetVisualDescendants().OfType<Button>().Single(b => b.IsDefault));
        var q = Assert.Single(store.All());
        Assert.Equal("SELECT 2", q.Sql);
        await page.UseSaved(new(q, false, false));
        Assert.Equal(q.Sql, editor.SelectedText);
        page = new ConsolePage(db.Profile, db.Db, null, ui.Work, text: q.Sql, saved: store, source: q);
        ui.Window.Content = page;
        await ui.Idle();
        editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        editor.Text = "SELECT 3";
        Save();
        Assert.Equal("SELECT 3", Assert.Single(store.All()).Sql);
        // A selection never silently replaces the whole saved query: it asks first.
        editor.Text = "SELECT 3; SELECT 4";
        editor.Select(10, 8);
        Save();
        await ui.Idle();
        Assert.Equal("SELECT 3", Assert.Single(store.All()).Sql);
        Assert.Single(ui.Window.OwnedWindows.OfType<Window>()).Close();
    }

    [AvaloniaFact]
    public async Task Result_conflict_keeps_edits_and_writes_nothing()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work, text: "SELECT * FROM stock ORDER BY site");
        ui.Window.Content = page;
        await ui.Idle();
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        var result = Assert.IsType<DataPage>(page.ResultEditor);
        result.ConfirmChanges = (_, _) => Task.FromResult(true);
        result.Rows()[0][2].Set("A");
        result.Rows()[1][2].Set("B");
        db.Exec("UPDATE stock SET title='other' WHERE site=2");
        await result.Submit();
        Assert.IsType<InvalidOperationException>(ui.Failure);
        Assert.True(page.HasChanges);
        using var cmd = db.Db.CreateCommand();
        cmd.CommandText = "SELECT title FROM stock WHERE site=1";
        Assert.Equal("Alpha", cmd.ExecuteScalar());
    }

    [AvaloniaFact]
    public async Task Result_requires_unambiguous_writable_columns_and_complete_key()
    {
        using var db = new Sqlite();
        db.Exec("ATTACH ':memory:' AS other; CREATE TABLE other.t(id INTEGER PRIMARY KEY, v TEXT)");
        async Task<EditableSource?> Source(string sql, bool locked = false)
        {
            using var cmd = db.Db.CreateCommand();
            cmd.CommandText = sql;
            using var reader = await cmd.ExecuteReaderAsync();
            var set = await ResultGrid.Read(reader, default, metadata: true);
            await reader.DisposeAsync();
            return (await ResultSource.Find(db.Db, db.Profile with { ReadOnly = locked }, set, sql, default)).Source;
        }
        Assert.Equal("other", (await Source("SELECT * FROM other.t"))!.Table.Schema);
        Assert.NotNull(await Source("SELECT * FROM stock"));
        Assert.Null(await Source("SELECT * FROM stock", true));
        Assert.Null(await Source("SELECT sku,title FROM stock"));
        Assert.Null(await Source("SELECT site,sku,site+1 FROM stock"));
        Assert.Null(await Source("SELECT a.* FROM stock a JOIN stock b ON a.site=b.site"));
        Assert.Null(await Source("SELECT * FROM stock UNION SELECT * FROM stock"));
        Assert.Null(await Source("SELECT a.site,a.sku,b.title FROM stock a, stock b WHERE a.site=1 AND b.site=2"));
        Assert.Null(await Source("SELECT a.site,a.sku,b.title FROM (stock a, stock b)"));
        Assert.NotNull(await Source("SELECT site,sku,title FROM stock WHERE site IN (1,2) ORDER BY site,sku"));
    }

    [AvaloniaFact]
    public async Task Result_updates_base_column_and_reloads_original_query()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work, text: "SELECT site,sku,title AS n FROM stock WHERE title='Alpha'");
        ui.Window.Content = page;
        await ui.Idle();
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        var result = Assert.IsType<DataPage>(page.ResultEditor);
        result.Rows().Single()[2].Set("New");
        Assert.True(page.HasChanges);
        page.ConfirmDiscard = () => Task.FromResult(false);
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        Assert.True(page.HasChanges);
        result.ConfirmChanges = (_, _) => Task.FromResult(true);
        await result.Submit();
        Assert.Null(ui.Failure);
        Assert.Empty(page.results.Shown!.Rows);
        Assert.False(page.HasChanges);
    }

    [AvaloniaFact]
    public async Task A_frame_marks_the_statement_ctrl_enter_would_run()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        const string sql = "SELECT 1;\n\nSELECT site\nFROM stock;";
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work, text: sql);
        ui.Window.Content = page;
        await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        var frame = editor.TextArea.TextView.BackgroundRenderers.OfType<StatementFrame>().Single();
        editor.CaretOffset = sql.IndexOf("FROM", StringComparison.Ordinal);
        await ui.Idle();
        Assert.Equal(SqlCaret.StatementAt(sql, editor.CaretOffset, Engine.SQLite), frame.Range);
        Assert.Equal("SELECT site\nFROM stock;", frame.Range!.Value.Sql(sql));
        // Wherever the caret is, the frame shows exactly what Ctrl+Enter would run (a blank line belongs to the next statement).
        editor.CaretOffset = sql.IndexOf("\n\n", StringComparison.Ordinal) + 1;
        await ui.Idle();
        Assert.Equal(SqlCaret.StatementAt(sql, editor.CaretOffset, Engine.SQLite), frame.Range);
        editor.CaretOffset = 3;
        editor.Select(0, 6);
        await ui.Idle();
        Assert.Null(frame.Range);
        editor.Select(3, 0);
        editor.Document.Insert(0, "-- note\n");
        await ui.Idle();
        Assert.Equal("SELECT 1;", frame.Range!.Value.Sql(editor.Text));
    }

    [AvaloniaFact]
    public async Task Keyboard_runs_the_caret_statement_or_script_and_warns_before_logging()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var log = new OperationLog(); var history = QueryHistoryTests.Fresh();
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work, log, history: history);
        ui.Window.Content = page;
        await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        editor.Text = "UPDATE stock SET title='changed';\nSELECT 2 AS second;\n\n";
        async Task Press(bool all = false)
        {
            editor.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Enter, KeyModifiers = Avalonia.Input.KeyModifiers.Control |
                    (all ? Avalonia.Input.KeyModifiers.Shift : Avalonia.Input.KeyModifiers.None) });
            await ui.Idle();
        }
        editor.CaretOffset = editor.Text.Length;
        await Press();
        Assert.Empty(log.Operations); Assert.Empty(history.Load());
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Lang.T("Place the cursor on a statement or select the SQL to run."));
        int caret = editor.Text.IndexOf("second", StringComparison.Ordinal);
        editor.CaretOffset = caret;
        await Press();
        Assert.Equal("SELECT 2 AS second;", Assert.Single(history.Load()).Sql);
        Assert.Equal("SELECT 2 AS second;", Assert.Single(log.Operations).Entries().Single().Text);
        Assert.Equal(caret, editor.CaretOffset);
        Assert.Empty(editor.SelectedText);
        Assert.Equal("Alpha", db.Scalar("SELECT title FROM stock WHERE site=1"));
        editor.Select(editor.Text.IndexOf("SELECT", StringComparison.Ordinal), "SELECT 2 AS second;".Length);
        await Press(all: true);
        Assert.Equal("changed", db.Scalar("SELECT title FROM stock WHERE site=1"));
        Assert.Equal("SELECT 2 AS second;", editor.SelectedText);
    }

    [AvaloniaFact]
    public async Task Ctrl_Alt_L_formats_the_selection_or_everything_in_one_undo_step()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work);
        ui.Window.Content = page;
        await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        async Task Format()
        {
            editor.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.L, KeyModifiers = Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Alt });
            await ui.Idle();
        }
        const string original = "select a,b from t where a=1;\nselect 2 from t where b=2";
        editor.Text = original;
        editor.Select(original.IndexOf("select 2", StringComparison.Ordinal), "select 2 from t where b=2".Length);
        await Format();
        Assert.Equal("select a,b from t where a=1;\nSELECT 2\nFROM t\nWHERE b = 2", editor.Text);
        Assert.Equal(original.IndexOf("select 2", StringComparison.Ordinal), editor.CaretOffset);
        Assert.Equal(0, editor.SelectionLength);
        editor.Undo();
        Assert.Equal(original, editor.Text);
        editor.Select(0, 0);
        await Format();
        Assert.Equal("SELECT a, b\nFROM t\nWHERE a = 1;\n\nSELECT 2\nFROM t\nWHERE b = 2", editor.Text);
        Assert.Equal(0, editor.CaretOffset);
        editor.Undo();
        Assert.Equal(original, editor.Text);
        // a toolbar button and the context menu do the same
        editor.Text = "select 1 from t";
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("format")));
        Assert.Equal("SELECT 1\nFROM t", editor.Text);
        Assert.Contains(editor.ContextMenu!.Items.OfType<MenuItem>(), i => i.Header as string == Lang.T("Format SQL"));
    }

    [AvaloniaFact]
    public async Task Formatting_leaves_unreadable_text_alone_and_says_why()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work);
        ui.Window.Content = page;
        await ui.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        editor.Text = "select 'open from t";
        editor.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
            Key = Avalonia.Input.Key.L, KeyModifiers = Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Alt });
        await ui.Idle();
        Assert.Equal("select 'open from t", editor.Text);
        var warning = page.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == Lang.T("Could not format: unterminated string or comment."));
        Assert.True(ui.Window.TryFindResource("Text.Warning", ui.Window.ActualThemeVariant, out var amber));
        Assert.Equal(((Avalonia.Media.ISolidColorBrush)amber!).Color, ((Avalonia.Media.ISolidColorBrush)warning.Foreground!).Color);
    }

    [Theory]
    [InlineData("MySQL")]
    [InlineData("PostgreSQL")]
    public void Interactive_commands_can_run_until_stopped(string engine)
    {
        var profile = new Profile(Guid.NewGuid(), "db", Enum.Parse<Engine>(engine), "localhost", 1, "user", "db", false);
        using var db = profile.CreateConnection();
        using var command = db.CreateCommand();
        Assert.Equal(0, command.CommandTimeout);
    }

    private static (ConsolePage Page, TextEditor Editor, Button Run, DataGrid Results) Open(Ui ui, Sqlite db)
    {
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work);
        ui.Window.Content = page;
        ui.Window.UpdateLayout();
        return (page, page.GetVisualDescendants().OfType<TextEditor>().First(),
            page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")),
            page.GetVisualDescendants().OfType<DataGrid>().Single());
    }

    [AvaloniaFact]
    public async Task Shows_the_last_result_set_with_columns()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (page, editor, _, results) = Open(ui, db);
        await ui.Idle();
        editor.Text = "SELECT 1 AS a; SELECT 'x' AS b, NULL AS c;";
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll")));
        Assert.Null(ui.Failure);
        Assert.Equal(["b", "c"], results.Columns.Select(c => ((TextBlock)c.Header!).Text));
        Assert.Contains(results.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "<null>" && t.Classes.Contains("placeholder"));
    }

    [AvaloniaFact]
    public async Task Command_without_columns_clears_previous_results()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (_, editor, run, results) = Open(ui, db);
        editor.Text = "SELECT * FROM stock";
        await ui.Click(run);
        Assert.Equal(4, results.Columns.Count);
        editor.Text = "UPDATE stock SET title = 'x' WHERE site = 1";
        await ui.Click(run);
        Assert.Empty(results.Columns);
        Assert.Equal("x", db.Scalar("SELECT title FROM stock WHERE site=1"));
    }

    [AvaloniaFact]
    public async Task Executes_only_the_selected_text()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (_, editor, run, results) = Open(ui, db);
        editor.Text = "SELECT 1 AS first;\nSELECT 2 AS second;";
        editor.Select(0, "SELECT 1 AS first;".Length);
        await ui.Click(run);
        Assert.Equal("first", ((TextBlock)results.Columns.Single().Header!).Text);
    }

    [AvaloniaFact]
    public async Task Loads_identifiers_for_completion()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (page, _, _, _) = Open(ui, db);
        await ui.Idle();
        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Lang.T("SQL hints ready · Ctrl+Space"));
    }

    private static async Task<TextEditor> Typing(Ui ui, Sqlite db)
    {
        var (page, editor, _, _) = Open(ui, db);
        await page.InitialCompletions;
        await ui.Idle();
        editor.Text = "";
        editor.TextArea.Focus();
        return editor;
    }

    private static async Task Type(Ui ui, string text)
    {
        foreach (char c in text)
        {
            ui.Window.KeyTextInput(c.ToString());
            await ui.Idle();
        }
    }

    private static Task Press(Ui ui, Avalonia.Input.Key key, Avalonia.Input.RawInputModifiers modifiers = default)
    {
        ui.Window.KeyPress(key, modifiers, Avalonia.Input.PhysicalKey.None, null);
        return ui.Idle();
    }

    [AvaloniaFact]
    public async Task Typing_with_hints_open_keeps_exactly_what_was_typed()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var editor = await Typing(ui, db);
        const string sql = "select s.site, t.x from stock s join audit a on 1=1 where s.ti = 'z' ";
        await Type(ui, sql);
        Assert.Equal(sql, editor.Text);
    }

    [AvaloniaFact]
    public async Task Ctrl_space_completes_tables_and_columns_from_the_database()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var editor = await Typing(ui, db);
        await Type(ui, "SELECT * FROM sto");
        await Press(ui, Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.Control);
        await Press(ui, Avalonia.Input.Key.Enter);
        Assert.Equal("SELECT * FROM stock", editor.Text);
        await Type(ui, " WHERE fir");
        await Press(ui, Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.Control);
        await Press(ui, Avalonia.Input.Key.Enter);
        Assert.Equal("SELECT * FROM stock WHERE \"first name\"", editor.Text); // a name with a space is quoted
        await Type(ui, " = 1 AND au");
        await Press(ui, Avalonia.Input.Key.Tab);
        Assert.Equal("SELECT * FROM stock WHERE \"first name\" = 1 AND audit", editor.Text);
    }

    [AvaloniaFact]
    public async Task After_from_and_join_only_tables_are_hinted()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var editor = await Typing(ui, db);
        var page = (ConsolePage)ui.Window.Content!;
        await Type(ui, "SELECT ti");
        await Press(ui, Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.Control);
        Assert.Contains("title", page.OpenHints); // a column fits after SELECT
        await Press(ui, Avalonia.Input.Key.Escape);
        await Type(ui, "tle FROM st");
        await Press(ui, Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.Control);
        Assert.Contains("stock", page.OpenHints);
        Assert.DoesNotContain("title", page.OpenHints);
        Assert.DoesNotContain("SELECT", page.OpenHints);
        await Press(ui, Avalonia.Input.Key.Enter);
        await Type(ui, " s JOIN au");
        await Press(ui, Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.Control);
        Assert.Equal(["audit"], page.OpenHints.Where(h => h.StartsWith("a", StringComparison.OrdinalIgnoreCase)));
        await Press(ui, Avalonia.Input.Key.Enter);
        Assert.Equal("SELECT title FROM stock s JOIN audit", editor.Text);
    }

    [AvaloniaFact]
    public async Task Hints_learn_tables_created_in_the_console()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (page, editor, run, _) = Open(ui, db);
        await page.InitialCompletions;
        editor.Text = "CREATE TABLE zebra_crossing(stripe INTEGER)";
        await ui.Click(run);
        editor.Text = "";
        editor.TextArea.Focus();
        await Type(ui, "SELECT * FROM zebra_c");
        await Press(ui, Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.Control);
        await Press(ui, Avalonia.Input.Key.Enter);
        Assert.Equal("SELECT * FROM zebra_crossing", editor.Text);
    }

    private static async Task<(Ui Ui, OperationLog Log)> RunConsole(Sqlite f, string sql)
    {
        var ui = new Ui();
        var log = new OperationLog();
        var page = new ConsolePage(f.Profile, f.Db, null, ui.Work, log);
        ui.Window.Content = page;
        await ui.Idle();
        page.GetVisualDescendants().OfType<TextEditor>().First().Text = sql;
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        return (ui, log);
    }

    [AvaloniaFact]
    public async Task Console_run_is_logged_with_rows()
    {
        using var f = new Sqlite();
        var (ui, log) = await RunConsole(f, "UPDATE stock SET title = title");
        using var _ = ui;
        var op = Assert.Single(log.Operations);
        Assert.Equal(OperationState.Succeeded, op.State);
        var entry = Assert.Single(op.Entries());
        Assert.Equal("UPDATE stock SET title = title", entry.Text);
        Assert.Equal(3, entry.Rows);
    }

    [AvaloniaFact]
    public async Task Console_error_is_logged_red()
    {
        using var f = new Sqlite();
        var (ui, log) = await RunConsole(f, "SELECT * FROM nope");
        using var _ = ui;
        var op = Assert.Single(log.Operations);
        Assert.Equal(OperationState.Failed, op.State);
        Assert.Contains(op.Entries(), e => e.Kind == LogKind.Error && e.Text.Contains("nope"));
        Assert.NotNull(ui.Failure);
    }

    [Fact]
    public void Choosing_a_database_is_USE_in_MySQL_and_search_path_in_PostgreSQL()
    {
        var my = new Profile(Guid.NewGuid(), "m", Engine.MySQL, "h", 3306, "u", "", false);
        Assert.Equal("USE `fit360`", ConsolePage.UseStatement(my, "fit360"));
        var pg = my with { Engine = Engine.PostgreSQL };
        Assert.Equal("SET search_path TO \"sales\", public", ConsolePage.UseStatement(pg, "sales"));
        Assert.Equal("SET search_path TO public", ConsolePage.UseStatement(pg, "public"));
    }

    [AvaloniaFact]
    public void The_picker_starts_on_the_table_or_given_database_and_is_absent_for_SQLite()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var my = new Profile(Guid.NewGuid(), "m", Engine.MySQL, "h", 3306, "u", "", false);
        var fromTable = new ConsolePage(my, db.Db, new TableName("fit360", "users"), ui.Work, schemas: ["blog", "fit360"]);
        Assert.Equal("fit360", fromTable.Database);
        var given = new ConsolePage(my, db.Db, null, ui.Work, schemas: ["blog", "fit360"], schema: "blog");
        Assert.Equal("blog", given.Database);
        var none = new ConsolePage(my, db.Db, null, ui.Work, schemas: ["blog", "fit360"]);
        Assert.Null(none.Database); // nothing to go by: the placeholder asks to choose
        var only = new ConsolePage(my, db.Db, null, ui.Work, schemas: ["fit360"]);
        Assert.Equal("fit360", only.Database);
        var profileDefault = new ConsolePage(my with { Database = "blog" }, db.Db, null, ui.Work, schemas: ["blog", "fit360"]);
        Assert.Equal("blog", profileDefault.Database);
        var sqlite = new ConsolePage(db.Profile, db.Db, null, ui.Work, schemas: ["main"]);
        ui.Window.Content = sqlite;
        ui.Window.UpdateLayout();
        Assert.Null(sqlite.Database);
        Assert.DoesNotContain(sqlite.database, sqlite.GetVisualDescendants());
    }

    [AvaloniaFact]
    public async Task A_slow_SQLite_query_leaves_the_UI_free_and_stops()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        using var stop = new CancellationTokenSource();
        var jobs = new List<Task>();
        var page = new ConsolePage(db.Profile, db.Db, null, job => { var t = job(stop.Token); jobs.Add(t); return t; },
            text: "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT count(*) FROM c");
        ui.Window.Content = page;
        ui.Window.UpdateLayout();
        await Task.WhenAll(jobs); // completions
        page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var running = jobs[^1];
        Assert.False(running.IsCompleted); // the endless query runs off the UI thread
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
        // The connection is still usable after the interrupt.
        Assert.Equal("3", db.Scalar("SELECT count(*) FROM stock"));
    }
}
