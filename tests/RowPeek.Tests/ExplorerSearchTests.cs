using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ExplorerSearchTests
{
    /// A window with two connections; the first lists two databases of tables, the second is not connected.
    private static (MainWindow W, MainWindow.Session Shop, MainWindow.Session Other) Tree()
    {
        var w = new MainWindow();
        w.Show();
        var shop = w.AddSession(new Profile(Guid.NewGuid(), "shop", Engine.MySQL, "127.0.0.1", 3306, "root", "", false));
        var other = w.AddSession(new Profile(Guid.NewGuid(), "analytics", Engine.PostgreSQL, "127.0.0.1", 5432, "postgres", "", false));
        w.FillTree(shop, ["store", "blog"],
        [
            new("store", "orders"), new("store", "order_items"), new("store", "customers"),
            new("blog", "posts"), new("blog", "comments")
        ]);
        foreach (var schema in Schemas(shop)) schema.IsExpanded = false;
        Dispatcher.UIThread.RunJobs();
        return (w, shop, other);
    }

    private static List<TreeViewItem> Schemas(MainWindow.Session s) => s.Node.Items.OfType<TreeViewItem>().ToList();
    private static TreeViewItem Schema(MainWindow.Session s, string name) => Schemas(s).Single(i => ((MainWindow.SchemaNode)i.Tag!).Schema == name);
    private static List<string> VisibleTables(TreeViewItem schema) => schema.Items.OfType<TreeViewItem>()
        .Where(i => i.IsVisible).Select(i => ((MainWindow.TableNode)i.Tag!).Table.Table).ToList();
    private static string Detail(TreeViewItem item) =>
        ((TextBlock)((DockPanel)item.Header!).Children[1]).Inlines!.OfType<Run>().Last().Text!.Trim();

    [Theory]
    [InlineData("order_items", "ORDER", true)]
    [InlineData("order_items", "r_it", true)]
    [InlineData("order_items", "posts", false)]
    [InlineData("anything", "", true)]
    public void Names_match_case_insensitively_anywhere(string name, string query, bool expected) =>
        Assert.Equal(expected, MainWindow.NameMatches(name, query));

    [AvaloniaFact]
    public void Every_occurrence_is_emphasized()
    {
        var runs = MainWindow.HighlightRuns("order_orders", "ORD").ToList();
        Assert.Equal(["ord", "er_", "ord", "ers"], runs.Select(r => r.Text));
        Assert.Equal([FontWeight.Bold, FontWeight.Normal, FontWeight.Bold, FontWeight.Normal], runs.Select(r => r.FontWeight));
        Assert.Equal(["posts"], MainWindow.HighlightRuns("posts", "").Select(r => r.Text));
    }

    [AvaloniaFact]
    public void Typing_a_table_name_shows_only_matching_tables_with_their_parents_open()
    {
        var (w, shop, other) = Tree();
        w.treeSearch.Text = "order";
        Assert.Equal(["orders", "order_items"], VisibleTables(Schema(shop, "store")));
        Assert.True(Schema(shop, "store").IsExpanded);
        Assert.True(shop.Node.IsExpanded);
        Assert.False(Schema(shop, "blog").IsVisible);
        Assert.False(other.Node.IsVisible);
        Assert.Equal("2 / 3", Detail(Schema(shop, "store")));
        Assert.False(w.treeNoMatches.IsVisible);
        Assert.True(w.treeSearchClear.IsVisible);
        w.Close();
    }

    [AvaloniaFact]
    public void A_database_or_connection_name_shows_everything_under_it()
    {
        var (w, shop, other) = Tree();
        w.treeSearch.Text = "blog";
        Assert.True(Schema(shop, "blog").IsVisible);
        Assert.Equal(["posts", "comments"], VisibleTables(Schema(shop, "blog")));
        Assert.False(Schema(shop, "store").IsVisible);

        w.treeSearch.Text = "analyt";
        Assert.True(other.Node.IsVisible);
        Assert.False(shop.Node.IsVisible);
        w.Close();
    }

    [AvaloniaFact]
    public void Clearing_the_search_restores_the_tree_as_it_was()
    {
        var (w, shop, other) = Tree();
        w.treeSearch.Text = "comm";
        Assert.True(Schema(shop, "blog").IsExpanded);
        w.treeSearch.Text = "";
        Assert.True(shop.Node.IsVisible && other.Node.IsVisible);
        Assert.All(Schemas(shop), s => Assert.True(s.IsVisible));
        Assert.All(Schemas(shop), s => Assert.False(s.IsExpanded));
        Assert.Equal(3, VisibleTables(Schema(shop, "store")).Count);
        Assert.Equal("3", Detail(Schema(shop, "store")));
        Assert.False(w.treeSearchClear.IsVisible);
        w.Close();
    }

    [AvaloniaFact]
    public void No_match_says_so_and_mentions_disconnected_connections()
    {
        var (w, _, _) = Tree();
        w.treeSearch.Text = "zzz";
        Assert.True(w.treeNoMatches.IsVisible);
        Assert.Equal(Lang.T("Nothing matches “{0}”.", "zzz"), w.treeNoMatchesText.Text);
        Assert.True(w.treeNoMatchesHint.IsVisible);
        w.Close();
    }

    [AvaloniaFact]
    public void A_refreshed_tree_stays_filtered()
    {
        var (w, shop, _) = Tree();
        w.treeSearch.Text = "post";
        w.FillTree(shop, ["blog"], [new("blog", "posts"), new("blog", "postal_codes"), new("blog", "tags")]);
        Assert.Equal(["posts", "postal_codes"], VisibleTables(Schema(shop, "blog")));
        w.Close();
    }

    [AvaloniaFact]
    public void Typing_in_the_tree_starts_the_search_and_Enter_opens_the_first_match()
    {
        var (w, shop, _) = Tree();
        w.tree.Focus();
        w.tree.SelectedItem = shop.Node;
        w.tree.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "c" });
        w.tree.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "u" });
        Assert.Equal("cu", w.treeSearch.Text);
        Assert.True(w.treeSearch.IsFocused);
        Assert.Equal(["customers"], VisibleTables(Schema(shop, "store")));

        var first = w.FirstMatch();
        Assert.Equal("customers", ((MainWindow.TableNode)first!.Tag!).Table.Table);

        w.treeSearch.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
        Assert.Same(first, w.tree.SelectedItem);

        w.treeSearch.Focus();
        w.treeSearch.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Assert.Equal("", w.treeSearch.Text);
        w.Close();
    }

    [AvaloniaFact]
    public void Search_can_be_limited_to_the_selected_database()
    {
        var (w, shop, other) = Tree();
        Assert.False(w.treeSearchScope.IsEnabled); // nothing selected yet
        w.tree.SelectedItem = Schema(shop, "store").Items[0]; // a table selects its database
        Assert.True(w.treeSearchScope.IsEnabled);
        w.treeSearchScope.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(new MainWindow.SchemaNode(shop, "store"), w.SearchScope);
        Assert.True(w.treeSearchChip.IsVisible);
        Assert.Equal("store", w.treeSearchChipText.Text);

        // Empty search: just that database, all of its tables.
        Assert.False(Schema(shop, "blog").IsVisible);
        Assert.False(other.Node.IsVisible);
        Assert.Equal(["orders", "order_items", "customers"], VisibleTables(Schema(shop, "store")));

        // "s" matches posts/comments in blog and the shop connection, but only store's tables count now.
        w.treeSearch.Text = "s";
        Assert.Equal(["orders", "order_items", "customers"], VisibleTables(Schema(shop, "store")));
        w.treeSearch.Text = "item";
        Assert.Equal(["order_items"], VisibleTables(Schema(shop, "store")));
        Assert.Equal("1 / 3", Detail(Schema(shop, "store")));
        w.treeSearch.Text = "post";
        Assert.True(w.treeNoMatches.IsVisible);
        Assert.Equal(Lang.T("No table in {0} matches “{1}”.", "store", "post"), w.treeNoMatchesText.Text);
        Assert.False(w.treeNoMatchesHint.IsVisible);

        // Esc clears the text first, then the database limit.
        w.treeSearch.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Assert.NotNull(w.SearchScope);
        w.treeSearch.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Assert.Null(w.SearchScope);
        Assert.False(w.treeSearchChip.IsVisible);
        Assert.True(Schema(shop, "blog").IsVisible && other.Node.IsVisible);
        Assert.False(Schema(shop, "blog").IsExpanded);
        w.Close();
    }

    [AvaloniaFact]
    public void The_database_menu_starts_a_search_in_it_and_a_vanished_database_lifts_the_limit()
    {
        var (w, shop, _) = Tree();
        var menu = w.ContextMenuFor(Schema(shop, "blog"));
        var item = menu.Items.OfType<MenuItem>().Single(m => (string?)m.Header == Lang.T("Search in this database"));
        item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(new MainWindow.SchemaNode(shop, "blog"), w.SearchScope);
        Dispatcher.UIThread.RunJobs();
        Assert.True(w.treeSearch.IsFocused);
        Assert.Equal(["posts", "comments"], VisibleTables(Schema(shop, "blog")));

        w.FillTree(shop, ["store"], [new("store", "orders")]); // blog was dropped
        Assert.Null(w.SearchScope);
        Assert.False(w.treeSearchChip.IsVisible);
        Assert.True(Schema(shop, "store").IsVisible);
        w.Close();
    }
}
