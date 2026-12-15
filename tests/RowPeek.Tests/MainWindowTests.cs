using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class MainWindowTests
{
    [AvaloniaFact]
    public async Task Structure_requires_review_keeps_drafts_and_refreshes_data()
    {
        var (w,s) = await Connected();
        await w.NewTable(s,"main");
        var draft = Assert.IsType<StructurePage>(w.tabs.SelectedContent);
        draft.name.Text = "example";
        draft.Confirm = preview =>
        {
            Assert.Contains("CREATE TABLE",preview.Full);
            return Task.FromResult(true);
        };
        await draft.Apply();
        var page = Assert.IsType<DataPage>(w.tabs.SelectedContent);
        await page.ShowStructure();
        var editor = Assert.IsType<StructurePage>(page.Structure);
        editor.AddColumn("note");
        Assert.True(page.HasChanges);
        editor.Confirm = _ => Task.FromResult(false);
        await editor.Apply();
        await page.ShowData();
        Assert.Same(editor,page.Structure);
        editor.Confirm = preview =>
        {
            Assert.Contains("ADD COLUMN",preview.Full);
            return Task.FromResult(true);
        };
        await editor.Apply();
        Assert.False(page.HasChanges);
        await page.ShowData();
        Assert.Null(page.Structure);
        Assert.Equal(2,page.GetVisualDescendants().OfType<ResultGrid>().Single().Columns.Count);
        page.Locked = true;
        await page.ShowStructure();
        page.Structure!.AddColumn("blocked");
        page.Structure.Confirm = _ => throw new InvalidOperationException();
        await page.Structure.Apply();
        Assert.True(page.HasChanges);
        page.Revert();
        w.Close();
    }

    [AvaloniaFact]
    public async Task Split_documents_follow_focus_and_collapse_on_close()
    {
        var (w, s) = await Connected();
        await w.OpenTable(s, new("main", "posts"));
        var left = (TabItem)w.tabs.SelectedItem!;
        await w.OpenTable(s, new("main", "users"));
        var right = (TabItem)w.tabs.SelectedItem!;
        w.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.OemPipe, KeyModifiers = KeyModifiers.Control });
        Assert.True(w.IsSplit);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(right, w.tabs.SelectedItem);
        var page = (DataPage)left.Content!;
        Assert.True(page.IsAttachedToVisualTree());
        Assert.True(((DataPage)right.Content!).IsAttachedToVisualTree());
        Click(w, page, new Point(5, 5));
        Assert.Same(left, w.tabs.SelectedItem);
        // Keyboard focus moving into a pane (Tab) makes it the focused pane too.
        Assert.True(((DataPage)right.Content!).GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible).Focus(NavigationMethod.Tab));
        Assert.Same(right, w.tabs.SelectedItem);
        page.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible).Focus(NavigationMethod.Tab);
        Assert.Same(left, w.tabs.SelectedItem);
        while (s.Busy) await s.WhenIdle;
        Assert.NotNull(w.NewConsole(s, null));
        var tab = (TabItem)w.tabs.SelectedItem!;
        Assert.Equal(0, w.PaneOf(tab));
        w.MoveTab(tab);
        Assert.Equal(1, w.PaneOf(tab));
        w.CloseTab(tab);
        Assert.Same(right, w.tabs.SelectedItem);
        await w.OpenFromLink(s, new("main", "posts"), "1=1");
        Assert.Same(left, w.tabs.SelectedItem);
        Assert.False(w.IsSplit);
        w.SplitTab(right, true);
        Assert.True(UiSettings.SplitDown);
        w.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.W, KeyModifiers = KeyModifiers.Control });
        Assert.False(w.IsSplit);
        Assert.Same(left, w.tabs.SelectedItem);
        w.Close();
    }

    [AvaloniaFact]
    public void Pane_ratio_is_clamped_and_persisted()
    {
        var old = UiSettings.SplitRatio;
        try
        {
            UiSettings.SaveSplit(false, .95);
            Assert.Equal(.8, UiSettings.SplitRatio);
            UiSettings.SaveSplit(true, .37);
            Assert.Equal(37, UiSettings.LoadWidth("split-percent.txt", 50, 20, 80));
        }
        finally { UiSettings.SaveSplit(false, old); }
    }

    [AvaloniaFact]
    public async Task Drag_document_to_bottom_and_back_to_first_group()
    {
        var (w, s) = await Connected();
        await w.OpenTable(s, new("main", "users"));
        var first = (TabItem)w.tabs.SelectedItem!;
        // A busy session opens no console; under load the table may still be loading here.
        while (s.Busy) await s.WhenIdle;
        Assert.NotNull(w.NewConsole(s, null));
        var tab = (TabItem)w.tabs.SelectedItem!;
        void Drag(Control destination, Point point)
        {
            Dispatcher.UIThread.RunJobs();
            w.UpdateLayout();
            var mouse = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var start = tab.TranslatePoint(new Point(20, 12), w)!.Value;
            var end = destination.TranslatePoint(point, w)!.Value;
            tab.RaiseEvent(new PointerPressedEventArgs(tab, mouse, w, start, 0, Left(PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
            tab.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, tab, mouse, w, end, 0, Left(PointerUpdateKind.Other), KeyModifiers.None));
            tab.RaiseEvent(new PointerReleasedEventArgs(tab, mouse, w, end, 0, new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));
        }
        // The drop point comes from the page's size, so lay it out first: under load no layout pass may have run yet.
        Dispatcher.UIThread.RunJobs();
        w.UpdateLayout();
        var page = (Control)tab.Content!;
        Assert.True(page.Bounds.Height > 40, $"page height {page.Bounds.Height}");
        Drag(page, new Point(50, page.Bounds.Height - 20));
        Assert.True(w.IsSplit);
        Assert.True(UiSettings.SplitDown);
        Drag(first, new Point(20, 12));
        Assert.False(w.IsSplit);
        w.Close();
    }

    // The headless compositor sometimes stops producing frames in a full run, and with it hit testing and layout
    // passes; so layout is forced and pointer events go straight to their target.
    private static PointerPointProperties Left(PointerUpdateKind kind) => new(RawInputModifiers.LeftMouseButton, kind);

    private static void Click(Window w, Control target, Point at)
    {
        Dispatcher.UIThread.RunJobs();
        w.UpdateLayout();
        var mouse = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var point = target.TranslatePoint(at, w)!.Value;
        target.RaiseEvent(new PointerPressedEventArgs(target, mouse, w, point, 0, Left(PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        target.RaiseEvent(new PointerReleasedEventArgs(target, mouse, w, point, 0, new(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left));
    }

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

    [Theory]
    [InlineData("MySQL", "8.0.36", "MySQL 8.0.36")]
    [InlineData("MySQL", "11.4.2-MariaDB", "MariaDB 11.4.2")]
    [InlineData("MySQL", "5.5.5-10.11.6-MariaDB-log", "MariaDB 10.11.6")]
    [InlineData("PostgreSQL", "16.2 (Debian 16.2-1)", "PostgreSQL 16.2")]
    [InlineData("SQLite", "3.46.1", "SQLite 3.46.1")]
    [InlineData("SQLite", "", "SQLite")]
    public void Server_label_names_the_engine_and_version(string engine, string version, string expected) =>
        Assert.Equal(expected, MainWindow.ServerLabel(Enum.Parse<Engine>(engine), version));

    [AvaloniaFact]
    public async Task Title_bar_shows_the_connection_and_switches_between_them()
    {
        var (window, s) = await Connected();
        var other = window.AddSession(FileDatabase("second"));
        window.current = s;
        window.tree.SelectedItem = s.Node;
        Assert.Equal("local", window.FindControl<TextBlock>("workspaceTitle")!.Text);
        Assert.StartsWith("SQLite 3.", window.FindControl<TextBlock>("workspaceDetail")!.Text);
        var menu = window.SessionMenu();
        var items = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(5, items.Count);
        items[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Same(other, window.current);
        Assert.Equal("second", window.FindControl<TextBlock>("workspaceTitle")!.Text);
        Assert.EndsWith(".db", window.FindControl<TextBlock>("workspaceDetail")!.Text); // not connected: just the file
        window.Close();
    }

    [AvaloniaFact]
    public async Task The_connection_row_has_its_own_connect_button()
    {
        var (window, s) = await Connected();
        var button = ((Grid)s.Node.Header!).Children.OfType<Button>().Single();
        Assert.Equal(Lang.T("Disconnect"), ToolTip.GetTip(button));
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(s.Database);
        var again = ((Grid)s.Node.Header!).Children.OfType<Button>().Single();
        Assert.Equal(Lang.T("Connect"), ToolTip.GetTip(again));
        window.Close();
    }

    [Fact]
    public void Panel_widths_are_clamped_and_bad_files_fall_back()
    {
        string path = Path.Combine(AppPaths.DataDirectory, "explorer-width.txt");
        try
        {
            File.WriteAllText(path, "NaN");
            Assert.Equal(280, UiSettings.LoadWidth("explorer-width.txt", 280, 180, 720));
            File.WriteAllText(path, "5000");
            Assert.Equal(720, UiSettings.LoadWidth("explorer-width.txt", 280, 180, 720));
            File.WriteAllText(path, "412.6");
            Assert.Equal(412.6, UiSettings.LoadWidth("explorer-width.txt", 280, 180, 720));
        }
        finally { File.Delete(path); }
    }

    [AvaloniaFact]
    public void Side_panels_open_at_their_saved_widths_and_save_after_a_drag()
    {
        double explorer = UiSettings.ExplorerWidth, list = UiSettings.TabsWidth;
        try
        {
            UiSettings.SaveExplorerWidth(333);
            UiSettings.SaveTabsWidth(301);
            var window = new MainWindow { Width = 1400, Height = 800 };
            window.Show();
            var workspace = window.FindControl<Grid>("workspace")!;
            Assert.Equal(333, workspace.ColumnDefinitions[0].Width.Value);
            var layout = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window.tabs).OfType<Grid>().First(g => g.Name == "PART_Layout");
            Assert.Equal(301, layout.ColumnDefinitions[2].Width.Value);
            var splitter = window.FindControl<GridSplitter>("explorerSplitter")!;
            Assert.True(splitter.Width >= 5); // easy to catch with the mouse
            workspace.ColumnDefinitions[0].Width = new GridLength(390);
            window.UpdateLayout();
            splitter.RaiseEvent(new Avalonia.Input.VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent, Vector = default });
            Assert.Equal(390, UiSettings.ExplorerWidth);
            window.Close();
        }
        finally
        {
            UiSettings.SaveExplorerWidth(explorer);
            UiSettings.SaveTabsWidth(list);
        }
    }

    [AvaloniaFact]
    public void Explorer_toolbar_opens_connection_settings_but_does_not_delete()
    {
        var window = new MainWindow();
        var tips = window.FindControl<StackPanel>("explorerTools")!.Children.OfType<Button>().Select(b => ToolTip.GetTip(b)).ToList();
        Assert.Contains(Lang.T("Connection settings"), tips);
        Assert.DoesNotContain(Lang.T("Delete profile"), tips);
        Assert.Contains(Lang.T("New connection"), tips);
        Assert.False(window.connectionSettings.IsEnabled); // no connection selected
        window.tree.SelectedItem = window.AddSession(FileDatabase()).Node;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(window.connectionSettings.IsEnabled);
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
    public async Task Pending_result_edits_block_closing_and_disconnecting()
    {
        var (window, s) = await Connected();
        window.NewConsole(s, null);
        var tab = window.tabs.Items.OfType<TabItem>().Single();
        var console = (ConsolePage)tab.Content!;
        await console.UseHistory(new(new(DateTimeOffset.Now, s.Profile.Id, s.Profile.Name, null,
            "SELECT * FROM users", 0, 2, QueryOutcome.Succeeded), true));
        var page = Assert.IsType<DataPage>(console.ResultEditor);
        page.Rows()[0][1].Set("Grace");
        window.CloseTab(tab);
        await window.Disconnect(s);
        Assert.Single(window.tabs.Items);
        Assert.NotNull(s.Database);
        page.undo.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await window.Disconnect(s);
        Assert.Empty(window.tabs.Items);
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
