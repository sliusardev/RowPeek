using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DataPageTests
{
    [AvaloniaFact]
    public async Task Saving_through_a_logged_operation_records_each_statement_and_the_result()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var op = new OperationLog().Start("save", "t");
        var page = new DataPage(db.Profile, db.Db, new TableName("main", "stock"), ui.Work, saveWork: job => ui.Work(t => job(op, t)))
            { ConfirmChanges = (_, _) => Task.FromResult(true) };
        ui.Window.Content = page;
        await page.Load(0, default);
        await ui.Idle();
        page.Rows()[0][2].Set("O'Brien");
        page.Rows()[1].Deleted = true;
        await page.Submit();
        await ui.Idle();
        Assert.Null(ui.Failure);
        var statements = op.Entries().Where(e => e.Kind == LogKind.Statement).Select(e => e.Text).ToArray();
        Assert.Equal(2, statements.Length);
        Assert.StartsWith("DELETE FROM \"main\".\"stock\"", statements[0]);
        Assert.StartsWith("UPDATE \"main\".\"stock\" SET \"title\" = 'O''Brien'", statements[1]);
        Assert.Equal(Lang.T("Changes applied: {0}", 2), op.Summary);
    }

    [AvaloniaFact]
    public async Task Preview_cancel_keeps_changes_and_copied_sql_matches_apply()
    {
        using var db = new Sqlite(); using var copy = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        page.Rows()[0][2].Set("O'Brien");
        page.Rows()[1].Deleted = true;
        await ui.Click(page.addRow);
        page.Rows().Single(r => r.Inserted)[0].Set("4");
        page.ConfirmChanges = (summary, preview) =>
        {
            Assert.Contains("main.stock", summary);
            string sql = preview.Full;
            Assert.True(sql.IndexOf("DELETE", StringComparison.Ordinal) < sql.IndexOf("UPDATE", StringComparison.Ordinal));
            Assert.True(sql.IndexOf("UPDATE", StringComparison.Ordinal) < sql.IndexOf("INSERT", StringComparison.Ordinal));
            Assert.Contains("'O''Brien'", sql);
            Assert.Contains("\"site\" = 1 AND \"sku\" = 1 AND \"title\" = 'Alpha'", sql);
            copy.Exec(sql);
            return Task.FromResult(false);
        };
        await page.Submit();
        Assert.True(page.HasChanges);
        Assert.Equal("Alpha", db.Scalar("SELECT title FROM stock WHERE site=1"));
        page.ConfirmChanges = (_, _) => Task.FromResult(true);
        await ui.Click(page.save);
        Assert.Null(ui.Failure);
        Assert.False(page.HasChanges);
        const string snapshot = "SELECT json_group_array(json_array(site,sku,title)) FROM (SELECT * FROM stock ORDER BY site)";
        Assert.Equal(copy.Scalar(snapshot), db.Scalar(snapshot));
    }

    [AvaloniaFact]
    public async Task Preview_off_saves_directly()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        bool previous = UiSettings.PreviewChanges;
        try
        {
            UiSettings.SavePreviewChanges(false);
            page.ConfirmChanges = (_, _) => throw new InvalidOperationException("Unexpected preview");
            page.Rows()[0][2].Set("Saved");
            await page.Submit();
            Assert.Equal("Saved", db.Scalar("SELECT title FROM stock WHERE site=1"));
        }
        finally { UiSettings.SavePreviewChanges(previous); }
    }

    private static long Key(TableRow row) => Convert.ToInt64(row[0].Original);

    [AvaloniaFact]
    public async Task Column_layout_survives_reopening_and_schema_changes()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        var grid = page.GetVisualDescendants().OfType<DataGrid>().First();
        grid.Columns[1].IsVisible = false;
        grid.Columns[2].DisplayIndex = 0;
        grid.Columns[2].Width = new DataGridLength(144);
        page.FlushLayout();
        db.Exec("ALTER TABLE stock ADD COLUMN extra TEXT");
        var reopened = await ui.Open(db.Profile, db.Db, "main", "stock");
        grid = reopened.GetVisualDescendants().OfType<DataGrid>().First();
        Assert.False(grid.Columns[1].IsVisible);
        Assert.Equal(0, grid.Columns[2].DisplayIndex);
        Assert.Equal(144, grid.Columns[2].Width.Value);
        Assert.Equal(grid.Columns.Count - 1, grid.Columns.Last().DisplayIndex);
        reopened.ResetLayout();
        Assert.True(grid.Columns[1].IsVisible);
        Assert.Equal(2, grid.Columns[2].DisplayIndex);
    }

    [AvaloniaFact]
    public async Task Duplicate_preserves_binary_and_edited_values_and_omits_generated_columns()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        db.Exec("CREATE TABLE dup(id INTEGER PRIMARY KEY, name TEXT, b BLOB, calc TEXT GENERATED ALWAYS AS (upper(name))); INSERT INTO dup(name,b) VALUES ('old',X'00FF')");
        var page = await ui.Open(db.Profile, db.Db, "main", "dup");
        var source = page.Rows().Single();
        source[1].Set("new");
        await page.DuplicateRows([source], default);
        var copy = page.Rows().Single(r => r.Inserted);
        Assert.True(copy[0].IsDefault);
        Assert.True(copy[3].IsDefault);
        await page.Submit();
        Assert.Equal("NEW00FF", db.Scalar("SELECT calc || hex(b) FROM dup WHERE id=2"));
    }

    [AvaloniaFact]
    public async Task Copy_formats_follow_visible_columns_and_skip_deleted_rows()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        var grid = page.GetVisualDescendants().OfType<DataGrid>().First();
        grid.SelectedItems.Clear();
        foreach (var row in page.Rows().AsEnumerable().Reverse()) grid.SelectedItems.Add(row);
        grid.Columns[1].IsVisible = false;
        page.Rows()[0][2].Set("Edited");
        page.Rows()[1].Deleted = true;
        string csv = (await page.CopyText("CSV"))!;
        Assert.Contains("Edited", csv);
        Assert.DoesNotContain("sku", csv);
        Assert.Contains("Edited", await page.CopyText("JSON"));
        Assert.Contains("Edited", await page.CopyText("SQL INSERT"));
        Assert.DoesNotContain("Edited", await page.CopyText("SQL UPDATE"));
        Assert.Contains("\"sku\" = 1", await page.CopyText("WHERE condition"));
    }

    [AvaloniaFact]
    public async Task Page_size_changes_align_the_offset_and_preserve_pending_edits()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        int previous = UiSettings.PageSize;
        try
        {
            UiSettings.SavePageSize(100);
            db.Exec("INSERT INTO many(id,n) SELECT id+250,n FROM many");
            var page = await ui.Open(db.Profile, db.Db, "main", "many");
            await page.Load(200, default);
            await page.ChangePageSize(300, default);
            Assert.Equal(300, page.Rows().Count());
            Assert.Equal(1, Key(page.Rows()[0]));
            await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), Lang.T("Next page"))));
            Assert.Equal(301, Key(page.Rows()[0]));
            page.Rows()[0][1].Set("12345");
            await Assert.ThrowsAsync<InvalidOperationException>(() => page.ChangePageSize(1000, default));
            Assert.True(page.HasChanges);
            Assert.Equal(300, UiSettings.PageSize);
            var reopened = await ui.Open(db.Profile, db.Db, "main", "many");
            Assert.Equal(300, reopened.Rows().Count());
        }
        finally { UiSettings.SavePageSize(previous); }
    }

    [AvaloniaFact]
    public async Task Keyless_pages_keep_a_stable_order()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        db.Exec("CREATE TABLE heap(n INT); INSERT INTO heap SELECT id FROM many; PRAGMA reverse_unordered_selects=ON");
        var page = await ui.Open(db.Profile, db.Db, "main", "heap");
        Assert.Equal(1L, Key(page.Rows()[0]));
        db.Exec("PRAGMA reverse_unordered_selects=OFF");
        await page.Load(100, default);
        Assert.Equal(101L, Key(page.Rows()[0]));
    }

    [AvaloniaFact]
    public async Task Csv_uses_original_values_and_skips_staged_deletions()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        var rows = page.Rows();
        int title = page.Column("title");
        string original = rows[0][title].Display;
        string deleted = rows[1][title].Display;
        rows[0][title].Set("unsubmitted");
        rows[1].Deleted = true;
        string csv = page.PageCsv();
        Assert.Contains(original, csv);
        Assert.DoesNotContain("unsubmitted", csv);
        Assert.DoesNotContain(deleted, csv);
    }

    [AvaloniaFact]
    public async Task Shows_page_position_and_total_rows()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "many");
        Assert.Equal(Lang.T("{0}–{1} of {2:N0}", 1, 100, 250L), page.count.Text);
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), Lang.T("Next page"))));
        Assert.Equal(Lang.T("{0}–{1} of {2:N0}", 101, 200, 250L), page.count.Text);
        Assert.Equal(101, Key(page.Rows()[0]));
    }

    [AvaloniaFact]
    public async Task Paging_keeps_a_consistent_total_and_refresh_recounts_on_the_same_page()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "many");
        var next = page.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), Lang.T("Next page")));
        await ui.Click(next);
        db.Exec("INSERT INTO many(id, n) VALUES (1000, 1)");
        await ui.Click(next);
        Assert.Equal(Lang.T("{0}–{1} of {2:N0}", 201, 251, 251L), page.count.Text);
        db.Exec("DELETE FROM many WHERE id > 240");
        await ui.Click(page.refresh);
        Assert.Equal(Lang.T("{0}–{1} of {2:N0}", 201, 240, 240L), page.count.Text);
        db.Exec("INSERT INTO many(id, n) VALUES (1000, 1)");
        await ui.Click(page.refresh);
        Assert.Equal(Lang.T("{0}–{1} of {2:N0}", 201, 241, 241L), page.count.Text);
    }

    [AvaloniaFact]
    public async Task Where_and_order_by_are_applied_on_the_server()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        page.where.Text = "sku = 1 AND title LIKE '%a%'";
        page.orderBy.Text = "site DESC";
        await page.ApplyFilters(); await ui.Idle();
        Assert.Equal([2L, 1L], page.Rows().Select(Key));
        Assert.Equal(Lang.T("{0}–{1} of {2:N0}", 1, 2, 2L), page.count.Text);
    }

    [AvaloniaFact]
    public async Task Invalid_filter_or_sort_keeps_the_current_page()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        page.orderBy.Text = "bad ???";
        await page.ApplyFilters(); await ui.Idle();
        Assert.NotNull(ui.Failure);
        Assert.Equal(3, page.Rows().Count);
        ui.Failure = null;
        page.orderBy.Text = ""; page.where.Text = "site = ";
        await page.ApplyFilters(); await ui.Idle();
        Assert.NotNull(ui.Failure);
        Assert.Equal(3, page.Rows().Count);
    }

    [AvaloniaFact]
    public async Task Column_with_spaces_sorts_and_survives_refresh()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        await ui.Click(page.HeaderTool("first name", "sort"));
        Assert.Equal("\"first name\" ASC", page.orderBy.Text);
        await ui.Click(page.refresh);
        Assert.Null(ui.Failure);
        Assert.Equal("Amy", page.Rows()[0][page.Column("first name")].Text);
    }

    [AvaloniaFact]
    public async Task Header_sort_cycles_ascending_descending_none()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        await ui.Click(page.HeaderTool("site", "sort"));
        Assert.Equal(1, Key(page.Rows()[0]));
        await ui.Click(page.HeaderTool("site", "sort"));
        Assert.Equal(3, Key(page.Rows()[0]));
        Assert.Contains("active", page.HeaderTool("site", "sort").Classes);
        await ui.Click(page.HeaderTool("site", "sort"));
        Assert.Equal("", page.orderBy.Text);
    }

    [AvaloniaFact]
    public async Task Inline_edit_is_staged_reverted_and_submitted_by_composite_key()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        var grid = page.Grid();
        grid.SelectedItem = page.Rows()[1]; grid.CurrentColumn = grid.Columns[2]; grid.Focus();
        Assert.True(grid.BeginEdit());
        await ui.Idle();
        grid.GetVisualDescendants().OfType<TextBox>().Single(t => t.Classes.Contains("cellEditor")).Text = "BETA";
        grid.CommitEdit(); await ui.Idle();
        Assert.True(page.HasChanges);
        Assert.Equal("Bravo", db.Scalar("SELECT title FROM stock WHERE site=2"));
        await ui.Click(page.undo);
        Assert.False(page.HasChanges);

        page.Rows()[1][2].Set("Beta");
        Assert.Contains("accent", page.save.Classes);
        Assert.Equal(Lang.T("Submit ({0})", 1), page.save.Content);
        await ui.Click(page.save);
        Assert.Null(ui.Failure);
        Assert.Equal("Beta", db.Scalar("SELECT title FROM stock WHERE site=2"));
        Assert.Equal("Alpha", db.Scalar("SELECT title FROM stock WHERE site=1"));
        Assert.DoesNotContain("accent", page.save.Classes);
        Assert.Equal(Lang.T("Changes applied: {0}", 1), page.state.Text);
    }

    [AvaloniaFact]
    public async Task Conflict_is_detected_before_any_write()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        page.Rows()[0][2].Set("One");
        page.Rows()[1][2].Set("Two");
        db.Exec("UPDATE stock SET title='External' WHERE site=2");
        await ui.Click(page.save);
        Assert.NotNull(ui.Failure);
        Assert.Equal("Alpha", db.Scalar("SELECT title FROM stock WHERE site=1"));
        Assert.True(page.HasChanges);
    }

    [AvaloniaFact]
    public async Task Null_and_empty_string_are_saved_distinctly()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        page.Rows()[0][2].Set(null);
        page.Rows()[1][2].Set("");
        await ui.Click(page.save);
        Assert.Equal("<NULL>", db.Scalar("SELECT title FROM stock WHERE site=1"));
        Assert.Equal("", db.Scalar("SELECT title FROM stock WHERE site=2"));
    }

    [AvaloniaFact]
    public async Task New_rows_keep_defaults_and_escape_restores_default()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "many");
        await ui.Click(page.addRow);
        var row = page.Rows()[^1];
        Assert.True(row.Inserted);
        var grid = page.Grid();
        grid.SelectedItem = row; grid.CurrentColumn = grid.Columns[page.Column("note")];
        Assert.True(grid.BeginEdit());
        await ui.Idle();
        grid.GetVisualDescendants().OfType<TextBox>().Single(t => t.Classes.Contains("cellEditor")).Text = "typed";
        grid.CancelEdit(); await ui.Idle();
        Assert.Equal("<default>", row[page.Column("note")].Display);
        row[0].Set("500");
        await ui.Click(page.save);
        Assert.Null(ui.Failure);
        Assert.Equal("n/a", db.Scalar("SELECT note FROM many WHERE id=500"));
    }

    [AvaloniaFact]
    public async Task Revert_removes_new_rows_and_delete_is_staged_until_submit()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        await ui.Click(page.addRow);
        Assert.Equal(4, page.Rows().Count);
        await ui.Click(page.undo);
        Assert.Equal(3, page.Rows().Count);
        page.Grid().SelectedItem = page.Rows()[2];
        await ui.Click(page.removeRow);
        Assert.True(page.Rows()[2].Deleted);
        Assert.Equal("3", db.Scalar("SELECT count(*) FROM stock"));
        await ui.Click(page.save);
        Assert.Equal("2", db.Scalar("SELECT count(*) FROM stock"));
    }

    [AvaloniaFact]
    public async Task Table_without_primary_key_is_read_only()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "audit");
        Assert.True(page.Grid().IsReadOnly);
        Assert.False(page.addRow.IsEnabled);
        Assert.Equal(Lang.T("Read-only · no primary key"), page.state.Text);
    }

    [AvaloniaFact]
    public async Task Attached_sqlite_schema_is_editable()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        Assert.Contains(new TableName("aux", "notes"), await db.Profile.Tables(db.Db, default));
        var page = await ui.Open(db.Profile, db.Db, "aux", "notes");
        Assert.False(page.Grid().IsReadOnly);
        await ui.Click(page.addRow);
        await ui.Click(page.save);
        Assert.Equal("draft", db.Scalar("SELECT body FROM aux.notes WHERE id=2"));
    }

    [AvaloniaFact]
    public async Task Value_filter_literals_match_column_types()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        Assert.Equal("TRUE", page.FilterLiteral(true, 0));
        Assert.Equal("1.5", page.FilterLiteral(1.5, 0));
        Assert.Equal("'O''Brien'", page.FilterLiteral("O'Brien", 2));
        var many = await ui.Open(db.Profile, db.Db, "main", "many");
        Assert.False(many.HeaderTool("blob", "filter").IsVisible);
    }

    [AvaloniaFact]
    public async Task Density_applies_after_the_page_was_detached()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        ui.Window.Content = null; await ui.Idle();
        ui.Window.Content = page; await ui.Idle();
        UiSettings.SaveDensity("compact");
        try { Assert.Equal(24, page.Grid().RowHeight); }
        finally { UiSettings.SaveDensity("comfortable"); }
        Assert.Equal(28, page.Grid().RowHeight);
    }

    [AvaloniaFact]
    public async Task Null_cells_are_rendered_as_placeholder()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        db.Exec("UPDATE stock SET title = NULL WHERE site = 1");
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        var placeholder = page.Grid().GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Classes.Contains("cellText") && t.Classes.Contains("placeholder"));
        Assert.Contains(placeholder, t => t.Text == "<null>");
    }
}
