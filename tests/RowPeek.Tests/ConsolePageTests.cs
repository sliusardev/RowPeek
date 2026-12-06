using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ConsolePageTests
{
    private static (ConsolePage Page, TextEditor Editor, Button Run, DataGrid Results) Open(Ui ui, Sqlite db)
    {
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work);
        ui.Window.Content = page;
        ui.Window.UpdateLayout();
        return (page, page.GetVisualDescendants().OfType<TextEditor>().Single(),
            page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")),
            page.GetVisualDescendants().OfType<DataGrid>().Single());
    }

    [AvaloniaFact]
    public async Task Shows_the_last_result_set_with_columns()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var (_, editor, run, results) = Open(ui, db);
        await ui.Idle();
        editor.Text = "SELECT 1 AS a; SELECT 'x' AS b, NULL AS c;";
        await ui.Click(run);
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
}
