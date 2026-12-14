using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using AvaloniaEdit;

namespace RowPeek;

internal sealed class ComparePage : Grid
{
    private readonly TextEditor script = Editor(), fragment = Editor();
    private readonly StackPanel left = new(), right = new();

    private static TextEditor Editor()
    {
        var editor = new TextEditor
        {
            IsReadOnly = true,
            ShowLineNumbers = true,
            FontFamily = DataPage.Mono,
            FontSize = 13,
            Padding = new Thickness(8)
        };
        ConsolePage.UseSqlColors(editor);
        return editor;
    }

    internal ComparePage(List<ObjectDiff> rows, Profile profile, Action<string> open)
    {
        ColumnDefinitions = new("310,4,*,4,*");
        RowDefinitions = new("Auto,2*,*,4,Auto,2*");
        void Place(Control child, int col, int row, int width = 1, int height = 1)
        {
            SetColumn(child, col);
            SetRow(child, row);
            SetColumnSpan(child, width);
            SetRowSpan(child, height);
            Children.Add(child);
        }
        var show = new CheckBox { Content = Lang.T("Show identical"), Margin = new Thickness(10, 2) };
        Place(show, 0, 0);
        var tree = new TreeView();
        Place(tree, 0, 1, 1, 2);
        var empty = new TextBlock { Text = Lang.T("No differences"), Margin = new Thickness(12) };
        Place(empty, 0, 1);
        Place(new GridSplitter { ResizeDirection = GridResizeDirection.Columns }, 1, 0, 1, 3);
        Place(new GridSplitter { ResizeDirection = GridResizeDirection.Columns }, 3, 0, 1, 2);
        Place(new GridSplitter { ResizeDirection = GridResizeDirection.Rows }, 0, 3, 5);
        void Pane(int col, string title, StackPanel panel)
        {
            Place(new TextBlock { Text = title, Margin = new Thickness(10, 7) }, col, 0);
            var scroll = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            scroll.Res(BackgroundProperty, "Bg.Editor");
            Place(scroll, col, 1);
        }
        Pane(2, Lang.T("Source"), left);
        Pane(4, Lang.T("Target"), right);
        Place(fragment, 2, 2, 3);
        var copy = ButtonIcons.Tool("Copy SQL", ButtonIcons.CopyQuery);
        var save = ButtonIcons.Tool("Save…", ButtonIcons.Save);
        var console = ButtonIcons.Tool("Open in console", ButtonIcons.Terminal);
        var error = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        error.Res(TextBlock.ForegroundProperty, "Text.Error");
        Place(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Margin = new Thickness(8, 3),
            Children = { new TextBlock { Text = Lang.T("Migration script"),VerticalAlignment = VerticalAlignment.Center },
                copy,save,console,error }
        }, 0, 4, 5);
        Place(script, 0, 5, 5);
        console.Click += (_, _) => open(script.Text);
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(script.Text);
        };
        save.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } host) return;
            try
            {
                error.Text = "";
                var file = await host.StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName = "migration.sql", DefaultExtension = "sql" });
                if (file == null) return;
                await using var stream = await file.OpenWriteAsync();
                if (stream.CanSeek) stream.SetLength(0);
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(script.Text);
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        var chosen = rows.Where(d => !d.Identical && d.Source != null).ToHashSet();
        void Refresh()
        {
            script.Text = SchemaDiff.Script(rows.Where(chosen.Contains), profile);
            copy.IsEnabled = save.IsEnabled = console.IsEnabled = script.Text.Length > 0;
        }
        var leaves = new List<TreeViewItem>();
        foreach (var group in rows.GroupBy(d => d.Kind))
        {
            var folder = new TreeViewItem { Header = Lang.T(group.Key), IsExpanded = true };
            tree.Items.Add(folder);
            foreach (var d in group)
            {
                var (status, tone) = d.Identical ? (Lang.T("Identical"), "Text.Secondary") :
                    d.Source == null ? (Lang.T("Only in target"), "Text.Error") :
                    d.Target == null ? (Lang.T("Only in source"), "Text.Success") : (Lang.T("Different"), "Text.Warning");
                var label = new TextBlock { Text = status, FontSize = 11 };
                label.Res(TextBlock.ForegroundProperty, tone);
                var check = new CheckBox { IsChecked = chosen.Contains(d), IsEnabled = !d.Identical };
                var header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { check, new StackPanel { Children = { Dialogs.Plain(d.Name), label } } }
                };
                var leaf = new TreeViewItem { Header = header, Tag = d, IsVisible = !d.Identical };
                leaves.Add(leaf);
                folder.Items.Add(leaf);
                check.IsCheckedChanged += (_, _) =>
                {
                    if (check.IsChecked == true) chosen.Add(d); else chosen.Remove(d);
                    leaf.IsSelected = true;
                    Refresh();
                };
            }
        }
        tree.SelectionChanged += (_, _) =>
        {
            if (tree.SelectedItem is TreeViewItem { Tag: ObjectDiff d }) Display(d, profile);
        };
        void Filter()
        {
            foreach (var leaf in leaves)
                leaf.IsVisible = show.IsChecked == true || leaf.Tag is ObjectDiff { Identical: false };
            foreach (var folder in tree.Items.OfType<TreeViewItem>())
                folder.IsVisible = folder.Items.OfType<TreeViewItem>().Any(i => i.IsVisible);
            empty.IsVisible = !leaves.Any(i => i.IsVisible);
            if (empty.IsVisible)
            {
                left.Children.Clear();
                right.Children.Clear();
                fragment.Text = "";
            }
            if (tree.SelectedItem is not TreeViewItem { IsVisible: true })
                tree.SelectedItem = leaves.FirstOrDefault(i => i.IsVisible);
        }
        show.IsCheckedChanged += (_, _) => Filter();
        Filter();
        if (tree.SelectedItem is TreeViewItem { Tag: ObjectDiff first }) Display(first, profile);
        Refresh();
    }

    private void Display(ObjectDiff d, Profile p)
    {
        left.Children.Clear();
        right.Children.Clear();
        fragment.Text = SchemaDiff.Script([d], p);
        var a = d.Source?.Split('\n') ?? [];
        var b = d.Target?.Split('\n') ?? [];
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = a.ElementAtOrDefault(i);
            var y = b.ElementAtOrDefault(i);
            void Line(StackPanel panel, string? value, string color)
            {
                var text = new TextBlock { Text = value, FontFamily = DataPage.Mono, Padding = new Thickness(8, 2) };
                if (x != y) text.Res(TextBlock.BackgroundProperty, color);
                panel.Children.Add(text);
            }
            if (x != null) Line(left, x, y == null ? "Row.Inserted" : "Cell.Modified");
            if (y != null) Line(right, y, x == null ? "Row.Deleted" : "Cell.Modified");
        }
    }
}
