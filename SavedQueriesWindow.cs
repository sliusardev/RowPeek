using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;

namespace RowPeek;

internal sealed record SavedChoice(SavedQuery Query, bool Run, bool NewConsole);

internal static class SaveQueryDialog
{
    private static string Suggest(string sql)
    {
        var line = sql.TrimStart().Split('\n', 2)[0];
        var name = string.Join(" ", line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(word => !SqlFormatter.IsKeyword(word.ToUpperInvariant()))).Trim(' ', ';', '*');
        return name[..Math.Min(name.Length, 60)];
    }

    internal static Window Create(SavedQueries store, Profile profile, string sql, string? database,
        SavedQuery? initial = null, bool edit = false, bool move = false)
    {
        var name = new TextBox { Text = initial?.Name ?? Suggest(sql) };
        var folder = new AutoCompleteBox
        {
            ItemsSource = store.All().Select(q => q.Folder).Where(f => f.Length > 0).Distinct().Order().ToArray(),
            MinimumPrefixLength = 0, Text = initial?.Folder ?? ""
        };
        folder.GotFocus += (_, _) => folder.IsDropDownOpen = true;
        var scope = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { Lang.T("Only for {0}", profile.Name), Lang.T("For all connections") },
            SelectedIndex = initial is { ConnectionId: null } ? 1 : 0
        };
        var remember = new CheckBox { Content = Dialogs.Plain(Lang.T("Remember database {0}", database ?? "")),
            IsVisible = database != null, IsChecked = initial?.Database != null };
        var body = new StackPanel { Spacing = 12 };
        if (!move) body.Children.Add(Dialogs.Labeled(Lang.T("Name"), name));
        if (!edit || move) body.Children.Add(Dialogs.Labeled(Lang.T("Folder"), folder));
        if (!edit)
        {
            body.Children.Add(Dialogs.Labeled(Lang.T("Scope"), scope));
            body.Children.Add(remember);
        }
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false }.Res(TextBlock.ForegroundProperty, "Text.Error");
        body.Children.Add(error);
        var cancel = Dialogs.Action("Cancel", false);
        var save = Dialogs.Action("Save", true);
        save.IsDefault = true;
        save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        name.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        var window = Dialogs.Shell(!edit ? Lang.T("Save query") : move ? Lang.T("Move to folder…") : Lang.T("Rename"), body, cancel, save);
        window.Opened += (_, _) => { if (move) folder.Focus(); else { name.Focus(); name.SelectAll(); } };
        cancel.Click += (_, _) => window.Close(null);
        save.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) return;
            try
            {
                string title = name.Text.Trim();
                string path = string.Join("/", (folder.Text ?? "").Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                Guid? connection = edit ? initial!.ConnectionId : scope.SelectedIndex == 0 ? profile.Id : null;
                var existing = store.Find(title, path, connection);
                if (edit && existing != null && existing.Id != initial!.Id)
                {
                    error.Text = Lang.T("A query with this name already exists.");
                    error.IsVisible = true;
                    return;
                }
                if (!edit && existing != null && !await Dialogs.Confirm(window, Lang.T("Save query"),
                    Lang.T("Replace „{0}“?", title), "Replace")) return;
                var query = edit ? initial! with { Name = title, Folder = path }
                    : new SavedQuery(existing?.Id ?? Guid.NewGuid(), title, path, sql, connection,
                        remember.IsChecked == true ? database : null, default, default);
                window.Close(store.Save(query));
            }
            catch (Exception ex) { error.Text = ex.Message; error.IsVisible = true; }
        };
        return window;
    }
}

