using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class QueryHistoryTests
{
    internal static QueryHistory Fresh(int limit = 5000) =>
        new(Path.Combine(Path.GetTempPath(), "rowpeek-history-" + Guid.NewGuid().ToString("N"), "query-history.jsonl"), limit);

    internal static QueryRecord Record(string sql, Guid? connection = null, string name = "fixture", string? database = null,
        QueryOutcome outcome = QueryOutcome.Succeeded, DateTimeOffset? at = null, string? error = null) =>
        new(at ?? DateTimeOffset.Now, connection ?? Guid.Empty, name, database, sql, 12, 3, outcome, error);

    [Fact]
    public void A_blocked_trim_never_appends_the_same_run_twice()
    {
        var history = Fresh(limit: 1);
        history.Add(Record("first"));
        using (File.Open(history.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            history.Add(Record("second"));
        Assert.Single(File.ReadLines(history.Path), line => line.Contains("\"Sql\":\"second\""));
    }

    [Fact]
    public void Runs_are_kept_in_order_and_survive_a_restart()
    {
        var history = Fresh();
        history.Add(Record("SELECT 1"));
        history.Add(Record("SELECT 2", outcome: QueryOutcome.Failed, error: "no such table"));
        var again = new QueryHistory(history.Path);
        var all = again.Load();
        Assert.Equal(["SELECT 1", "SELECT 2"], all.Select(r => r.Sql));
        Assert.Equal(QueryOutcome.Failed, all[1].Outcome);
        Assert.Equal("no such table", all[1].Error);
    }

    [Fact]
    public void Blank_and_huge_SQL_is_not_kept_and_long_errors_are_cut()
    {
        var history = Fresh();
        history.Add(Record("   "));
        history.Add(Record(new string('x', QueryHistory.MaxSql + 1)));
        history.Add(Record("SELECT 1", error: new string('e', 2000)));
        var only = Assert.Single(history.Load());
        Assert.Equal(501, only.Error!.Length);
    }

    [Fact]
    public void Only_the_newest_runs_are_kept()
    {
        var history = Fresh(limit: 10);
        for (int i = 1; i <= 25; i++) history.Add(Record("SELECT " + i));
        var all = history.Load();
        Assert.Equal(10, all.Count);
        Assert.Equal("SELECT 25", all[^1].Sql);
        Assert.True(File.ReadAllLines(history.Path).Length <= 11);
    }

    [Fact]
    public void A_damaged_line_does_not_lose_the_rest()
    {
        var history = Fresh();
        history.Add(Record("SELECT 1"));
        File.AppendAllText(history.Path, "{\"At\":\"2026-12-08T10:00:00+02:00\",\"Sql\":\"SELE\n\nnot json\n");
        history.Add(Record("SELECT 2"));
        Assert.Equal(["SELECT 1", "SELECT 2"], history.Load().Select(r => r.Sql));
    }

    [Fact]
    public void Clear_empties_the_history()
    {
        var history = Fresh();
        history.Add(Record("SELECT 1"));
        history.Clear();
        Assert.Empty(history.Load());
        history.Add(Record("SELECT 2"));
        Assert.Single(history.Load());
    }

    private static (ConsolePage Page, TextEditor Editor, Button Run) Console(Ui ui, Profile profile, System.Data.Common.DbConnection db,
        QueryHistory history, IReadOnlyList<string>? schemas = null, string? schema = null)
    {
        var page = new ConsolePage(profile, db, null, ui.Work, new OperationLog(), schemas: schemas, schema: schema, history: history);
        ui.Window.Content = page;
        ui.Window.UpdateLayout();
        return (page, page.GetVisualDescendants().OfType<TextEditor>().First(),
            page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
    }

    [AvaloniaFact]
    public async Task The_console_records_every_run_with_its_outcome()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var history = Fresh();
        var (_, editor, run) = Console(ui, f.Profile, f.Db, history);
        await ui.Idle();
        editor.Text = "SELECT * FROM stock";
        await ui.Click(run);
        editor.Text = "UPDATE stock SET title = 'x' WHERE site < 3";
        await ui.Click(run);
        ui.Failure = null;
        editor.Text = "SELECT * FROM missing_table";
        await ui.Click(run);
        Assert.NotNull(ui.Failure);
        editor.Text = "SELECT 1;\nSELECT 2;";
        editor.Select(0, "SELECT 1;".Length);
        await ui.Click(run);

        var all = history.Load();
        Assert.Equal(["SELECT * FROM stock", "UPDATE stock SET title = 'x' WHERE site < 3", "SELECT * FROM missing_table", "SELECT 1;"],
            all.Select(r => r.Sql));
        Assert.All(all, r => Assert.Equal(f.Profile.Id, r.ConnectionId));
        Assert.Equal(3, all[0].Rows);
        Assert.Equal(2, all[1].Rows);
        Assert.Equal(QueryOutcome.Failed, all[2].Outcome);
        Assert.Contains("missing_table", all[2].Error);
    }

    [AvaloniaFact]
    public async Task A_connection_marked_no_history_leaves_no_trace()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var history = Fresh();
        var (_, editor, run) = Console(ui, f.Profile with { NoHistory = true }, f.Db, history);
        await ui.Idle();
        editor.Text = "SELECT * FROM stock";
        await ui.Click(run);
        Assert.Null(ui.Failure);
        Assert.Empty(history.Load());

        var dialog = new ProfileDialog(f.Profile with { NoHistory = true });
        Assert.True(dialog.noHistory.IsChecked);
        Assert.False(new ProfileDialog(null).noHistory.IsChecked);
    }

    [AvaloniaFact]
    public async Task A_refused_run_is_recorded_as_failed()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var history = Fresh();
        var (_, editor, run) = Console(ui, f.Profile with { ReadOnlySchemas = ["aux"] }, f.Db, history);
        await ui.Idle();
        editor.Text = "DELETE FROM aux.notes";
        await ui.Click(run);
        var r = Assert.Single(history.Load());
        Assert.Equal(QueryOutcome.Failed, r.Outcome);
        Assert.Contains("aux", r.Error);
    }

    [AvaloniaFact]
    public void The_window_starts_on_the_console_connection_newest_first()
    {
        var history = Fresh();
        var mine = new Profile(Guid.NewGuid(), "mine", Engine.SQLite, "", 0, "", ":memory:", false);
        var other = Guid.NewGuid();
        history.Add(Record("SELECT 'old'", mine.Id, "mine"));
        history.Add(Record("SELECT 'theirs'", other, "theirs"));
        history.Add(Record("SELECT 'new'", mine.Id, "mine"));
        var window = new HistoryWindow(history, mine);
        Assert.Equal(["SELECT 'new'", "SELECT 'old'"], window.Shown.Select(r => r.Sql));
        Assert.Equal("SELECT 'new'", window.preview.Text);
        Assert.Equal(Lang.T("{0:N0} queries", 2), window.count.Text);

        window.connection.SelectedIndex = 0; // all connections
        Assert.Equal(3, window.Shown.Count);
        Assert.Equal([Lang.T("All connections"), "mine", "theirs"],
            window.connection.Items.Cast<HistoryWindow.Scope>().Select(s => s.Name));
    }

    [AvaloniaFact]
    public void Search_needs_every_word_and_shows_why_nothing_is_listed()
    {
        var history = Fresh();
        history.Add(Record("SELECT name FROM users WHERE id = 1"));
        history.Add(Record("DELETE FROM users"));
        history.Add(Record("SELECT * FROM orders", outcome: QueryOutcome.Failed, error: "boom"));
        var window = new HistoryWindow(history, null);
        window.search.Text = "users select";
        Assert.Equal(["SELECT name FROM users WHERE id = 1"], window.Shown.Select(r => r.Sql));
        window.search.Text = "ORDERS";
        Assert.Equal("boom", window.error.Text);
        Assert.True(window.error.IsVisible);
        window.search.Text = "nothing like it";
        Assert.Empty(window.Shown);
        Assert.True(window.empty.IsVisible);
        Assert.Equal(Lang.T("No queries match the search."), window.empty.Text);
        Assert.False(window.run.IsEnabled);

        var none = new HistoryWindow(Fresh(), null);
        Assert.True(none.empty.IsVisible);
        Assert.Equal(Lang.T("No queries yet. SQL you run in a console appears here."), none.empty.Text);
        Assert.False(none.clear.IsEnabled);
    }

    [AvaloniaFact]
    public async Task A_run_from_history_is_added_to_the_console_selected_and_runs_alone()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var history = Fresh();
        var (page, editor, _) = Console(ui, f.Profile, f.Db, history);
        await ui.Idle();
        Assert.Equal(ConsolePage.StarterSql, editor.Text);

        // The starter text is replaced; anything the user wrote stays, and the query is added after a blank line.
        await page.UseHistory(new HistoryChoice(Record("SELECT 1 AS a"), false));
        Assert.Equal("SELECT 1 AS a", editor.Text);
        editor.Text = "UPDATE stock SET title = 'keep me'";
        await page.UseHistory(new HistoryChoice(Record("  SELECT title FROM stock WHERE site = 2  "), true));
        await ui.Idle();
        Assert.Equal("UPDATE stock SET title = 'keep me'\n\nSELECT title FROM stock WHERE site = 2", editor.Text);
        Assert.Equal("SELECT title FROM stock WHERE site = 2", editor.SelectedText);
        Assert.Null(ui.Failure);
        Assert.Equal("Bravo", f.Scalar("SELECT title FROM stock WHERE site = 2")); // the UPDATE did not run
        Assert.Equal("SELECT title FROM stock WHERE site = 2", history.Load()[^1].Sql);
    }

    [AvaloniaFact]
    public async Task A_run_from_history_picks_its_database_again_on_the_same_connection()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var p = new Profile(Guid.NewGuid(), "m", Engine.MySQL, "h", 3306, "u", "", false);
        var (page, _, _) = Console(ui, p, f.Db, Fresh(), ["dev", "prod"], "dev");
        await ui.Idle();
        await page.UseHistory(new HistoryChoice(Record("SELECT 1", p.Id, "m", "prod"), false));
        Assert.Equal("prod", page.Database);
        await page.UseHistory(new HistoryChoice(Record("SELECT 1", Guid.NewGuid(), "other", "dev"), false));
        Assert.Equal("prod", page.Database); // another connection's database is only a name here
        await page.UseHistory(new HistoryChoice(Record("SELECT 1", p.Id, "m", "gone"), false));
        Assert.Equal("prod", page.Database);
    }

    [AvaloniaFact]
    public async Task The_history_button_opens_the_window_and_Run_runs_the_choice()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var history = Fresh();
        history.Add(Record("SELECT COUNT(*) AS n FROM stock", f.Profile.Id));
        var (page, editor, _) = Console(ui, f.Profile, f.Db, history);
        await ui.Idle();
        var button = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("history"));
        await ui.Click(button);
        var window = Assert.IsType<HistoryWindow>(page.OpenHistory);
        Assert.True(window.IsVisible);
        window.list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = KeyModifiers.Control });
        await ui.Idle();
        await ui.Idle();
        Assert.Null(page.OpenHistory);
        Assert.Equal("SELECT COUNT(*) AS n FROM stock", editor.Text);
        Assert.Equal(2, history.Load().Count); // the run was recorded again
        Assert.Equal("3", page.Grid().GetVisualDescendants().OfType<TextBlock>().Last(t => t.Classes.Contains("cellText")).Text);
    }

    [AvaloniaFact]
    public async Task Clearing_asks_first_and_then_empties_the_list()
    {
        using var ui = new Ui();
        var history = Fresh();
        history.Add(Record("SELECT 1"));
        var window = new HistoryWindow(history, null);
        _ = window.ShowDialog<HistoryChoice?>(ui.Window);
        window.clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await ui.Idle();
        var confirm = ui.Window.OwnedWindows.OfType<Window>().SelectMany(w => w.OwnedWindows).Single();
        confirm.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("danger")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await ui.Idle();
        Assert.Empty(history.Load());
        Assert.Empty(window.Shown);
        Assert.False(window.clear.IsEnabled);
        window.Close();
    }
}
