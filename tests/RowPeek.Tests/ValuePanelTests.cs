using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ValuePanelTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    [Fact]
    public void Json_is_indented_and_keeps_text_readable()
    {
        Assert.Equal("{\n  \"a\": 1.50,\n  \"b\": [\n    \"ї\",\n    null\n  ]\n}", ValuePanel.PrettyJson("{\"a\":1.50,\"b\":[\"ї\",null]}"));
        Assert.Null(ValuePanel.PrettyJson("{\"a\":"));
        Assert.Null(ValuePanel.PrettyJson("plain text"));
        Assert.Null(ValuePanel.PrettyJson("42"));
        Assert.Equal([ValueMode.Json, ValueMode.Text], ValuePanel.Modes(" [1, 2] "));
        Assert.Equal([ValueMode.Text], ValuePanel.Modes("[not json]"));
    }

    [Fact]
    public void Blobs_show_as_hex_or_as_a_picture()
    {
        byte[] bytes = [.. "Hello, world!\0\x01\x7f"u8.ToArray(), 0xFF];
        Assert.Equal("00000000  48 65 6C 6C 6F 2C 20 77  6F 72 6C 64 21 00 01 7F  Hello, world!...\n"
                   + "00000010  FF                                                .", ValuePanel.Hex(bytes));
        Assert.Equal(ValuePanel.HexLimit / 16, ValuePanel.Hex(new byte[ValuePanel.HexLimit + 100]).Split('\n').Length);
        Assert.Equal("png", ValuePanel.ImageKind(Png));
        Assert.Equal("jpg", ValuePanel.ImageKind([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Null(ValuePanel.ImageKind(bytes));
        Assert.Equal([ValueMode.Image, ValueMode.Hex, ValueMode.Text], ValuePanel.Modes(Png));
        Assert.Equal([ValueMode.Hex, ValueMode.Text], ValuePanel.Modes(bytes));
    }

    private static void Select(DataGrid grid, object row, int column)
    {
        grid.SelectedItem = row;
        grid.CurrentColumn = grid.Columns[column];
    }

    [AvaloniaFact]
    public async Task Table_cell_is_edited_in_the_panel_and_saved()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        db.Exec("UPDATE many SET note = 'line 1' || char(10) || 'line 2', blob = X'89504E470D0A1A0A' WHERE id = 1");
        var page = await ui.Open(db.Profile, db.Db, "main", "many");
        try
        {
            page.showValue.IsChecked = true;
            await ui.Idle();
            Assert.True(page.value.IsVisible);
            var rows = page.Rows();
            int note = page.Column("note"), blob = page.Column("blob"), id = page.Column("id");

            Select(page.Grid(), rows[0], note);
            page.ShowValue();
            Assert.Equal("line 1\nline 2", page.value.editor.Text);
            Assert.True(page.value.Editable);
            page.value.editor.Text = "edited\nin the panel";
            Assert.True(page.value.Changed);

            // Moving to another cell applies the edit, like DataGrip.
            Select(page.Grid(), rows[1], note);
            page.ShowValue();
            Assert.True(rows[0][note].Dirty);
            Assert.Equal("n/a", page.value.editor.Text);

            Select(page.Grid(), rows[0], blob);
            page.ShowValue();
            Assert.False(page.value.Editable);
            Assert.True(page.value.editor.IsReadOnly);
            Assert.StartsWith("00000000  89 50 4E 47", page.value.editor.Text);

            Select(page.Grid(), rows[0], id);
            page.ShowValue();
            Assert.False(page.value.Editable); // key columns are not edited

            await ui.Click(page.save);
            Assert.Null(ui.Failure);
            using var cmd = db.Db.CreateCommand();
            cmd.CommandText = "SELECT note FROM many WHERE id = 1";
            Assert.Equal("edited\nin the panel", cmd.ExecuteScalar());
        }
        finally { page.showValue.IsChecked = false; }
    }

    [AvaloniaFact]
    public async Task Null_cell_gets_a_value_with_ctrl_enter_and_revert_drops_an_unapplied_edit()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile, db.Db, "main", "stock");
        try
        {
            db.Exec("UPDATE stock SET title = NULL WHERE site = 1");
            await page.Load(0, default);
            page.showValue.IsChecked = true;
            var rows = page.Rows();
            int title = page.Column("title");
            Select(page.Grid(), rows[0], title);
            page.ShowValue();
            Assert.Equal(DBNull.Value, page.value.Value);
            page.value.editor.Text = "Given";
            page.value.Commit();
            Assert.Equal("Given", rows[0][title].Value);

            Select(page.Grid(), rows[1], title);
            page.ShowValue();
            page.value.editor.Text = "never applied";
            page.Revert();
            Assert.Equal("Bravo", rows[1][title].Value);
            Assert.False(page.HasChanges);
        }
        finally { page.showValue.IsChecked = false; }
    }

    [AvaloniaFact]
    public async Task Console_result_shows_formatted_json_read_only()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = new ConsolePage(db.Profile, db.Db, null, ui.Work);
        ui.Window.Content = page;
        ui.Window.UpdateLayout();
        try
        {
            page.showValue.IsChecked = true;
            page.GetVisualDescendants().OfType<TextEditor>().First().Text = "SELECT '{\"name\":\"Київ\",\"n\":[1,2]}' AS j, 5 AS n";
            await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
            Assert.Null(ui.Failure);
            Select(page.results, page.results.Shown!.Rows[0], 0);
            page.ShowValue();
            Assert.Equal(ValueMode.Json, page.value.Mode);
            Assert.Contains("\n  \"name\": \"Київ\",", page.value.editor.Text);
            Assert.True(page.value.editor.IsReadOnly);
            Assert.False(page.value.apply.IsVisible);

            Select(page.results, page.results.Shown!.Rows[0], 1);
            page.ShowValue();
            Assert.Equal("5", page.value.editor.Text);
            Assert.Equal(ValueMode.Text, page.value.Mode);
        }
        finally { page.showValue.IsChecked = false; }
    }
}