internal sealed class SavedQueriesWindow : Window
{
    public SavedQueriesWindow(SavedQueries store, Profile current)
    {
        Title = Lang.T("Saved queries");
        Width = 920; Height = 600; MinWidth = 680; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontSize = 13;
        this.Res(BackgroundProperty, "Bg.Panel").Res(ForegroundProperty, "Text.Primary");
        var search = new TextBox { Watermark = Lang.T("Search queries") };
        var filter = new ComboBox { ItemsSource = new[] { Lang.T("This connection"), Lang.T("All connections") },
            SelectedIndex = 0, Width = 220, Margin = new Thickness(0, 0, 8, 0) };
        var bar = new DockPanel { Margin = new Thickness(12, 8), Children = { filter, search } };
        DockPanel.SetDock(bar, Dock.Top);
        var tree = new TreeView { Width = 290, BorderThickness = new Thickness(0) };
        var preview = new TextEditor { IsReadOnly = true, WordWrap = true, FontFamily = DataPage.Mono,
            FontSize = 13, Padding = new Thickness(12) };
        ConsolePage.UseSqlColors(preview);
        var title = new TextBlock { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var info = new TextBlock { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };
        var header = new StackPanel { Margin = new Thickness(12), Spacing = 5, Children = { title, info } };
        DockPanel.SetDock(header, Dock.Top);
        var rename = Dialogs.Action("Rename", false);
        var move = Dialogs.Action("Move to folder…", false);
        var delete = Dialogs.Action("Delete", false);
        var copy = Dialogs.Action("Copy SQL", false);
        var actions = new WrapPanel { Margin = new Thickness(8), Children = { rename, move, delete, copy } };
        foreach (var button in actions.Children) button.Margin = new Thickness(4);
        DockPanel.SetDock(actions, Dock.Bottom);
        var insert = Dialogs.Action("Insert into console", false);
        var open = Dialogs.Action("Open in new console", false);
        var run = Dialogs.Action("Run", true);
        var close = Dialogs.Action("Close", false);
        var details = new DockPanel { Children = { header, actions, preview } };
        Content = new DockPanel { Children = { Dialogs.Footer(close, open, insert, run), bar, tree, details } };

        var profiles = ProfileStore.Load();
        var rows = store.All();
        SavedQuery? Selected() => (tree.SelectedItem as TreeViewItem)?.Tag as SavedQuery;
        void ShowSelection()
        {
            var q = Selected();
            foreach (var b in new[] { rename, move, delete, copy, insert, open, run }) b.IsEnabled = q != null;
            title.Text = q?.Name;
            preview.Text = q?.Sql ?? "";
            info.Text = "";
            if (q == null) return;
            string scope = q.ConnectionId == null ? Lang.T("For all connections") : Lang.T("Only for {0}",
                q.ConnectionId == current.Id ? current.Name : profiles.Find(p => p.Id == q.ConnectionId)?.Name ?? q.ConnectionId.ToString()!);
            info.Text = string.Join("  ·  ", new[] { scope, q.Database, q.Updated.ToLocalTime().ToString("g") }.Where(x => x != null));
        }

        void Refresh(Guid? select = null)
        {
            tree.Items.Clear();
            var folders = new Dictionary<string, TreeViewItem>();
            TreeViewItem? first = null;
            foreach (var q in SavedQueries.Filter(rows, search.Text, filter.SelectedIndex == 0 ? current.Id : null, true)
                .OrderByDescending(q => q.Folder.Length > 0).ThenBy(q => q.Folder).ThenBy(q => q.Name))
            {
                ItemsControl parent = tree;
                string path = "";
                foreach (string part in q.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    path += "/" + part;
                    if (!folders.TryGetValue(path, out var folder))
                    {
                        folders[path] = folder = new TreeViewItem { Header = Dialogs.Plain(part), IsExpanded = true };
                        parent.Items.Add(folder);
                    }
                    parent = folder;
                }
                var item = new TreeViewItem { Header = Dialogs.Plain(q.Name), Tag = q };
                item.DoubleTapped += (_, e) => { e.Handled = true; Close(new SavedChoice(q, false, false)); };
                parent.Items.Add(item);
                if (first == null || q.Id == select) first = item;
            }
            tree.SelectedItem = first;
            ShowSelection();
        }

        void Choose(bool execute, bool fresh)
        {
            if (Selected() is { } q) Close(new SavedChoice(q, execute, fresh));
        }
        async Task Edit(bool moving)
        {
            if (Selected() is not { } q) return;
            try
            {
                var dialog = SaveQueryDialog.Create(store, current, q.Sql, q.Database, q, true, moving);
                if (await dialog.ShowDialog<SavedQuery?>(this) == null) return;
                rows = store.All();
                Refresh(q.Id);
            }
            catch (Exception ex) { info.Text = ex.Message; }
        }
        async Task Delete()
        {
            if (Selected() is not { } q || !await Dialogs.Confirm(this, Lang.T("Delete"), Lang.T("Delete „{0}“?", q.Name), "Delete", true)) return;
            try { store.Delete(q.Id); rows = store.All(); Refresh(); }
            catch (Exception ex) { info.Text = ex.Message; }
        }
        rename.Click += async (_, _) => await Edit(false);
        move.Click += async (_, _) => await Edit(true);
        delete.Click += async (_, _) => await Delete();
        copy.Click += async (_, _) => { if (Selected() is { } q && Clipboard != null) await Clipboard.SetTextAsync(q.Sql); };
        close.Click += (_, _) => Close(null);
        open.Click += (_, _) => Choose(false, true);
        insert.Click += (_, _) => Choose(false, false);
        run.Click += (_, _) => Choose(true, false);
        search.TextChanged += (_, _) => Refresh();
        filter.SelectionChanged += (_, _) => Refresh();
        tree.SelectionChanged += (_, _) => ShowSelection();
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(null); }
            else if (e.Key == Key.Enter) { e.Handled = true; Choose(e.KeyModifiers.HasFlag(KeyModifiers.Control), false); }
            else if (e.Key == Key.F2) { e.Handled = true; await Edit(false); }
            else if (e.Key == Key.Delete && tree.IsKeyboardFocusWithin) { e.Handled = true; await Delete(); }
        }, RoutingStrategies.Tunnel);
        Refresh();
        Opened += (_, _) => search.Focus();
    }
}