using System.Data.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace RowPeek;

internal sealed partial class MainWindow : Window
{
    /// One saved connection: its explorer node, open connection and the operation currently running on it.
    private sealed class Session(Profile profile)
    {
        public Profile Profile { get; set; } = profile;
        public DbConnection? Database { get; set; }
        public CancellationTokenSource? Operation { get; set; }
        public Func<string>? Status { get; set; }
        public TreeViewItem Node { get; } = new();
        public int Consoles { get; set; }
        public bool Busy => Operation != null;
    }

    private sealed record SchemaNode(Session Session, string Schema);
    private sealed record TableNode(Session Session, TableName Table);
    private sealed record Document(Session Session, TableName? Table);

    private readonly List<Session> sessions = [];
    private readonly TabControl tabs = new() { Classes = { "documents" } };
    private readonly Button addProfile = ButtonIcons.Tool("New connection", ButtonIcons.New);
    private readonly Button refreshTree = ButtonIcons.Tool("Refresh", ButtonIcons.Refresh);
    private readonly Button connectToggle = ButtonIcons.Tool("Connect", ButtonIcons.Connect);
    private readonly Button editProfile = ButtonIcons.Tool("Edit profile", ButtonIcons.Edit);
    private readonly Button deleteProfile = ButtonIcons.Tool("Delete profile", ButtonIcons.Delete);
    private readonly Button console = ButtonIcons.Tool("Open SQL console", ButtonIcons.Terminal);
    private Session? current;

