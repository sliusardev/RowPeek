using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace RowPeek.Tests;

public class RowFormTests
{
    [AvaloniaFact]
    public async Task Form_tracks_selection_edits_permissions_navigation_and_drawers()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        bool open = UiSettings.RowFormOpen, value = UiSettings.ValueOpen;
        double width = UiSettings.RowFormWidth;
        try
        {
            db.Exec("UPDATE stock SET title=NULL, \"first name\"='' WHERE site=1");
            var page = await ui.Open(db.Profile, db.Db, "main", "stock");
            page.Grid().SelectedIndex = 0;
            page.showValue.IsChecked = true;
            page.showForm.IsChecked = true;
            await ui.Idle();
            Assert.False(page.showValue.IsChecked);
            TextBox Field(int i) => page.form.GetVisualDescendants().OfType<TextBox>().Single(b => Equals(b.Tag, i));
            Assert.True(Field(0).IsReadOnly);
            Assert.Equal("<null>", Field(2).Watermark);
            Assert.Null(Field(3).Watermark);
            Field(2).Focus();
            Field(2).Text = "discard";
            Field(2).RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert.Equal("", Field(2).Text);
            Assert.Null(page.Rows()[0][2].Value);
            Field(2).Text = "changed";
            page.form.filter.Focus();
            Assert.Equal("changed", page.Rows()[0][2].Value);
            Assert.True(page.HasChanges);
            Assert.False(page.form.previous.IsEnabled);
            await ui.Click(page.form.next);
            Assert.Equal(1, page.Grid().SelectedIndex);
            await ui.Click(page.form.next);
            Assert.False(page.form.next.IsEnabled);
            page.Locked = true;
            Assert.True(Field(2).IsReadOnly);
            page.Locked = false;
            await ui.Click(page.addRow);
            Assert.False(Field(0).IsReadOnly);
            var inserted = page.Rows().Single(r => r.Inserted);
            var menu = Field(2).FindAncestorOfType<Grid>()!.GetVisualDescendants().OfType<Button>()
                .Single(b => b.ContextMenu != null).ContextMenu!;
            void Choose(string key) => menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, Lang.T(key)))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Choose("Set empty string");
            Assert.Equal("", inserted[2].Value);
            Choose("Set NULL");
            Assert.True(inserted[2].IsNull && inserted[2].Assigned);
            Choose("Set DEFAULT");
            Assert.True(inserted[2].IsDefault);
            page.showValue.IsChecked = true;
            Assert.False(page.showForm.IsChecked);
            UiSettings.SaveRowForm(false, 589);
            Assert.Equal(589, UiSettings.LoadWidth("row-form-width.txt", 420, 300, 1200));
        }
        finally { UiSettings.SaveRowForm(open, width); UiSettings.SaveValuePanel(value, UiSettings.ValueWidth); }
    }
}
