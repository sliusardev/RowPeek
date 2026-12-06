using System.Collections.ObjectModel;
using System.Data.Common;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace RowPeek;

internal sealed partial class MainWindow : Window
{
    private sealed class Session(Profile profile)
    {
        public Profile Profile { get; } = profile;
        public DbConnection? Database { get; set; }
        public List<TreeViewItem> Schemas { get; } = [];
        public TabControl Tabs { get; } = new() { TabStripPlacement = Dock.Right };
    }

    private readonly ObservableCollection<Profile> saved = [];
    private readonly Dictionary<Guid, Session> sessions = [];
    private Session? current;
    private CancellationTokenSource? operation;

    public MainWindow()
    {
        InitializeComponent();
        ButtonIcons.Set(backToWorkspace, ButtonIcons.Back);
        ButtonIcons.Set(settingsButton, ButtonIcons.Settings);

        ButtonIcons.Set(console, ButtonIcons.Terminal);
        ButtonIcons.Set(cancel, ButtonIcons.Stop);
        ButtonIcons.Set(saveSettings, ButtonIcons.Save);
        profiles.ItemsSource = saved;
        language.ItemsSource = Lang.Languages.Select(x => x.Label).ToArray();
        void FillDensity()
        {
            densityMode.ItemsSource = new[] { Lang.T("Comfortable"), Lang.T("Compact") };
            densityMode.SelectedIndex = UiSettings.Compact ? 1 : 0;
        }

        settingsButton.Click += (_, _) =>
        {
            language.SelectedIndex = Array.FindIndex(Lang.Languages, x => x.Code == Lang.Current);
            FillDensity();
            settingsFeedback.Text = "";
            workspace.IsVisible = settingsButton.IsVisible = false;
            settingsPage.IsVisible = true;
            backToWorkspace.Focus();
        };
        void ShowWorkspace()
        {
            settingsPage.IsVisible = false;
            workspace.IsVisible = settingsButton.IsVisible = true;
            settingsButton.Focus();
        }
        backToWorkspace.Click += (_, _) => ShowWorkspace();
        KeyDown += (_, e) =>
        {
            if (settingsPage.IsVisible && e.Key == Key.Escape && !language.IsDropDownOpen && !densityMode.IsDropDownOpen)
            {
                e.Handled = true;
                ShowWorkspace();
            }
        };
        saveSettings.Click += (_, _) =>
        {
            try
            {
                var code = Lang.Languages[language.SelectedIndex].Code;
                Lang.Save(code);
                UiSettings.SaveDensity(densityMode.SelectedIndex == 1 ? "compact" : "comfortable");
                FillDensity();

                settingsFeedback.Text = Lang.T("Settings saved.");
            }
            catch (Exception ex) { settingsFeedback.Text = ex.Message; }
        };
        try { foreach (var p in ProfileStore.Load()) saved.Add(p); }
        catch (Exception ex) { status.Text = ex.Message; }
        addProfile.Click += async (_, _) => await Edit(null);
        profiles.SelectionChanged += (_, _) => Activate(profiles.SelectedItem as Profile);
        profiles.DoubleTapped += async (_, _) => { if (profiles.SelectedItem is Profile p) await OpenOrClose(p); };
        profiles.AddHandler(Button.ClickEvent, async (_, e) =>
        {
            if (e.Source is not Button { Tag: string action, DataContext: Profile profile }) return;
            e.Handled = true;
            if (action == "edit") await Edit(profile);
            else if (action == "open") await OpenOrClose(profile);
        });
        profiles.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(profiles).Properties.IsRightButtonPressed) return;
            if (e.Source is Avalonia.Visual source &&
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is Profile profile)
            {
                profiles.SelectedItem = profile;
                profileConnectItem.Header = Lang.T((sessions.GetValueOrDefault(profile.Id)?.Database) == null ? "Connect" : "Disconnect");
            }
        };
        profileConnectItem.Click += async (_, _) => { if (profiles.SelectedItem is Profile p) await OpenOrClose(p); };
        profileEditItem.Click += async (_, _) => { if (profiles.SelectedItem is Profile p) await Edit(p); };
        tree.Tapped += async (_, e) =>
        {
            if (e.Source is Avalonia.Visual source &&
                source.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.Tag is TableName name)
                await Work(token => OpenTable(name, token));
        };
        tree.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await OpenSelection(); } };
        console.Click += (_, _) => NewConsole();
        cancel.Click += (_, _) => operation?.Cancel();
        Closing += (_, e) => { if (sessions.Values.Any(Pending)) e.Cancel = true; };
        Closed += (_, _) =>
        {
            operation?.Cancel();
            foreach (var s in sessions.Values) s.Database?.Dispose();
        };
        if (saved.Count > 0) profiles.SelectedIndex = 0;
    }

    private async Task OpenOrClose(Profile profile)
    {
        if (current?.Profile.Id != profile.Id) Activate(profile);
        if (current == null) return;
        if (current.Database == null) await Work(Open);
        else
        {
            if (Pending(current)) return;
            var p = current.Profile;
            current.Database.Dispose();
            sessions.Remove(p.Id);
            Activate(p);
        }
    }

    private bool Pending(Session s)
    {
        if (!s.Tabs.Items.OfType<TabItem>().Any(tab => tab.Content is DataPage { HasChanges: true })) return false;
        status.Text = s.Profile.Name + " · " + Lang.T("Save or discard your changes first.");
        return true;
    }

    private async Task Edit(Profile? original)
    {
        if (original != null && current != null && Pending(current)) return;
        var p = await new ProfileDialog(original).ShowDialog<Profile?>(this);
        if (p == null) return;
        try
        {
            ProfileStore.Save(p);
            if (original != null)
            {
                if (sessions.Remove(original.Id, out var prior)) prior.Database?.Dispose();
                saved[saved.IndexOf(original)] = p;
            }
            else saved.Add(p);
            profiles.SelectedItem = p;
            Activate(p);
        }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    private void Activate(Profile? p)
    {
        tree.Items.Clear();
        documents.Content = null;
        current = null;
        if (p != null)
        {
            if (!sessions.TryGetValue(p.Id, out var session)) sessions.Add(p.Id, session = new Session(p));
            current = session;
            foreach (var schema in session.Schemas) tree.Items.Add(schema);
            documents.Content = session.Tabs;
        }
        bool open = current?.Database != null;
        console.IsEnabled = open && operation == null;
        treeHint.IsVisible = tree.Items.Count == 0;
        treeHint.Bind(TextBlock.TextProperty, Lang.Label(open ? "This database has no tables." : "Open a connection to browse schemas."));
        workspaceTitle.Bind(TextBlock.TextProperty, Lang.Live(() => p?.Name ?? Lang.T("Workspace")));
        paneTitle.Bind(TextBlock.TextProperty, Lang.Live(() => p == null ? Lang.T("Data browser") : $"{p.Name} · {p.Engine}"));
        hint.IsVisible = current?.Tabs.Items.Count is null or 0;
        hint.Bind(TextBlock.TextProperty, Lang.Label(open ? "Open a table or an SQL console." : "Create or open a connection."));
        signal.Fill = Brush.Parse(open ? "#62B6F7" : "#8B97A4");
        status.Bind(TextBlock.TextProperty, Lang.Live(() => p == null ? Lang.T("No connection") : $"{p.Name} · {p.Endpoint} · {(open ? Lang.T("Connected") : Lang.T("Disconnected"))}"));
    }

    private async Task Work(Func<CancellationToken, Task> action)
    {
        if (operation != null || current == null) return;
        using var source = new CancellationTokenSource();
        operation = source;
        form.IsEnabled = tree.IsEnabled = documents.IsEnabled = console.IsEnabled = false;
        cancel.IsVisible = true;
        status.Bind(TextBlock.TextProperty, Lang.Live(() => current!.Profile.Name + " · " + Lang.T("Running…")));
        try
        {
            await action(source.Token);
            status.Text = $"{current.Profile.Name} · {current.Profile.Endpoint}";
        }
        catch (Exception ex)
        {
            var name = current.Profile.Name;
            var cancelled = source.IsCancellationRequested;
            status.Bind(TextBlock.TextProperty, Lang.Live(() => $"{name} · {(cancelled ? Lang.T("Cancelled") : ex.Message)}"));
        }
        finally
        {
            operation = null;
            form.IsEnabled = tree.IsEnabled = documents.IsEnabled = true;
            console.IsEnabled = current.Database != null;
            cancel.IsVisible = false;
        }
    }

    private async Task Open(CancellationToken token)
    {
        var s = current!;
        var p = s.Profile;
        var db = p.CreateConnection();
        try
        {
            await db.OpenAsync(token);
            using var command = db.CreateCommand();
            command.CommandText = p.TablesQuery;
            using var reader = await command.ExecuteReaderAsync(token);
            var schemas = new Dictionary<string, TreeViewItem>();
            while (await reader.ReadAsync(token))
            {
                string schema = reader.GetString(0), table = reader.GetString(1);
                if (p.Engine == Engine.MySQL && p.Database.Length > 0 && schema != p.Database) continue;
                if (!schemas.TryGetValue(schema, out var node))
                    schemas[schema] = node = new TreeViewItem { Header = NodeHeader(schema, false) };
                node.Items.Add(new TreeViewItem { Header = NodeHeader(table, true), Tag = new TableName(schema, table) });
            }
            s.Schemas.AddRange(schemas.Values);
        }
        catch { db.Dispose(); throw; }
        s.Database = db;
        Activate(p);
        if (s.Schemas.FirstOrDefault() is { } first && first.Items[0] is TreeViewItem { Tag: TableName tableName })
        {
            first.IsExpanded = true;
            await OpenTable(tableName, token);
        }
    }

    private static StackPanel NodeHeader(string text, bool table)
    {
        var icon = new PathIcon { Width = 13, Height = 13,
            Foreground = Brush.Parse(table ? "#7FB5DF" : "#D4B37A"),
            Data = Geometry.Parse(table ? "M0,1 H16 V15 H0 Z M2,3 V6 H14 V3 Z M2,8 V13 H5 V8 Z M7,8 V13 H14 V8 Z" :
                "M1,3 Q8,-1 15,3 V13 Q8,18 1,13 Z M3,5 V7 Q8,10 13,7 V5 Q8,8 3,5 Z M3,9 V12 Q8,15 13,12 V9 Q8,12 3,9 Z") };
        return new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
            Children = { icon, new TextBlock { Text = text, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center } } };
    }

    private Task OpenSelection() => tree.SelectedItem is TreeViewItem { Tag: TableName name }
        ? Work(token => OpenTable(name, token)) : Task.CompletedTask;

    private async Task OpenTable(TableName name, CancellationToken token)
    {
        var s = current!;
        foreach (var item in s.Tabs.Items.OfType<TabItem>())
            if (Equals(item.Tag, name)) { s.Tabs.SelectedItem = item; return; }
        var page = new DataPage(s.Profile, s.Database!, name, Work);
        AddTab(name.Table, name, page);
        try { await page.Load(0, token); }
        catch
        {
            if (s.Tabs.SelectedItem is TabItem failed && failed.Content == page) s.Tabs.Items.Remove(failed);
            hint.IsVisible = s.Tabs.Items.Count == 0;
            throw;
        }
    }

    private void NewConsole()
    {
        if (current?.Database == null) return;
        TableName? activeTable = current.Tabs.SelectedItem is TabItem { Tag: TableName name } ? name : null;
        AddTab(activeTable == null ? "SQL" : $"SQL · {activeTable.Table}", null,
            new ConsolePage(current.Profile, current.Database, activeTable, Work));
    }

    private void AddTab(string title, TableName? name, Control page)
    {
        var tabs = current!.Tabs;
        var close = new Button { Content = "×", Classes = { "tabClose" } };
        close.Bind(ToolTip.TipProperty, Lang.Label("Close tab"));
        var icon = new PathIcon
        {
            Width = 14,
            Height = 14,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Foreground = Brush.Parse("#B7C2CC"),
            Data = Geometry.Parse(name == null
                ? "M2,3 H14 V15 H2 Z M5,1 H17 V12"
                : "M1,2 H17 V16 H1 Z M1,7 H17 M6,2 V16 M12,2 V16")
        };
        var text = new TextBlock
        {
            Text = title,
            FontSize = 13,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var header = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto"),
            ColumnSpacing = 8,
            MinWidth = 228
        };
        header.Children.Add(icon);
        header.Children.Add(text);
        Grid.SetColumn(text, 1);
        header.Children.Add(close);
        Grid.SetColumn(close, 2);
        var tab = new TabItem { Tag = name, Content = page, Header = header };
        ToolTip.SetTip(tab, name == null ? current.Profile.Name : $"{current.Profile.Name} · {name.Schema}.{name.Table}");
        close.Click += (_, _) =>
        {
            if (page is DataPage { HasChanges: true }) { status.Text = Lang.T("Save or discard your changes first."); return; }
            tabs.Items.Remove(tab);
            if (tabs.Items.Count > 0 && tabs.SelectedIndex < 0) tabs.SelectedIndex = 0;
            hint.IsVisible = tabs.Items.Count == 0;
        };
        tabs.Items.Add(tab);
        tabs.SelectedItem = tab;
        hint.IsVisible = false;
    }
}

internal sealed record TableName(string Schema, string Table);
