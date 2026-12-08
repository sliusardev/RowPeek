using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// A connection's label colour: kept in the profile, chosen in the dialog, shown in the tree, the title bar and tabs.
public class ConnectionColorTests
{
    private static Profile Colored(ConnectionColor color, string name = "prod") =>
        MainWindowTests.FileDatabase(name) with { Color = color };

    [Fact]
    public void The_colour_is_saved_by_name_and_old_profiles_have_none()
    {
        var profile = new Profile(Guid.NewGuid(), "prod", Engine.MySQL, "h", 3306, "u", "d", true, Color: ConnectionColor.Red);
        string json = JsonSerializer.Serialize(profile);
        Assert.Contains("\"Color\":\"Red\"", json);
        Assert.Equal(ConnectionColor.Red, JsonSerializer.Deserialize<Profile>(json)!.Color);
        var legacy = JsonSerializer.Deserialize<Profile>("""{"Id":"6f1c1b8e-6f43-4f7e-9f8f-1f2e3d4c5b6a","Name":"old","Engine":0,"Host":"h","Port":3306,"User":"u","Database":"d","Remote":true}""")!;
        Assert.Equal(ConnectionColor.None, legacy.Color);
    }

    [AvaloniaFact]
    public void The_dialog_shows_and_returns_the_colour()
    {
        var d = new ProfileDialog(Colored(ConnectionColor.Blue));
        Assert.Equal(ConnectionColor.Blue, d.color.SelectedItem);
        Assert.Equal(Enum.GetValues<ConnectionColor>().Length, d.color.ItemCount);
        d.color.SelectedItem = ConnectionColor.Red;
        Assert.Equal(ConnectionColor.Red, d.Read(true)!.Color);
        d.color.SelectedItem = ConnectionColor.None;
        Assert.Equal(ConnectionColor.None, d.Read(true)!.Color);
        d.Close();
        Assert.Equal(ConnectionColor.None, new ProfileDialog(null).color.SelectedItem);
    }

    private static Border? Mark(Control? root) => root?.GetLogicalDescendants().OfType<Border>()
        .FirstOrDefault(b => b.Tag is ConnectionColor);

    private static Color BrushColor(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static Color Palette(Control anchor, string key) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(anchor.TryFindResource(key, anchor.ActualThemeVariant, out var value) ? value : null).Color;

    [AvaloniaFact]
    public async Task The_colour_marks_the_tree_row_the_title_bar_and_tabs()
    {
        var window = new MainWindow();
        window.Show();
        var prod = window.AddSession(Colored(ConnectionColor.Red));
        var plain = window.AddSession(MainWindowTests.FileDatabase("local"));
        await window.Connect(prod);
        await window.OpenTable(prod, new TableName("main", "users"));
        window.current = prod;
        window.UpdateChrome();
        Dispatcher.UIThread.RunJobs();

        var treeMark = Mark((Control)prod.Node.Header!);
        Assert.NotNull(treeMark);
        Assert.Equal(ConnectionColor.Red, treeMark.Tag);
        Assert.Equal(Palette(window, "Connection.Red"), BrushColor(treeMark.Background));
        Assert.Null(Mark((Control)plain.Node.Header!));

        var tab = window.tabs.Items.OfType<TabItem>().Single();
        Assert.Equal(ConnectionColor.Red, Mark((Control)tab.Header!)?.Tag);

        var titleMark = window.FindControl<Border>("workspaceMark")!;
        var titleBar = window.FindControl<Border>("titleBar")!;
        Assert.True(titleMark.IsVisible);
        Assert.Equal(Palette(window, "Connection.Red"), BrushColor(titleMark.Background));
        Assert.Equal(Palette(window, "Connection.Red.Tint"), BrushColor(titleBar.Background));

        // An uncoloured connection leaves the title bar plain.
        window.current = plain;
        window.UpdateChrome();
        Assert.False(titleMark.IsVisible);
        Assert.Equal(Palette(window, "Bg.Panel"), BrushColor(titleBar.Background));

        // Tabs of an uncoloured connection carry no mark.
        await window.Connect(plain);
        await window.OpenTable(plain, new TableName("main", "posts"));
        Assert.Null(Mark((Control)window.tabs.Items.OfType<TabItem>().Last().Header!));
        window.Close();
    }

    [AvaloniaFact]
    public void Every_colour_has_a_shade_and_a_tint_in_each_theme()
    {
        var window = new Window();
        foreach (var variant in new[] { Avalonia.Styling.ThemeVariant.Dark, Avalonia.Styling.ThemeVariant.Light })
            foreach (var color in Enum.GetValues<ConnectionColor>().Where(c => c != ConnectionColor.None))
            {
                Assert.True(window.TryFindResource(ConnectionColors.Key(color)!, variant, out var shade) && shade is ISolidColorBrush, $"{variant} {color}");
                Assert.True(window.TryFindResource(ConnectionColors.TitleBackground(color), variant, out var tint) && tint is ISolidColorBrush, $"{variant} {color} tint");
            }
    }
}