    public MainWindow()
    {
        InitializeComponent();
        ButtonIcons.Set(settingsButton, ButtonIcons.Settings);
        ButtonIcons.Set(backToWorkspace, ButtonIcons.Back);
        ButtonIcons.Set(cancel, ButtonIcons.Stop);
        foreach (var tool in new Control[] { addProfile, ButtonIcons.Separator(), connectToggle, refreshTree, console,
                     ButtonIcons.Separator(), editProfile, deleteProfile })
            explorerTools.Children.Add(tool);
        documents.Content = tabs;
        ConfigureSettings();

        addProfile.Click += async (_, _) => await Edit(null);
        treeHintAdd.Click += async (_, _) => await Edit(null);
        connectToggle.Click += async (_, _) => { if (current != null) await Toggle(current); };
        refreshTree.Click += async (_, _) => { if (current != null) await RefreshTree(current); };
        editProfile.Click += async (_, _) => { if (current != null) await Edit(current); };
        deleteProfile.Click += async (_, _) => { if (current != null) await Delete(current); };
        console.Click += (_, _) => { if (current != null) NewConsole(current, ActiveTable(current)); };
        cancel.Click += (_, _) => current?.Operation?.Cancel();

        tree.SelectionChanged += (_, _) => { if (SessionOf(tree.SelectedItem) is { } s) Select(s); };
        tree.DoubleTapped += async (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<TreeViewItem>(true) is { } item) await Activate(item, true);
        };
        tree.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && tree.SelectedItem is TreeViewItem item) { e.Handled = true; await Activate(item, false); }
        };
        tree.ContextRequested += (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<TreeViewItem>(true) is { } item)
            {
                tree.SelectedItem = item;
                tree.ContextMenu = ContextMenuFor(item);
            }
            else tree.ContextMenu = null;
        };
        tabs.SelectionChanged += (_, _) =>
        {
            if (tabs.SelectedItem is TabItem { Tag: Document d } && d.Session != current) Select(d.Session);
            else UpdateChrome();
        };
        KeyDown += (_, e) =>
        {
            if (settingsPage.IsVisible && e.Key == Key.Escape && !language.IsDropDownOpen && !densityMode.IsDropDownOpen && !themeMode.IsDropDownOpen)
            { e.Handled = true; ShowWorkspace(); }
            else if (e.Key == Key.W && e.KeyModifiers.HasFlag(KeyModifiers.Control) && tabs.SelectedItem is TabItem tab)
            { e.Handled = true; CloseTab(tab); }
        };
        Closing += (_, e) => { if (sessions.Any(s => Pending(s))) e.Cancel = true; };
        Closed += (_, _) =>
        {
            foreach (var s in sessions) { s.Operation?.Cancel(); s.Database?.Dispose(); }
        };

        try { foreach (var p in ProfileStore.Load()) AddSession(p); }
        catch (Exception ex) { status.Text = ex.Message; }
        if (sessions.Count > 0) tree.SelectedItem = sessions[0].Node;
        UpdateChrome();
    }

    // ---------- settings ----------

    private void ConfigureSettings()
    {
        void Fill()
        {
            language.ItemsSource = Lang.Languages.Select(x => x.Label).ToArray();
            language.SelectedIndex = Array.FindIndex(Lang.Languages, x => x.Code == Lang.Current);
            densityMode.ItemsSource = new[] { Lang.T("Comfortable"), Lang.T("Compact") };
            densityMode.SelectedIndex = UiSettings.Compact ? 1 : 0;
            themeMode.ItemsSource = AppTheme.Variants.Select(v => Lang.T(v.Label)).ToArray();
            themeMode.SelectedIndex = Math.Max(0, Array.FindIndex(AppTheme.Variants, v => v.Code == UiSettings.Theme));
        }
        settingsButton.Click += (_, _) =>
        {
            Fill();
            settingsFeedback.Text = "";
            workspace.IsVisible = settingsButton.IsVisible = false;
            settingsPage.IsVisible = true;
            backToWorkspace.Focus();
        };
        backToWorkspace.Click += (_, _) => ShowWorkspace();
        saveSettings.Click += (_, _) =>
        {
            try
            {
                Lang.Save(Lang.Languages[language.SelectedIndex].Code);
                UiSettings.SaveDensity(densityMode.SelectedIndex == 1 ? "compact" : "comfortable");
                UiSettings.SaveTheme(AppTheme.Variants[Math.Max(0, themeMode.SelectedIndex)].Code);
                AppTheme.Apply(Application.Current!, UiSettings.Theme);
                Fill();
                settingsFeedback.Text = Lang.T("Settings saved.");
            }
            catch (Exception ex) { settingsFeedback.Text = ex.Message; }
        };
    }

    private void ShowWorkspace()
    {
        settingsPage.IsVisible = false;
        workspace.IsVisible = settingsButton.IsVisible = true;
        settingsButton.Focus();
    }

    // ---------- explorer ----------

    private Session AddSession(Profile profile)
    {
        var s = new Session(profile);
        s.Node.Tag = s;
        UpdateNode(s);
        sessions.Add(s);
        tree.Items.Add(s.Node);
        return s;
    }

    private static Session? SessionOf(object? item) => (item as TreeViewItem)?.Tag switch
    {
        Session s => s, SchemaNode n => n.Session, TableNode t => t.Session, _ => null
    };

    private void Select(Session s)
    {
        current = s;
        UpdateChrome();
    }

    private async Task Activate(TreeViewItem item, bool fromDoubleClick)
    {
        switch (item.Tag)
        {
            case TableNode t: await OpenTable(t.Session, t.Table); break;
            case Session s when s.Database == null: await Connect(s); break;
            default: if (!fromDoubleClick) item.IsExpanded = !item.IsExpanded; break;
        }
    }

    private ContextMenu ContextMenuFor(TreeViewItem item)
    {
        var menu = new ContextMenu();
        MenuItem Add(string key, Func<Task> action, bool enabled = true)
        {
            var entry = new MenuItem { Header = Lang.T(key), IsEnabled = enabled };
            entry.Click += async (_, _) => await action();
            menu.Items.Add(entry);
            return entry;
        }
        var s = SessionOf(item)!;
        bool open = s.Database != null, idle = !s.Busy;
        if (item.Tag is TableNode t)
        {
            Add("Open table", () => OpenTable(s, t.Table), idle);
            Add("Open SQL console", () => { NewConsole(s, t.Table); return Task.CompletedTask; }, idle);
            return menu;
        }
        Add(open ? "Disconnect" : "Connect", () => Toggle(s), idle);
        Add("Refresh", () => RefreshTree(s), open && idle);
        Add("Open SQL console", () => { NewConsole(s, null); return Task.CompletedTask; }, open && idle);
        menu.Items.Add(new Separator());
        Add("Edit profile", () => Edit(s), idle);
        Add("Delete profile", () => Delete(s), idle);
        return menu;
    }

    private void UpdateNode(Session s)
    {
        var p = s.Profile;
        var icon = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        icon.Children.Add(ButtonIcons.Themed(ButtonIcons.Database, $"Engine.{p.Engine}", 15));
        if (s.Database != null)
            icon.Children.Add(new Avalonia.Controls.Shapes.Ellipse
            {
                Width = 7, Height = 7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom
            }.Res(Avalonia.Controls.Shapes.Shape.FillProperty, "Status.Connected"));
        var detail = p.Engine == Engine.SQLite ? Path.GetFileName(p.Database) : $"{p.Host}:{p.Port}";
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines!.Add(new Run(p.Name));
        text.Inlines.Add(new Run("  " + detail) { FontSize = 12 }.Res(TextElement.ForegroundProperty, "Text.Muted"));
        s.Node.Header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { icon, text } };
        ToolTip.SetTip(s.Node, $"{p.Engine} · {p.User}@{p.Endpoint}");
    }

    private static Control NodeHeader(string path, string colorKey, string text, string? detail = null)
    {
        var glyph = ButtonIcons.Themed(path, colorKey);
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        label.Inlines!.Add(new Run(text));
        if (detail != null) label.Inlines.Add(new Run("  " + detail) { FontSize = 12 }.Res(TextElement.ForegroundProperty, "Text.Muted"));
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { glyph, label } };
    }

    private void FillTree(Session s, List<TableName> tables)
    {
        s.Node.Items.Clear();
        foreach (var group in tables.GroupBy(t => t.Schema))
        {
            var schema = new TreeViewItem
            {
                Tag = new SchemaNode(s, group.Key),
                Header = NodeHeader(ButtonIcons.Schema, "Icon.Schema", group.Key, group.Count().ToString())
            };
            foreach (var table in group)
                schema.Items.Add(new TreeViewItem { Tag = new TableNode(s, table), Header = NodeHeader(ButtonIcons.Table, "Icon.Table", table.Table) });
            s.Node.Items.Add(schema);
        }
        if (s.Node.Items.Count == 1 && s.Node.Items[0] is TreeViewItem only) only.IsExpanded = true;
        if (tables.Count == 0)
            s.Node.Items.Add(new TreeViewItem { IsEnabled = false, Header = new TextBlock { Text = Lang.T("This database has no tables."), Classes = { "muted" } } });
        s.Node.IsExpanded = true;
    }

    // ---------- operations ----------

    /// Runs one database operation for a session; operations of other sessions keep running independently.
    private async Task Work(Session s, Func<CancellationToken, Task> action)
    {
        if (s.Busy) { s.Status = () => $"{s.Profile.Name} · {Lang.T("Another operation is still running.")}"; UpdateChrome(); return; }
        using var source = new CancellationTokenSource();
        s.Operation = source;
        s.Status = () => $"{s.Profile.Name} · {Lang.T("Running…")}";
        SetBusy(s, true);
        try
        {
            await action(source.Token);
            s.Status = null;
        }
        catch (Exception ex)
        {
            bool cancelled = source.IsCancellationRequested || ex is OperationCanceledException;
            string message = ex.Message;
            s.Status = () => $"{s.Profile.Name} · {(cancelled ? Lang.T("Cancelled") : message)}";
        }
        finally
        {
            s.Operation = null;
            SetBusy(s, false);
        }
    }

    private void SetBusy(Session s, bool busy)
    {
        foreach (var tab in tabs.Items.OfType<TabItem>())
            if (tab.Tag is Document d && d.Session == s && tab.Content is Control page) page.IsEnabled = !busy;
        UpdateChrome();
    }

    private Task Toggle(Session s) => s.Database == null ? Connect(s) : Disconnect(s);

    private Task Connect(Session s) => Work(s, async token =>
    {
        var p = s.Profile;
        while (true)
        {
            var db = p.CreateConnection();
            try
            {
                await db.OpenAsync(token);
                var tables = await p.Tables(db, token);
                s.Database = db;
                FillTree(s, tables);
                UpdateNode(s);
                return;
            }
            catch (Exception ex) when (Profile.IsAuthFailure(ex))
            {
                db.Dispose();
                var password = await Dialogs.AskPassword(this, p, ex.Message);
                if (password == null) throw new OperationCanceledException();
                p.Password = password;
            }
            catch { db.Dispose(); throw; }
        }
    });

    private Task Disconnect(Session s)
    {
        if (s.Busy || Pending(s)) return Task.CompletedTask;
        CloseSession(s);
        UpdateChrome();
        return Task.CompletedTask;
    }

    /// Closes the session's documents and connection; callers check Pending first.
    private void CloseSession(Session s)
    {
        foreach (var tab in tabs.Items.OfType<TabItem>().Where(t => t.Tag is Document d && d.Session == s).ToList())
            tabs.Items.Remove(tab);
        s.Database?.Dispose();
        s.Database = null;
        s.Status = null;
        s.Node.Items.Clear();
        UpdateNode(s);
    }

    private Task RefreshTree(Session s) => s.Database is not { } db ? Task.CompletedTask
        : Work(s, async token => FillTree(s, await s.Profile.Tables(db, token)));

    private bool Pending(Session s)
    {
        var dirty = tabs.Items.OfType<TabItem>().FirstOrDefault(t => t.Tag is Document d && d.Session == s && t.Content is DataPage { HasChanges: true });
        if (dirty == null) return false;
        tabs.SelectedItem = dirty;
        s.Status = () => $"{s.Profile.Name} · {Lang.T("Save or discard your changes first.")}";
        UpdateChrome();
        return true;
    }

    private async Task Edit(Session? s)
    {
        if (s != null && (s.Busy || Pending(s))) return;
        var p = await new ProfileDialog(s?.Profile).ShowDialog<Profile?>(this);
        if (p == null) return;
        try
        {
            ProfileStore.Save(p);
            if (s == null) s = AddSession(p);
            else
            {
                CloseSession(s);
                s.Profile = p;
                UpdateNode(s);
            }
            tree.SelectedItem = s.Node;
            Select(s);
        }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    private async Task Delete(Session s)
    {
        if (s.Busy || Pending(s)) return;
        if (!await Dialogs.Confirm(this, Lang.T("Delete profile"),
                Lang.T("Delete the connection profile \"{0}\"? The database itself is not changed.", s.Profile.Name), "Delete", true))
            return;
        try
        {
            ProfileStore.Delete(s.Profile.Id);
            CloseSession(s);
            sessions.Remove(s);
            tree.Items.Remove(s.Node);
            current = null;
            if (sessions.Count > 0) tree.SelectedItem = sessions[0].Node;
            UpdateChrome();
        }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    // ---------- documents ----------

    /// The table of the selected document when it belongs to the session, used as SQL console context.
    private TableName? ActiveTable(Session s) =>
        tabs.SelectedItem is TabItem { Tag: Document { Table: { } table } d } && d.Session == s ? table : null;

    private async Task OpenTable(Session s, TableName name)
    {
        if (s.Database is not { } db) return;
        foreach (var item in tabs.Items.OfType<TabItem>())
            if (item.Tag is Document d && d.Session == s && Equals(d.Table, name)) { tabs.SelectedItem = item; return; }
        await Work(s, async token =>
        {
            var page = new DataPage(s.Profile, db, name, job => Work(s, job), () => NewConsole(s, name));
            var tab = AddTab(s, name, page);
            page.IsEnabled = false;
            try { await page.Load(0, token); }
            catch { tabs.Items.Remove(tab); throw; }
        });
    }

    private void NewConsole(Session s, TableName? table)
    {
        if (s.Database is not { } db || s.Busy) return;
        AddTab(s, null, new ConsolePage(s.Profile, db, table, job => Work(s, job)));
    }

    private TabItem AddTab(Session s, TableName? table, Control page)
    {
        string title = table?.Table ?? (s.Consoles++ == 0 ? "console" : $"console_{s.Consoles - 1}");
        var close = new Button { Content = "", Classes = { "tabClose" } };
        ButtonIcons.Set(close, "M7,7 L17,17 M17,7 L7,17");
        close.Bind(ToolTip.TipProperty, Lang.Label("Close tab"));
        var icon = table == null ? ButtonIcons.Themed(ButtonIcons.Terminal, "Icon.Console") : ButtonIcons.Themed(ButtonIcons.Table, "Icon.Table");
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines!.Add(new Run(title));
        text.Inlines.Add(new Run($" [@{s.Profile.Name}]").Res(TextElement.ForegroundProperty, "Text.Secondary"));
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 7 };
        header.Children.Add(icon);
        Grid.SetColumn(text, 1); header.Children.Add(text);
        Grid.SetColumn(close, 2); header.Children.Add(close);
        var tab = new TabItem { Tag = new Document(s, table), Content = page, Header = header };
        ToolTip.SetTip(tab, table == null ? $"{s.Profile.Name} · SQL" : $"{s.Profile.Name} · {table.Schema}.{table.Table}");
        close.Click += (_, _) => CloseTab(tab);
        tab.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Middle) CloseTab(tab); };
        tabs.Items.Add(tab);
        tabs.SelectedItem = tab;
        UpdateChrome();
        return tab;
    }

    private void CloseTab(TabItem tab)
    {
        if (tab.Tag is not Document d || d.Session.Busy && tab.Content is Control { IsEnabled: false }) return;
        if (tab.Content is DataPage { HasChanges: true })
        {
            d.Session.Status = () => $"{d.Session.Profile.Name} · {Lang.T("Save or discard your changes first.")}";
            UpdateChrome();
            return;
        }
        int index = tabs.Items.IndexOf(tab);
        tabs.Items.Remove(tab);
        if (tabs.ItemCount > 0) tabs.SelectedIndex = Math.Min(index, tabs.ItemCount - 1);
        UpdateChrome();
    }

    // ---------- chrome ----------

    private void UpdateChrome()
    {
        var s = current;
        bool open = s?.Database != null, idle = s is { Busy: false };
        editProfile.IsEnabled = deleteProfile.IsEnabled = idle;
        connectToggle.IsEnabled = idle;
        ButtonIcons.Set(connectToggle, open ? ButtonIcons.Disconnect : ButtonIcons.Connect);
        connectToggle.Bind(ToolTip.TipProperty, Lang.Label(open ? "Disconnect" : "Connect"));
        refreshTree.IsEnabled = console.IsEnabled = open && idle;
        treeHint.IsVisible = sessions.Count == 0;
        hintPanel.IsVisible = tabs.ItemCount == 0;
        hint.Bind(TextBlock.TextProperty, Lang.Label(open ? "Open a table or an SQL console." : "Create or open a connection."));
        workspaceTitle.Bind(TextBlock.TextProperty, Lang.Live(() => s?.Profile.Name ?? Lang.T("Workspace")));
        signal.Res(Avalonia.Controls.Shapes.Shape.FillProperty, open ? "Status.Connected" : "Status.Idle");
        cancel.IsVisible = s?.Busy == true;
        status.Bind(TextBlock.TextProperty, Lang.Live(() => s == null ? Lang.T("No connection")
            : s.Status?.Invoke() ?? $"{s.Profile.Name} · {s.Profile.Endpoint} · {(open ? Lang.T("Connected") : Lang.T("Disconnected"))}"));
    }
}

internal sealed record TableName(string Schema, string Table);
