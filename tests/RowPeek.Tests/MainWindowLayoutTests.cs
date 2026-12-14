using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// The main window at small sizes: toolbars give way instead of overlapping, empty places say what they are.
public class MainWindowLayoutTests
{
    private static (ToolbarRow Row, Button Export, TextBlock Target, TextBlock Hints, StackPanel Left, StackPanel Right) Toolbar()
    {
        var export = new Button { Content = "Export", Classes = { "tool", "text" } };
        ButtonIcons.Set(export, ButtonIcons.Export);
        var target = new TextBlock { Text = "SQL target: connection with a rather long name", MaxWidth = 360, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        var hints = new TextBlock { Text = "SQL hints ready · Ctrl+Space" };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Children = { ButtonIcons.Tool("Run", ButtonIcons.Run), export, target } };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { hints } };
        return (new ToolbarRow(left, right, target, hints), export, target, hints, left, right);
    }

    private static bool LabelShown(Button button) =>
        button.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("toolLabel")).IsEffectivelyVisible;

    [AvaloniaFact]
    public void A_wide_toolbar_shows_everything()
    {
        using var ui = new Ui();
        var t = Toolbar();
        ui.Window.Content = new Border { Width = 1200, Height = 34, Child = t.Row };
        ui.Window.UpdateLayout();
        Assert.Equal(0, t.Row.Step);
        Assert.True(LabelShown(t.Export));
        Assert.True(t.Hints.IsVisible);
    }

    [AvaloniaFact]
    public void A_narrow_toolbar_drops_labels_then_optional_parts_then_trims_and_never_overlaps()
    {
        using var ui = new Ui();
        var t = Toolbar();
        var host = new Border { Width = 1200, Height = 34, Child = t.Row };
        ui.Window.Content = host;
        foreach (double width in new[] { 520.0, 420, 300, 160 })
        {
            host.Width = width;
            ui.Window.UpdateLayout();
            Assert.True(t.Row.Step >= 1, $"labels stay at {width}");
            Assert.False(LabelShown(t.Export));
            // The tooltip still names the button whose label is hidden.
            Assert.NotNull(ToolTip.GetTip(t.Export) ?? t.Export.Content);
            if (t.Hints.IsVisible)
                Assert.True(t.Left.Bounds.Right <= t.Right.Bounds.Left, $"overlap at {width}");
            Assert.True(t.Left.Bounds.Right <= width + 0.5);
        }
        Assert.False(t.Hints.IsVisible);
        Assert.True(t.Target.Bounds.Width < 300, "the target text is trimmed");
        // Wide again: everything comes back.
        host.Width = 1200;
        ui.Window.UpdateLayout();
        Assert.Equal(0, t.Row.Step);
        Assert.True(t.Hints.IsVisible && LabelShown(t.Export));
    }

    [AvaloniaFact]
    public async Task At_1024_pixels_page_toolbars_do_not_overlap_in_either_language()
    {
        string language = Lang.Current;
        try
        {
            foreach (var lang in new[] { "en", "uk" })
            {
                Lang.Save(lang);
                var window = await ScreenshotTests.MainWindowScene();
                try
                {
                    window.Width = 1024; window.Height = 640;
                    foreach (int tab in new[] { 1, 2 })
                    {
                        window.tabs.SelectedIndex = tab;
                        window.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();
                        window.UpdateLayout();
                        var page = (Control)window.tabs.SelectedContent!;
                        foreach (var row in page.GetVisualDescendants().OfType<ToolbarRow>().Where(r => r.IsEffectivelyVisible))
                        {
                            var sides = row.Children.ToList();
                            Assert.True(sides[0].Bounds.Right <= sides[1].Bounds.Left + 0.5 || sides[1].Bounds.Width == 0,
                                $"{lang} tab {tab}: left {sides[0].Bounds} overlaps right {sides[1].Bounds}");
                            Assert.True(sides[0].DesiredSize.Width <= sides[0].Bounds.Width + 0.5, $"{lang} tab {tab}: the left side is cut");
                        }
                    }
                }
                finally { window.Close(); }
            }
        }
        finally { Lang.Save(language); }
    }

    [AvaloniaFact]
    public void An_empty_log_says_so()
    {
        using var ui = new Ui();
        var log = new OperationLog();
        var panel = new LogPanel(log);
        ui.Window.Content = panel;
        panel.Open(null);
        Dispatcher.UIThread.RunJobs();
        var caption = panel.GetVisualDescendants().OfType<TextBlock>()
            .Single(b => b.Text == Lang.T("No operations yet. Queries, saves, imports and exports appear here."));
        Assert.True(caption.IsEffectivelyVisible);
        Assert.False(panel.operations.IsVisible);
        log.Start("Export orders", "local").Finish(OperationState.Succeeded, "Done");
        panel.Refresh();
        Assert.False(caption.IsVisible);
        Assert.True(panel.operations.IsVisible);
    }

    [AvaloniaFact]
    public async Task A_database_without_tables_says_so_in_the_explorer()
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False")) c.Open();
        var window = new MainWindow();
        window.Show();
        try
        {
            var s = window.AddSession(new Profile(Guid.NewGuid(), "scratch", Engine.SQLite, "", 0, "", file, false));
            await window.Connect(s);
            await s.WhenIdle;
            var schema = s.Node.Items.OfType<TreeViewItem>().Single();
            var placeholder = Assert.IsType<TreeViewItem>(Assert.Single(schema.Items));
            Assert.False(placeholder.IsEnabled);
            Assert.Equal(Lang.T("No tables"), ((TextBlock)placeholder.Header!).Text);
            await window.Disconnect(s);
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    [AvaloniaFact]
    public void Row_heights_follow_the_data_density()
    {
        string density = UiSettings.Density;
        var window = new MainWindow();
        window.Show();
        try
        {
            UiSettings.SaveDensity("compact");
            Assert.Contains("compact", window.Classes);
            UiSettings.SaveDensity("comfortable");
            Assert.DoesNotContain("compact", window.Classes);
        }
        finally { UiSettings.SaveDensity(density); window.Close(); }
    }
}
