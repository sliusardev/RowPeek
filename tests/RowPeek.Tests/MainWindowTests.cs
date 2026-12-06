using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class MainWindowTests
{
    internal static Profile FileDatabase(string name = "local")
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        using (var db = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE users(id INTEGER PRIMARY KEY, name TEXT);
                INSERT INTO users(name) VALUES('Ada'),('Linus');
                CREATE TABLE posts(id INTEGER PRIMARY KEY, title TEXT);
                """;
            cmd.ExecuteNonQuery();
        }
        return new Profile(Guid.NewGuid(), name, Engine.SQLite, "", 0, "", file, false);
    }

    private static async Task<(MainWindow Window, MainWindow.Session Session)> Connected(string name = "local")
    {
        var window = new MainWindow();
        window.Show();
        var session = window.AddSession(FileDatabase(name));
        await window.Connect(session);
        Dispatcher.UIThread.RunJobs();
        return (window, session);
    }

    private static string Text(TabItem tab) => string.Concat(((TextBlock)((Grid)tab.Header!).Children[1]).Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));

    [AvaloniaFact]
    public void Explorer_toolbar_has_no_profile_edit_or_delete()
    {
        var window = new MainWindow();
        var tips = window.FindControl<StackPanel>("explorerTools")!.Children.OfType<Button>().Select(b => ToolTip.GetTip(b)).ToList();
        Assert.DoesNotContain(Lang.T("Edit profile"), tips);
        Assert.DoesNotContain(Lang.T("Delete profile"), tips);
        Assert.Contains(Lang.T("New connection"), tips);
    }

    [AvaloniaFact]
    public async Task Connecting_fills_the_explorer_and_turns_status_green()
    {
        var (window, s) = await Connected();
        var schema = Assert.IsType<TreeViewItem>(Assert.Single(s.Node.Items));
        Assert.Equal(["posts", "users"], schema.Items.OfType<TreeViewItem>().Select(i => ((MainWindow.TableNode)i.Tag!).Table.Table));
        window.current = s;
        window.Work(s, _ => Task.CompletedTask).GetAwaiter().GetResult();
        var status = window.FindControl<TextBlock>("status")!;
        Assert.True(window.TryFindResource("Text.Success", window.ActualThemeVariant, out var green));
        Assert.Equal(((ISolidColorBrush)green!).Color, ((ISolidColorBrush)status.Foreground!).Color);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Tabs_are_named_with_connection_and_not_duplicated()
    {
        var (window, s) = await Connected("prod");
        await window.OpenTable(s, new TableName("main", "users"));
        await window.OpenTable(s, new TableName("main", "users"));
        window.NewConsole(s, null);
        window.NewConsole(s, null);
        var titles = window.tabs.Items.OfType<TabItem>().Select(Text).ToList();
        Assert.Equal(["users [@prod]", "console [@prod]", "console_1 [@prod]"], titles);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Pending_edits_block_closing_and_disconnecting()
    {
        var (window, s) = await Connected();
        await window.OpenTable(s, new TableName("main", "users"));
        var tab = window.tabs.Items.OfType<TabItem>().Single();
        var page = (DataPage)tab.Content!;
        page.Rows()[0][1].Set("Grace");
        window.CloseTab(tab);
        await window.Disconnect(s);
        Assert.Single(window.tabs.Items);
        Assert.NotNull(s.Database);
        page.undo.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await window.Disconnect(s);
        Assert.Empty(window.tabs.Items);
        Assert.Null(s.Database);
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_busy_connection_does_not_block_another()
    {
        var (window, a) = await Connected("a");
        var b = window.AddSession(FileDatabase("b"));
        var gate = new TaskCompletionSource();
        var slow = window.Work(a, _ => gate.Task);
        Assert.True(a.Busy);
        await window.Connect(b);
        Assert.NotNull(b.Database);
        Assert.True(a.Busy);
        gate.SetResult();
        await slow;
        Assert.False(a.Busy);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Empty_attached_schema_is_shown_with_zero_tables()
    {
        var (window, s) = await Connected();
        using (var cmd = s.Database!.CreateCommand())
        {
            cmd.CommandText = "ATTACH DATABASE ':memory:' AS spare";
            cmd.ExecuteNonQuery();
        }
        await window.RefreshTree(s);
        var names = s.Node.Items.OfType<TreeViewItem>().Select(i => ((MainWindow.SchemaNode)i.Tag!).Schema).ToList();
        Assert.Equal(["main", "spare"], names);
        window.Close();
    }
}
