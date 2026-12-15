using System.Data.Common;
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace RowPeek;

internal sealed partial class MainWindow : Window
{
    /// One saved connection: its explorer node, open connection and the operation currently running on it.
    internal sealed class Session(Profile profile)
    {
        /// Updates the connect button on the session's tree row (shown on hover and for the current session).
        public Action? ShowNodeAction { get; set; }
        public Profile Profile { get; set; } = profile;
        public DbConnection? Database { get; set; }
        /// The SSH tunnel the connection (and import/export connections) go through, if the profile uses one.
        public SshTunnel? Tunnel { get; set; }
        private TaskCompletionSource? idle;
        public CancellationTokenSource? Operation
        {
            get;
            set
            {
                field = value;
                if (value != null) idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                else { idle?.TrySetResult(); idle = null; }
            }
        }
        public Func<string>? Status { get; set; }
        public string StatusTone { get; set; } = "Text.Secondary";
        public TreeViewItem Node { get; } = new();
        public Dictionary<string, Dictionary<string, int>> Counts { get; set; } = [];
        public int Consoles { get; set; }
        public bool Busy => Operation != null;
        public Task WhenIdle => idle?.Task ?? Task.CompletedTask;
        /// Column names of every table, read once for the explorer search and dropped when the tree is refreshed.
        public Dictionary<TableName, string[]>? ColumnNames { get; set; }
        public bool ReadingColumns { get; set; }
        /// Background imports/exports on their own connections; they do not make the session busy.
        public List<CancellationTokenSource> Jobs { get; } = [];
    }

    internal sealed record SchemaNode(Session Session, string Schema);
    internal sealed record TableNode(Session Session, TableName Table);
    internal sealed record Document(Session Session, TableName? Table);

    /// <summary>Below this window width the side panels shrink so the document keeps room.</summary>
    internal const double NarrowWindow = 1200;
    internal Func<Task<bool>>? confirmQuit;
    private bool quitting;
    internal readonly List<Session> sessions = [];
    internal readonly OperationLog log = new();
    internal readonly LogPanel logPanel;
    internal readonly TabControl tabs = new() { Classes = { "documents" } };
    private readonly Button addProfile = ButtonIcons.Tool("New connection", ButtonIcons.New);
    private readonly Button refreshTree = ButtonIcons.Tool("Refresh", ButtonIcons.Refresh);
    private readonly Button connectToggle = ButtonIcons.Tool("Connect", ButtonIcons.Connect);
    internal readonly Button connectionSettings = ButtonIcons.Tool("Connection settings", ButtonIcons.Gear);
    private readonly Button console = ButtonIcons.Tool("Open SQL console", ButtonIcons.Terminal);
    internal Session? current;

    private void SavedWarning(string message)
    {
        var operation = log.Start(Lang.T("Saved queries"), "");
        operation.Add(LogKind.Warning, message);
        operation.Finish(OperationState.Succeeded);
    }

    public MainWindow()
    {
        InitializeComponent();
        ConfigureTitleBar();
        SavedQueries.Default.Warning += SavedWarning;
        Closed += (_, _) => SavedQueries.Default.Warning -= SavedWarning;
        sessionSwitch.Click += (_, _) => ShowSessionMenu();
        ButtonIcons.Set(settingsButton, ButtonIcons.Settings);
        ButtonIcons.Set(backToWorkspace, ButtonIcons.Back);
        ButtonIcons.Set(cancel, ButtonIcons.Stop);
        // Deleting a profile lives in the context menu (and Delete) so it is not mistaken for a table action.
        foreach (var tool in new Control[] { addProfile, ButtonIcons.Separator(), connectToggle, connectionSettings, refreshTree, console })
            explorerTools.Children.Add(tool);
        documents.Content = tabs;
        logPanel = new LogPanel(log);
        logHost.Content = logPanel;
        void LayoutLog()
        {
            var row = documentArea.RowDefinitions[2];
            row.Height = logPanel.IsOpen ? new GridLength(UiSettings.LogHeight) : GridLength.Auto;
            // An open log keeps its list visible; the documents keep room for a toolbar and a few rows.
            row.MinHeight = logPanel.IsOpen ? 100 : 0;
            row.MaxHeight = logPanel.IsOpen ? Math.Max(100, documentArea.Bounds.Height - 160) : double.PositiveInfinity;
            documentArea.RowDefinitions[0].MinHeight = 160;
            logSplitter.IsVisible = logPanel.IsOpen;
        }
        documentArea.SizeChanged += (_, _) => LayoutLog();
        logPanel.OpenChanged += open => { UiSettings.SaveLog(open, UiSettings.LogHeight); LayoutLog(); };
        logSplitter.DragCompleted += (_, _) => UiSettings.SaveLog(true, documentArea.RowDefinitions[2].ActualHeight);
        LayoutLog();
        // Side panels keep the width they were dragged to; a narrow window lends part of it to the document
        // and gives it back when it grows again.
        ColumnDefinition? tabsColumn = null;
        void FitSides()
        {
            double width = Bounds.Width;
            double cap(double share, double min) => width is > 0 and < NarrowWindow ? Math.Max(min, width * share) : double.MaxValue;
            workspace.ColumnDefinitions[0].Width = new GridLength(Math.Min(UiSettings.ExplorerWidth, cap(0.22, 240)));
            if (tabsColumn != null) tabsColumn.Width = new GridLength(Math.Min(UiSettings.TabsWidth, cap(0.17, 150)));
        }
        FitSides();
        SizeChanged += (_, e) => { if (e.WidthChanged) FitSides(); };
        explorerSplitter.DragCompleted += (_, _) => UiSettings.SaveExplorerWidth(workspace.ColumnDefinitions[0].ActualWidth);
        tabs.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Grid>("PART_Layout") is not { } layout || e.NameScope.Find<GridSplitter>("PART_TabsSplitter") is not { } splitter) return;
            AttachPanes(e.NameScope);
            tabsColumn = layout.ColumnDefinitions[2];
            FitSides();
            // The empty-workspace hint is centred over the editor pane, not over the pane and the document list.
            if (e.NameScope.Find<Grid>("Panes") is { } panes)
                panes.SizeChanged += (_, _) => hintPanel.Margin = new Thickness(12, 0, 12 + Math.Max(0, layout.Bounds.Width - panes.Bounds.Width), 0);
            splitter.DragCompleted += (_, _) => UiSettings.SaveTabsWidth(layout.ColumnDefinitions[2].ActualWidth);
        };
        ConfigureSettings();
        ConfigureTreeSearch();
        // Row heights of the tree, the document list and the log follow the data density (styles in MainWindow.axaml).
        void Density() => Classes.Set("compact", UiSettings.Compact);
        Density();
        UiSettings.Changed += Density;
        Closed += (_, _) => UiSettings.Changed -= Density;

        addProfile.Click += async (_, _) => await Edit(null);
        treeHintAdd.Click += async (_, _) => await Edit(null);
        connectToggle.Click += async (_, _) => { if (current != null) await Toggle(current); };
        refreshTree.Click += async (_, _) => { if (current != null) await RefreshTree(current); };
        connectionSettings.Click += async (_, _) => { if (current != null) await Edit(current); };
        console.Click += (_, _) => { if (current != null) NewConsole(current, ActiveTable(current)); };
        cancel.Click += (_, _) => current?.Operation?.Cancel();

        tree.SelectionChanged += (_, _) => { if (SessionOf(tree.SelectedItem) is { } s) Select(s); UpdateScopeButton(); };
        // One click on a table's name opens it (the arrow beside it expands its columns); the first click of a
        // double click has already opened it.
        tree.Tapped += async (_, e) => { if (e.Source is Visual v) await OpenOnClick(v, e.KeyModifiers); };
        tree.DoubleTapped += async (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<TreeViewItem>(true) is { Tag: not TableNode } item) await Activate(item, true);
        };
        tree.KeyDown += async (_, e) =>
        {
            if (tree.SelectedItem is not TreeViewItem item) return;
            if (e.Key == Key.Enter) { e.Handled = true; await Activate(item, false); }
            else if (e.Key == Key.Delete && DeleteTarget(item) is { } tn)
            {
                e.Handled = true;
                await DropSelected(tn);
            }
            else if (item.Tag is Session s && e.Key == Key.F2) { e.Handled = true; await Edit(s); }
            else if (item.Tag is Session d && e.Key == Key.Delete) { e.Handled = true; await Delete(d); }
        };
        tree.ContextRequested += (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<TreeViewItem>(true) is { } item)
            {
                if (!tree.SelectedItems.Contains(item)) { tree.SelectedItems.Clear(); tree.SelectedItem = item; }
                tree.ContextMenu = ContextMenuFor(item);
            }
            else tree.ContextMenu = ConnectionActions(new ContextMenu());
        };
        tabs.SelectionChanged += (_, _) =>
        {
            if (arrangingTabs) return;
            ShowPages();
            if (tabs.SelectedItem is TabItem { Tag: Document d } && d.Session != current) Select(d.Session);
            else UpdateChrome();
        };
        KeyDown += (_, e) =>
        {
            if (settingsPage.IsVisible && e.Key == Key.Escape && !language.IsDropDownOpen && !densityMode.IsDropDownOpen && !themeMode.IsDropDownOpen)
            { e.Handled = true; ShowWorkspace(); }
            else if (e.Key is Key.OemBackslash or Key.OemPipe && e.KeyModifiers == KeyModifiers.Control && tabs.SelectedItem is TabItem active)
            { e.Handled = true; SplitTab(active, false); }
            else if (e.Key == Key.W && e.KeyModifiers.HasFlag(KeyModifiers.Control) && tabs.SelectedItem is TabItem tab)
            { e.Handled = true; CloseTab(tab); }
        };
        // Tunnel, so the editor and the focus navigation (which owns Tab) do not take these first.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || settingsPage.IsVisible) return;
            int step = e.Key switch
            {
                Key.Tab => e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1,
                Key.PageDown when e.KeyModifiers == KeyModifiers.Control => 1,
                Key.PageUp when e.KeyModifiers == KeyModifiers.Control => -1,
                _ => 0
            };
            if (step == 0) return;
            e.Handled = true;
            NextTab(step);
        }, RoutingStrategies.Tunnel);
        Closing += async (_, e) =>
        {
            if (sessions.Any(s => Pending(s))) { e.Cancel = true; return; }
            if (quitting || !sessions.Any(s => s.Jobs.Count > 0)) return;
            e.Cancel = true;
            var ask = confirmQuit ?? (() => Dialogs.Confirm(this, Lang.T("Quit"),
                Lang.T("An import or export is still running. Stop it and quit?"), "Stop and quit", true));
            if (!await ask()) return;
            quitting = true;
            foreach (var job in sessions.SelectMany(s => s.Jobs).ToList()) job.Cancel();
            Dispatcher.UIThread.Post(Close); // not re-entrantly from inside Closing
        };
        Closed += (_, _) =>
        {
            foreach (var s in sessions)
            {
                s.Operation?.Cancel();
                foreach (var job in s.Jobs.ToList()) job.Cancel();
                s.Database?.Dispose();
                CloseTunnel(s);
            }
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
            previewChanges.IsChecked = UiSettings.PreviewChanges;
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
                UiSettings.SavePreviewChanges(previewChanges.IsChecked == true);
                UiSettings.SaveTheme(AppTheme.Variants[Math.Max(0, themeMode.SelectedIndex)].Code);
                AppTheme.Apply(Application.Current!, UiSettings.Theme);
                Fill();
                settingsFeedback.Text = Lang.T("Settings saved.");
                settingsFeedback.Res(TextBlock.ForegroundProperty, "Text.Success");
            }
            catch (Exception ex)
            {
                settingsFeedback.Text = ex.Message;
                settingsFeedback.Res(TextBlock.ForegroundProperty, "Text.Error");
            }
        };
    }

    private void ShowWorkspace()
    {
        settingsPage.IsVisible = false;
        workspace.IsVisible = settingsButton.IsVisible = true;
        settingsButton.Focus();
    }

    // ---------- explorer ----------

    internal Session AddSession(Profile profile)
    {
        var s = new Session(profile);
        s.Node.Tag = s;
        UpdateNode(s);
        sessions.Add(s);
        tree.Items.Add(s.Node);
        treeSearchBox.IsVisible = true;
        if (TreeQuery.Length > 0 || SearchScope != null) ApplyTreeFilter();
        return s;
    }

    private static Session? SessionOf(object? item) => (item as TreeViewItem)?.Tag switch
    {
        Session s => s, SchemaNode n => n.Session, TableNode t => t.Session,
        ObjectNode o => o.Session, ObjectFolder g => g.Session, FolderNode f => f.Session, ColumnNode c => c.Session, KeyNode k => k.Session, _ => null
    };

    private void Select(Session s)
    {
        current = s;
        foreach (var other in sessions) other.ShowNodeAction?.Invoke();
        UpdateChrome();
    }

    /// On Windows and macOS the title bar is drawn by the app (the system keeps its window buttons), so the
    /// connection switcher sits in the caption instead of a second bar under it.
    private void ConfigureTitleBar()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.PreferSystemChrome;
            ExtendClientAreaTitleBarHeightHint = 40;
            // Room for the system buttons: right on Windows, left on macOS.
            titleBar.Padding = OperatingSystem.IsMacOS() ? new Thickness(78, 0, 8, 0) : new Thickness(10, 0, 146, 0);
        }
        titleBar.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(titleBar).Properties.IsLeftButtonPressed || (e.Source as Visual)?.FindAncestorOfType<Button>(true) != null) return;
            if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else BeginMoveDrag(e);
        };
        // A maximized window reaches past the screen edges by this much; keep the content on screen.
        PropertyChanged += (_, e) => { if (e.Property == OffScreenMarginProperty) Padding = OffScreenMargin; };
    }

    /// The title bar's connection name opens the list of connections; picking one makes it current.
    internal ContextMenu SessionMenu()
    {
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var s in sessions)
        {
            var text = new TextBlock();
            text.Inlines!.Add(new Run(s.Profile.Name) { FontWeight = s == current ? FontWeight.SemiBold : FontWeight.Normal });
            text.Inlines.Add(new Run("  " + s.Profile.Endpoint) { FontSize = 11 }.Res(TextElement.ForegroundProperty, "Text.Muted"));
            var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7 }
                .Res(Avalonia.Controls.Shapes.Shape.FillProperty, s.Database != null ? "Status.Connected" : "Status.Idle");
            var item = new MenuItem { Header = text, Icon = dot };
            item.Click += (_, _) =>
            {
                tree.SelectedItems.Clear();
                tree.SelectedItem = s.Node;
                s.Node.BringIntoView();
                Select(s);
            };
            menu.Items.Add(item);
        }
        if (sessions.Count > 0) menu.Items.Add(new Separator());
        return ConnectionActions(menu);
    }

    private ContextMenu ConnectionActions(ContextMenu menu)
    {
        var add = new MenuItem { Header = Lang.T("New connection…") };
        add.Click += async (_, _) => await Edit(null);
        menu.Items.Add(add);
        var import = new MenuItem { Header = Lang.T("Import connections…") };
        import.Click += async (_, _) => await ImportConnections();
        menu.Items.Add(import);
        var export = new MenuItem { Header = Lang.T("Export connections…"), IsEnabled = sessions.Count > 0 };
        export.Click += async (_, _) => await ExportConnections();
        menu.Items.Add(export);
        return menu;
    }

    private void ShowSessionMenu()
    {
        var menu = SessionMenu();
        menu.Open(sessionSwitch);
    }

    /// "MySQL 8.0.36", "MariaDB 11.4.2", "PostgreSQL 16.2", "SQLite 3.46.1": the engine with the server's version.
    internal static string ServerLabel(Engine engine, string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return engine.ToString();
        int maria = version.IndexOf("-MariaDB", StringComparison.OrdinalIgnoreCase);
        if (maria > 0) return "MariaDB " + version[..maria].Replace("5.5.5-", "");
        int extra = version.IndexOfAny([' ', '(']);
        return $"{engine} {(extra > 0 ? version[..extra] : version)}";
    }

    /// A plain click on a table row's name or icon opens the table; Ctrl/Shift clicks only select, for multi-table actions.
    internal async Task OpenOnClick(Visual source, KeyModifiers modifiers)
    {
        if ((modifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Meta)) != 0) return;
        if (source.FindAncestorOfType<TreeViewItem>(true) is not { Tag: TableNode t } item) return;
        // Anywhere in the row's header (its name, icon or the presenter around them), not on the expander arrow.
        for (Visual? v = source; v != null && v != item; v = v.GetVisualParent())
            if (v == item.Header || v is Avalonia.Controls.Presenters.ContentPresenter { Name: "PART_HeaderPresenter" })
            {
                await OpenTable(t.Session, t.Table);
                return;
            }
    }

    private async Task Activate(TreeViewItem item, bool fromDoubleClick)
    {
        switch (item.Tag)
        {
            case ObjectNode o: await OpenObject(o.Session, o.Object); break;
            case TableNode t: await OpenTable(t.Session, t.Table); break;
            case ColumnNode c when fromDoubleClick: await OpenTable(c.Session, c.Table); break;
            case Session s when s.Database == null: await Connect(s); break;
            default: if (!fromDoubleClick) item.IsExpanded = !item.IsExpanded; break;
        }
    }

    internal ContextMenu ContextMenuFor(TreeViewItem item)
    {
        var menu = new ContextMenu();
        MenuItem AddText(string header, Func<Task> action, bool enabled)
        {
            var entry = new MenuItem { Header = header, IsEnabled = enabled };
            entry.Click += async (_, _) => await action();
            menu.Items.Add(entry);
            return entry;
        }
        MenuItem Add(string key, Func<Task> action, bool enabled = true) => AddText(Lang.T(key), action, enabled);
        var s = SessionOf(item)!;
        bool open = s.Database != null, idle = !s.Busy;
        if (item.Tag is ObjectFolder) return menu;
        if (item.Tag is ObjectNode node)
        {
            var o = node.Object;
            if (o.View) Add("Open", () => OpenObject(s, o), open && idle);
            Add("Show DDL", () => ShowDdl(s, o), open && idle);
            bool writable = !s.Profile.IsReadOnly(o.Schema);
            void Change(string key, Func<Task> action)
            {
                var entry = Add(key, action, open && idle && writable);
                if (!writable) ToolTip.SetTip(entry, Lang.T("Read-only"));
            }
            if (o.Kind == "materialized views")
                Change("Refresh materialized view", () => ChangeObject(s, o, SchemaObjects.RefreshSql(s.Profile, o)));
            if (o.Kind == "sequences") Change("Reset…", () => ResetSequence(s, o));
            Change(o.View ? "Drop view…" : "Drop…", () => ChangeObject(s, o, SchemaObjects.DropSql(s.Profile, o), true));
            return menu;
        }
        if (item.Tag is ColumnNode or KeyNode or FolderNode)
        {
            var (owner, name) = item.Tag switch
            {
                ColumnNode c => (c.Table, c.Column.Name),
                KeyNode k => (k.Table, k.Key.Name),
                FolderNode f => (f.Table, (string?)null),
                _ => throw new InvalidOperationException()
            };
            Add("Open table", () => OpenTable(s, owner), open && idle);
            if (name != null) Add("Copy name", () => CopyText(name), true);
            if (item.Tag is ColumnNode)
            {
                var names = tree.SelectedItems.OfType<TreeViewItem>().Select(i => i.Tag).OfType<ColumnNode>()
                    .Where(c => c.Table == owner).Select(c => c.Column.Name).ToList();
                if (names.Count > 1) AddText(Lang.T("Copy names ({0})", names.Count), () => CopyText(string.Join(", ", names)), true);
            }
            return menu;
        }
        if (item.Tag is TableNode t)
        {
            var selected = SelectedTables(s);
            if (!selected.Contains(t.Table)) selected = [t.Table];
            bool writable = !selected.Any(x => s.Profile.IsReadOnly(x.Schema));
            if (selected.Count == 1)
            {
                Add("Open table", () => OpenTable(s, t.Table), idle);
                Add("Edit structure…", () => OpenTable(s, t.Table, structure: true), idle);
                Add("Open SQL console", () => { NewConsole(s, t.Table); return Task.CompletedTask; }, idle);
                Add("Export table…", () => ExportTables(s, selected, null, false), idle);
                Add("Generate DDL to console", () => GenerateDdl(s, selected, null), idle);
                var csv = Add("Import CSV…", () => ImportCsv(s, t.Table), idle && writable);
                if (!writable) ToolTip.SetTip(csv, Lang.T("{0} is read-only.", t.Table.Schema));
                Add("Copy name", () => CopyText(t.Table.Table), true);
                menu.Items.Add(new Separator());
                Add("Empty table…", () => DropTables(s, selected, true), idle && writable);
                Add("Drop table…", () => DropTables(s, selected, false), idle && writable);
            }
            else
            {
                AddText(Lang.T("Export tables ({0})…", selected.Count), () => ExportTables(s, selected, null, false), idle);
                Add("Generate DDL to console", () => GenerateDdl(s, selected, null), idle);
                Add("Copy names", () => CopyText(string.Join(", ", selected.Select(x => x.Table))), true);
                menu.Items.Add(new Separator());
                AddText(Lang.T("Empty tables ({0})…", selected.Count), () => DropTables(s, selected, true), idle && writable);
                AddText(Lang.T("Drop tables ({0})…", selected.Count), () => DropTables(s, selected, false), idle && writable);
            }
            return menu;
        }
        if (item.Tag is SchemaNode n)
        {
            Add("Open SQL console", () => { NewConsole(s, null, schema: n.Schema); return Task.CompletedTask; }, open && idle);
            bool writable = !s.Profile.IsReadOnly(n.Schema);
            var create = Add("New table…", () => NewTable(s, n.Schema), open && idle && writable);
            if (!writable) ToolTip.SetTip(create, Lang.T("{0} is read-only.", n.Schema));
            Add("Search in this database", () => { SearchIn(n); return Task.CompletedTask; }, true);
            Add("Generate DDL to console", () => GenerateDdl(s, [], n.Schema), open && idle);
            Add("Compare with…", () => CompareSchemas(s, n.Schema), open && idle);
            Add("Copy name", () => CopyText(n.Schema), true);
            menu.Items.Add(new Separator());
            Add(NewSchemaKey(s), () => CreateSchema(s), open && idle && !s.Profile.ReadOnly);
            Add("Run SQL file…", () => ImportFile(s, n.Schema), open && idle && writable);
            Add("Export schema…", () => ExportTables(s, [], n.Schema, false), open && idle);
            menu.Items.Add(new Separator());
            Add("Empty all tables…", () => ClearSchema(s, n.Schema, true), open && idle && writable);
            Add("Drop all tables…", () => ClearSchema(s, n.Schema, false), open && idle && writable);
            Add("Drop schema…", () => DropSchema(s, n.Schema), open && idle && writable && !SchemaOps.IsProtected(s.Profile.Engine, n.Schema));
            menu.Items.Add(new Separator());
            Add("Database settings…", () => SchemaSettings(s, n.Schema), idle);
            Add("Refresh", () => RefreshTree(s), open && idle);
            return menu;
        }
        Add(open ? "Disconnect" : "Connect", () => Toggle(s), idle);
        Add("Refresh", () => RefreshTree(s), open && idle);
        Add("Open SQL console", () => { NewConsole(s, null); return Task.CompletedTask; }, open && idle);
        if (s.Profile.Engine != Engine.SQLite)
        {
            Add("Server sessions", () => OpenServer(s, false), open && idle);
            Add("Users and roles", () => OpenServer(s, true), open && idle);
        }
        Add("Saved queries…", async () =>
        {
            SavedQueriesWindow window;
            try { window = new SavedQueriesWindow(SavedQueries.Default, s.Profile); }
            catch (Exception ex) { status.Text = ex.Message; return; }
            if (await window.ShowDialog<SavedChoice?>(this) is not { } choice) return;
            if (!choice.NewConsole && tabs.SelectedItem is TabItem { Tag: Document doc, Content: ConsolePage page } && doc.Session == s)
                await page.UseSaved(choice);
            else if (NewConsole(s, null, source: choice.Query) is { } fresh && choice.Run)
                await fresh.RunSaved();
        }, open && idle);
        Add(NewSchemaKey(s), () => CreateSchema(s), open && idle && !s.Profile.ReadOnly);
        Add("Run SQL file…", () => ImportFile(s, null), open && idle && !s.Profile.ReadOnly);
        Add("Export database…", () => ExportTables(s, [], null, true), open && idle);
        menu.Items.Add(new Separator());
        Add("Connection settings…", () => Edit(s), idle);
        Add("Copy as URL", async () =>
        {
            await CopyText(ConnectionUrl.Format(s.Profile));
            if (s.Profile.Ssh != null) Warn(s, Lang.T("Copied. The SSH tunnel is not part of the URL."));
        });
        Add("Delete profile", () => Delete(s), idle);
        return menu;
    }

    private static string NewSchemaKey(Session s) => s.Profile.Engine switch
    {
        Engine.SQLite => "Attach database file…", Engine.MySQL => "New database…", _ => "New schema…"
    };

    /// Delete acts on the selected tables whenever the selection has any, even if a connection node is first.
    internal TableNode? DeleteTarget(TreeViewItem item) => item.Tag as TableNode
        ?? tree.SelectedItems.OfType<TreeViewItem>().Select(i => i.Tag).OfType<TableNode>().FirstOrDefault();

    internal List<TableName> SelectedTables(Session s) => tree.SelectedItems.OfType<TreeViewItem>()
        .Select(i => i.Tag).OfType<TableNode>().Where(t => t.Session == s).Select(t => t.Table).ToList();

    private List<TabItem> TabsOf(Session s, Func<TableName, bool> match) => tabs.Items.OfType<TabItem>()
        .Where(t => t.Tag is Document { Table: { } table } d && d.Session == s && match(table)).ToList();

    /// Re-reads the catalog and rebuilds the tree; tabs listed in <paramref name="closeIfGone"/> whose table no longer exists are reverted and closed.
    private async Task<(List<string> Schemas, List<TableName> Tables)> Refresh(Session s, CancellationToken token, IEnumerable<TabItem>? closeIfGone = null)
    {
        var (schemas, all) = await Catalog(s, token);
        FillTree(s, schemas, all);
        if (closeIfGone != null)
            foreach (var tab in closeIfGone.ToList())
                if (tab.Tag is Document { Table: { } t } && !all.Contains(t))
                {
                    if (tab.Content is DataPage page) page.Revert();
                    RemoveDocument(tab);
                }
        return (schemas, all);
    }

    /// Best-effort refresh after a failed operation, so the tree and tabs reflect what really happened.
    private async Task RefreshAfterFailure(Session s, IEnumerable<TabItem>? closeIfGone)
    {
        try { await Refresh(s, CancellationToken.None, closeIfGone); }
        catch { /* the original failure is what gets reported */ }
    }

    private static bool SameSchema(Engine engine, string a, string b) => SchemaOps.SameSchema(engine, a, b);

    internal async Task CreateSchema(Session s, Func<SchemaDialog, Task<string?>>? ask = null)
    {
        if (s.Database is not { } db || s.Busy || Blocked(s, null)) return;
        var dialog = SchemaDialog.Create(s.Profile);
        string? sql = await (ask ?? (d => d.Show(this)))(dialog);
        if (sql == null) return;
        string title = Lang.T(s.Profile.Engine == Engine.SQLite ? "Attach database file" : s.Profile.Engine == Engine.MySQL ? "New database" : "New schema");
        await Run(s, $"{title} @{s.Profile.Name}", async (op, token) =>
        {
            string? createdFile = null;
            try
            {
                // Off the UI thread: a path on an unreachable network share blocks for a long time.
                if (s.Profile.Engine == Engine.SQLite && dialog.file?.Text?.Trim() is { Length: > 0 } path &&
                    !await Task.Run(() => File.Exists(path)).WaitAsync(token))
                {
                    // Profiles open SQLite read-write without "create"; make the new file with a throwaway connection.
                    await Task.Run(() =>
                    {
                        using var fresh = new SqliteConnection(new SqliteConnectionStringBuilder
                            { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
                        fresh.Open();
                    }).WaitAsync(token);
                    createdFile = path;
                    op.Add(LogKind.Info, Lang.T("Created database file {0}", path));
                }
                await SchemaOps.Execute(db, [sql], op, token);
            }
            catch
            {
                if (createdFile != null)
                {
                    SqliteConnection.ClearAllPools();
                    try { File.Delete(createdFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                await RefreshAfterFailure(s, null);
                throw;
            }
            var (schemas, _) = await Refresh(s, token);
            string created = dialog.name.Text!.Trim();
            if (s.Profile.Engine == Engine.MySQL && !schemas.Contains(created, SchemaOps.SchemaComparer(s.Profile.Engine)))
                op.Add(LogKind.Warning, Lang.T("Created. This profile is bound to database {0}; open {1} with another profile or change the profile's database.", s.Profile.Database, created));
            else op.Add(LogKind.Success, Lang.T("Created {0}", created));
        });
    }

    /// Delete key on a table node: drops the selected tables, or just this one when nothing else is selected.
    internal Task DropSelected(TableNode tn, Func<DropDialog, Task<IReadOnlyList<string>?>>? ask = null)
    {
        var selected = SelectedTables(tn.Session);
        return DropTables(tn.Session, selected.Count > 0 ? selected : [tn.Table], false, ask);
    }

    private List<ConsolePage>? AffectedConsoles(Session s, Func<TableName, bool> matches)
    {
        var affected = tabs.Items.OfType<TabItem>()
            .Where(tab => tab.Tag is Document d && d.Session == s)
            .Select(tab => tab.Content).OfType<ConsolePage>()
            .Where(console => console.ResultEditor is { } page && matches(page.TargetTable)).ToList();
        if (affected.FirstOrDefault(console => console.HasChanges) is not { } dirty) return affected;
        Activate(tabs.Items.OfType<TabItem>().First(tab => tab.Content == dirty));
        var table = dirty.ResultEditor!.TargetTable;
        Warn(s, Lang.T("Submit or undo the changes in {0} first.", $"{table.Schema}.{table.Table}"));
        return null;
    }

    internal async Task DropTables(Session s, IReadOnlyList<TableName> tables, bool truncate,
        Func<DropDialog, Task<IReadOnlyList<string>?>>? ask = null)
    {
        if (s.Database is not { } db || s.Busy || tables.Count == 0 || tables.Any(t => Blocked(s, t.Schema))) return;
        var targets = new List<DropTarget>();
        bool qualify = s.Node.Items.OfType<TreeViewItem>().Count(i => i.Tag is SchemaNode) > 1
            || tables.Select(t => t.Schema).Distinct(SchemaOps.SchemaComparer(s.Profile.Engine)).Count() > 1;
        await Work(s, async token =>
        {
            foreach (var t in tables) targets.Add(new DropTarget(qualify ? $"{t.Schema}.{t.Table}" : t.Table, await SchemaOps.Rows(db, s.Profile, t, token)));
        });
        if (targets.Count != tables.Count) return; // counting failed; Work already reported it
        if (AffectedConsoles(s, tables.Contains) is not { } consoles) return;
        var open = TabsOf(s, tables.Contains);
        var unsaved = open.Where(t => t.Content is DataPage { HasChanges: true }).Select(t => ((Document)t.Tag!).Table!.Table).ToList();
        var dialog = new DropDialog(s.Profile, truncate ? DropKind.TruncateTables : DropKind.DropTables, null, tables, targets, unsaved, qualify);
        var statements = await (ask ?? (d => d.Show(this)))(dialog);
        if (statements == null) return;
        string title = truncate ? Lang.T("Empty tables") : Lang.T("Drop tables");
        await Run(s, $"{title}: {string.Join(", ", tables.Select(t => t.Table))}", async (op, token) =>
        {
            Exception? failure = null;
            try
            {
                await SchemaOps.Execute(db, statements, op, token);
                foreach (var console in consoles) console.ClearEditableResult();
                if (truncate)
                    foreach (var tab in open)
                        if (tab.Content is DataPage page) { page.Revert(); await page.Load(0, token); }
            }
            catch (Exception ex) { failure = ex; }
            if (failure != null) await RefreshAfterFailure(s, truncate ? null : open);
            else await Refresh(s, token, truncate ? null : open);
            if (failure != null) ExceptionDispatchInfo.Throw(failure);
            op.Add(LogKind.Success, Lang.T("Done"));
        });
        UpdateChrome();
    }

    /// The database's settings dialog; marking it read-only locks its open tables and shows a lock in the tree.
    internal async Task SchemaSettings(Session s, string schema, Func<SchemaSettingsDialog, Task<bool?>>? ask = null)
    {
        if (s.Busy) return;
        int count = s.Node.Items.OfType<TreeViewItem>().Where(i => i.Tag is SchemaNode n && SameSchema(s.Profile.Engine, n.Schema, schema))
            .SelectMany(ChildrenOfSchema).Count(i => i.Tag is TableNode);
        var dialog = new SchemaSettingsDialog(s.Profile, schema, count);
        if (await (ask ?? (d => d.Show(this)))(dialog) is not { } readOnly || readOnly == s.Profile.IsReadOnly(schema)) return;
        var pages = tabs.Items.OfType<TabItem>()
            .Where(i => i.Tag is Document { Table: { } t } d && d.Session == s && SameSchema(s.Profile.Engine, t.Schema, schema))
            .Select(i => i.Content).OfType<DataPage>().ToList();
        var consoles = tabs.Items.OfType<TabItem>().Where(i => i.Tag is Document d && d.Session == s)
            .Select(i => i.Content).OfType<ConsolePage>().ToList();
        pages.AddRange(consoles.Select(c => c.ResultEditor).OfType<DataPage>()
            .Where(page => SameSchema(s.Profile.Engine, page.TargetTable.Schema, schema)));
        var drafts = tabs.Items.OfType<TabItem>().Where(i => i.Tag is Document d && d.Session == s)
            .Select(i => i.Content).OfType<StructurePage>().Where(page => SameSchema(s.Profile.Engine, page.Schema, schema)).ToList();
        if (readOnly && (pages.Any(page => page.HasChanges) || drafts.Any(page => page.HasChanges)))
        {
            Warn(s, Lang.T("Submit or undo the changes in {0} first.", schema));
            return;
        }
        try
        {
            var profile = s.Profile.WithSchemaReadOnly(schema, readOnly);
            ProfileStore.Save(profile);
            s.Profile = profile;
        }
        catch (Exception ex) { Warn(s, ex.Message); return; }
        foreach (var console in consoles) console.UpdateProfile(s.Profile);
        foreach (var page in pages) page.Locked = readOnly;
        foreach (var draft in drafts) draft.SetLocked(readOnly);
        UpdateLocks(s);
        s.Status = () => $"{s.Profile.Name} · {Lang.T(readOnly ? "{0} is read-only." : "{0} can be changed again.", schema)}";
        s.StatusTone = "Text.Success";
        UpdateChrome();
    }

    internal async Task DropSchema(Session s, string schema, Func<DropDialog, Task<IReadOnlyList<string>?>>? ask = null)
    {
        if (s.Database is not { } db || s.Busy || SchemaOps.IsProtected(s.Profile.Engine, schema) || Blocked(s, schema)) return;
        int count = -1;
        await Work(s, async token => count = (await s.Profile.Tables(db, token)).Count(t => SameSchema(s.Profile.Engine, t.Schema, schema)));
        if (count < 0) return; // counting failed; Work already reported it
        bool InSchema(TableName t) => SameSchema(s.Profile.Engine, t.Schema, schema);
        if (AffectedConsoles(s, InSchema) is not { } consoles) return;
        var open = TabsOf(s, InSchema);
        var unsaved = open.Where(t => t.Content is DataPage { HasChanges: true }).Select(t => ((Document)t.Tag!).Table!.Table).ToList();
        var dialog = new DropDialog(s.Profile, DropKind.DropSchema, schema, [], [new DropTarget(schema, new SchemaOps.RowInfo(count > 0, count))], unsaved);
        var statements = await (ask ?? (d => d.Show(this)))(dialog);
        if (statements == null) return;
        await Run(s, $"{Lang.T("Drop schema")}: {schema}", async (op, token) =>
        {
            Exception? failure = null;
            try { await SchemaOps.Execute(db, statements, op, token); }
            catch (Exception ex) { failure = ex; }
            if (failure != null) await RefreshAfterFailure(s, open);
            else
            {
                foreach (var console in consoles) console.ClearEditableResult();
                await Refresh(s, token, open);
            }
            if (failure != null) ExceptionDispatchInfo.Throw(failure);
            op.Add(LogKind.Success, Lang.T("Done"));
        });
        UpdateChrome();
    }

    /// The connection dot: green while open, red once the server or the network dropped it, grey when closed.
    private static string Signal(Session s) =>
        s.Database is not { } db ? "Status.Idle" : s.Profile.Lost(db) ? "Status.Lost" : "Status.Connected";

    private void UpdateNode(Session s)
    {
        var p = s.Profile;
        var icon = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        icon.Children.Add(ButtonIcons.Themed(ButtonIcons.Database, $"Engine.{p.Engine}", 15));
        if (s.Database != null)
            icon.Children.Add(new Avalonia.Controls.Shapes.Ellipse
            {
                Width = 7, Height = 7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom
            }.Res(Avalonia.Controls.Shapes.Shape.FillProperty, Signal(s)));
        var detail = p.Engine == Engine.SQLite ? Path.GetFileName(p.Database) : p.Ssh != null ? $"{p.Ssh.Host} → {p.Host}:{p.Port}" : $"{p.Host}:{p.Port}";
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines!.Add(new Run(p.Name));
        text.Inlines.Add(new Run("  " + detail) { FontSize = 12 }.Res(TextElement.ForegroundProperty, "Text.Muted"));
        // Connect / disconnect right on the row: shown while the pointer is over it (or the session is the current one).
        var action = new Button { Classes = { "headerTool" }, Content = "", Focusable = false };
        ButtonIcons.Set(action, s.Database != null ? ButtonIcons.Disconnect : ButtonIcons.Connect);
        action.Bind(ToolTip.TipProperty, Lang.Label(s.Database != null ? "Disconnect" : "Connect"));
        action.Click += async (_, e) =>
        {
            e.Handled = true;
            if (!s.Busy) await Toggle(s);
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Brushes.Transparent };
        icon.Margin = new Thickness(0, 0, 7, 0);
        DockPanel.SetDock(icon, Dock.Left);
        var line = new DockPanel();
        var mark = ConnectionColors.Slot(p.Color);
        DockPanel.SetDock(mark, Dock.Left);
        line.Children.Add(mark);
        line.Children.Add(icon);
        if (p.ReadOnly) line.Children.Add(LockGlyph());
        if (ConnectionColors.TierBadge(p.Tier) is { } badge)
        {
            DockPanel.SetDock(text, Dock.Left);
            line.Children.Add(text);
            line.Children.Add(badge);
        }
        else line.Children.Add(text);
        row.Children.Add(line); // the text trims before the button
        Grid.SetColumn(action, 1);
        row.Children.Add(action);
        void Show() => action.Opacity = row.IsPointerOver || current == s ? 1 : 0;
        row.PointerEntered += (_, _) => Show();
        row.PointerExited += (_, _) => Show();
        s.ShowNodeAction = Show;
        Show();
        s.Node.Header = row;
        ToolTip.SetTip(s.Node, $"{p.Engine} · {p.User}@{p.Endpoint}");
    }

    private static Control NodeHeader(string path, string colorKey, string text, string? detail = null, string highlight = "", bool locked = false)
    {
        var glyph = ButtonIcons.Themed(path, colorKey);
        // A long name trims with an ellipsis; the tooltip has it whole (and the panel can be widened).
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        label.Inlines!.AddRange(HighlightRuns(text, highlight));
        if (detail != null)
        {
            // Column names a search found are listed after a table, with the match emphasized like the name.
            label.Inlines.Add(new Run("  ") { FontSize = 12 });
            foreach (var run in HighlightRuns(detail, highlight))
            {
                run.FontSize = 12;
                if (run.FontWeight != FontWeight.Bold) run.Res(TextElement.ForegroundProperty, "Text.Muted");
                label.Inlines.Add(run);
            }
        }
        ToolTip.SetTip(label, text);
        glyph.Margin = new Thickness(0, 0, 7, 0);
        DockPanel.SetDock(glyph, Dock.Left);
        var row = new DockPanel { Children = { glyph }, Tag = new HeaderState(highlight, detail, locked) };
        if (locked) row.Children.Add(LockGlyph());
        row.Children.Add(label);
        return row;
    }

    /// A small lock after a read-only connection or database (before the name trims, so it stays visible).
    private static Control LockGlyph()
    {
        var glyph = ButtonIcons.Themed(ButtonIcons.Lock, "Text.Muted", 12);
        glyph.Margin = new Thickness(6, 0, 4, 0);
        DockPanel.SetDock(glyph, Dock.Right);
        glyph.Bind(ToolTip.TipProperty, Lang.Label("Read-only"));
        return glyph;
    }

    internal async Task<(List<string> Schemas, List<TableName> Tables)> Catalog(Session s, CancellationToken token)
    {
        var db = s.Database!;
        var tables = await s.Profile.Tables(db, token);
        var schemas = await s.Profile.Schemas(db, token);
        // MySQL schema names from the table list may differ in case from schemata on case-insensitive servers.
        foreach (var t in tables)
            if (!schemas.Contains(t.Schema, SchemaOps.SchemaComparer(s.Profile.Engine))) schemas.Add(t.Schema);
        s.Counts = await DbWork.Run(db, () => SchemaObjects.Counts(db, s.Profile, schemas, token), token);
        return (schemas, tables);
    }

    internal void FillTree(Session s, List<string> schemas, List<TableName> tables)
    {
        s.ColumnNames = null;
        var expanded = s.Node.Items.OfType<TreeViewItem>().Where(i => i.IsExpanded && i.Tag is SchemaNode)
            .Select(i => ((SchemaNode)i.Tag!).Schema).ToHashSet(SchemaOps.SchemaComparer(s.Profile.Engine));
        s.Node.Items.Clear();
        foreach (var name in schemas)
        {
            var group = tables.Where(t => SameSchema(s.Profile.Engine, t.Schema, name)).ToList();
            var schema = new TreeViewItem
            {
                Tag = new SchemaNode(s, name),
                Header = NodeHeader(ButtonIcons.Schema, "Icon.Schema", name, group.Count.ToString(), locked: SchemaLocked(s.Profile, name)),
                IsExpanded = expanded.Contains(name)
            };
            var counts = s.Counts.GetValueOrDefault(name);
            var parent = counts?.Count > 0 && group.Count > 0 ? AddFolder(s, schema, name, "tables", group.Count) : schema;
            if (counts != null)
                foreach (var kind in SchemaObjects.Kinds)
                    if (counts.TryGetValue(kind, out int count)) AddFolder(s, schema, name, kind, count);
            foreach (var table in group)
            {
                var row = new TreeViewItem { Tag = new TableNode(s, table), Header = NodeHeader(ButtonIcons.Table, "Icon.Table", table.Table) };
                AttachStructure(s, row, table);
                parent.Items.Add(row);
            }
            // An empty database says so when expanded, instead of opening onto nothing.
            if (schema.Items.Count == 0)
                schema.Items.Add(new TreeViewItem { IsEnabled = false, Header = new TextBlock { Text = Lang.T("No tables"), Classes = { "muted" }, FontSize = 12 } });
            s.Node.Items.Add(schema);
        }
        if (s.Node.Items.Count == 1 && s.Node.Items[0] is TreeViewItem only) only.IsExpanded = true;
        if (schemas.Count == 0)
            s.Node.Items.Add(new TreeViewItem { IsEnabled = false, Header = new TextBlock { Text = Lang.T("This database has no tables."), Classes = { "muted" } } });
        s.Node.IsExpanded = true;
        if (TreeQuery.Length > 0 || SearchScope != null) ApplyTreeFilter();
    }

    // ---------- operations ----------

    /// Runs one database operation for a session; operations of other sessions keep running independently.
    /// A quiet operation (a timed refresh) still holds the session but leaves its pages enabled, so they do not blink.
    internal async Task Work(Session s, Func<CancellationToken, Task> action, bool quiet = false)
    {
        if (s.Busy)
        {
            if (quiet) return;
            s.Status = () => $"{s.Profile.Name} · {Lang.T("Another operation is still running.")}"; s.StatusTone = "Text.Warning"; UpdateChrome(); return;
        }
        using var source = new CancellationTokenSource();
        s.Operation = source;
        Func<string> running = () => $"{s.Profile.Name} · {Lang.T("Running…")}";
        if (!quiet)
        {
            s.Status = running;
            s.StatusTone = "Text.Secondary";
            SetBusy(s, true);
        }
        try
        {
            // A connection the server or the network dropped is opened again first; the pages keep using the same object.
            if (s.Database is { } dropped && s.Profile.Lost(dropped))
            {
                await s.Profile.Reopen(dropped, source.Token);
                UpdateNode(s);
            }
            await action(source.Token);
            // A warning the operation left (e.g. a password that could not be saved) stays visible.
            if (s.Status == running) { s.Status = null; s.StatusTone = "Text.Secondary"; }
        }
        catch (Exception ex)
        {
            bool cancelled = source.IsCancellationRequested || ex is OperationCanceledException;
            bool lost = s.Database is { } db && s.Profile.Lost(db);
            string message = lost
                ? Lang.T("The connection to the server was lost ({0}). The next action connects again.", s.Profile.ConnectProblem(ex) ?? ex.Message)
                : Profile.FileBusy(ex) ?? ex.Message;
            if (lost) UpdateNode(s);
            s.Status = () => $"{s.Profile.Name} · {(cancelled ? Lang.T("Cancelled") : message)}";
            s.StatusTone = cancelled ? "Text.Warning" : "Text.Error";
        }
        finally
        {
            s.Operation = null;
            if (!quiet) SetBusy(s, false);
            else UpdateChrome();
        }
    }

    /// Work plus a log entry: the operation's statements, its result and a Stop action appear in the Log panel.
    internal Task Run(Session s, string title, Func<LogOperation, CancellationToken, Task> action) => Work(s, async token =>
    {
        var op = log.Start(title, s.Profile.Name);
        op.Stop = () => s.Operation?.Cancel();
        try
        {
            await action(op, token);
            op.Finish(OperationState.Succeeded, op.Summary ?? Lang.T("Done"));
        }
        catch (Exception ex)
        {
            bool cancelled = token.IsCancellationRequested || ex is OperationCanceledException;
            if (cancelled) op.Add(LogKind.Warning, Lang.T("Cancelled"));
            else if (op.Errors == 0) op.Error(ex.Message);
            op.Finish(cancelled ? OperationState.Cancelled : OperationState.Failed, cancelled ? Lang.T("Cancelled") : LogOperation.OneLine(ex.Message, 500));
            throw;
        }
    });

    /// The control that had the keyboard focus when a page was disabled for an operation, per session.
    private readonly Dictionary<Session, InputElement> focusBeforeBusy = [];

    private void SetBusy(Session s, bool busy)
    {
        var pages = tabs.Items.OfType<TabItem>().Where(t => t.Tag is Document d && d.Session == s).Select(t => t.Content).OfType<Control>().ToList();
        if (busy && FocusManager?.GetFocusedElement() is InputElement focused && pages.Any(p => p.IsVisualAncestorOf(focused)))
            focusBeforeBusy[s] = focused;
        foreach (var page in pages) page.IsEnabled = !busy;
        // A disabled page loses the focus; give it back (the SQL editor after Ctrl+Enter) unless the user has moved on.
        if (!busy && focusBeforeBusy.Remove(s, out var previous) && previous.IsEffectivelyEnabled && previous.IsAttachedToVisualTree()
            && FocusManager?.GetFocusedElement() is null or Window)
            previous.Focus();
        UpdateChrome();
    }

    private Task Toggle(Session s) => s.Database == null ? Connect(s) : Disconnect(s);

    internal Task Connect(Session s) => Work(s, async token =>
    {
        try
        {
            bool asked = false;
            await Task.Run(() => Secrets.Load(s.Profile)); // a locked or missing store just means the password is asked for
            while (true)
            {
                var p = s.Profile;
                DbConnection? db = null;
                try
                {
                    if (p.Ssh != null && s.Tunnel == null) await OpenTunnel(s, token);
                    p = s.Profile;
                    db = await p.Connect(token);
                    s.Database = db;
                    try { var (schemas, tables) = await Catalog(s, token); FillTree(s, schemas, tables); }
                    catch { s.Database = null; throw; }
                    UpdateNode(s);
                    if (asked) await RememberPasswords(s);
                    return;
                }
                catch (Exception ex) when (SshTunnel.IsAuthFailure(ex))
                {
                    db?.Dispose();
                    var answer = await Dialogs.AskPassword(this, p, ex.Message, ssh: true) ?? throw new OperationCanceledException();
                    await ChooseSavePassword(s, answer.Save);
                    s.Profile.SshPassword = answer.Password;
                    asked = true;
                }
                catch (Exception ex) when (p.IsTlsPasswordFailure(ex))
                {
                    db?.Dispose();
                    var file = Profile.Bundle(p.TlsCert) ? p.TlsCert : p.TlsKey;
                    var answer = await Dialogs.AskPassword(this, p, Lang.T("Password for the TLS client key {0}", file ?? ""))
                        ?? throw new OperationCanceledException();
                    await ChooseSavePassword(s, answer.Save);
                    s.Profile.TlsKeyPassword = answer.Password;
                    asked = true;
                }
                catch (Exception ex) when (Profile.IsAuthFailure(ex))
                {
                    db?.Dispose();
                    var answer = await Dialogs.AskPassword(this, p, ex.Message) ?? throw new OperationCanceledException();
                    await ChooseSavePassword(s, answer.Save);
                    s.Profile.Password = answer.Password;
                    asked = true;
                }
                catch (Exception ex)
                {
                    db?.Dispose();
                    if (p.ConnectProblem(ex) is { } problem) throw new InvalidOperationException(problem, ex);
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            CloseTunnel(s);
            // The status bar shows the reason until the next action; the Log keeps it.
            if (!token.IsCancellationRequested && ex is not OperationCanceledException)
            {
                var op = log.Start(Lang.T("Connecting"), s.Profile.Name);
                op.Error(ex.Message);
                op.Finish(OperationState.Failed, LogOperation.OneLine(ex.Message, 500));
            }
            throw;
        }
    });

    /// The password prompt's "Remember" choice becomes the profile's setting; turning it off removes stored passwords.
    /// Without a store the prompt has no such choice, so the setting is left as it is.
    private static async Task ChooseSavePassword(Session s, bool save)
    {
        if (Secrets.Store == null || save == s.Profile.SavePassword) return;
        var changed = s.Profile with { SavePassword = save };
        // Failing to keep the setting must not stop the login the user is in the middle of.
        try { ProfileStore.Save(changed); } catch (Exception) { /* asked again next time */ }
        s.Profile = changed;
        if (!save) try { await Task.Run(() => Secrets.Forget(changed.Id)); } catch (Exception) { /* nothing more to do */ }
    }

    /// After a successful login with a typed password: keep it, if the profile saves passwords.
    private async Task RememberPasswords(Session s)
    {
        if (!s.Profile.SavePassword) return;
        var profile = s.Profile;
        try { await Task.Run(() => Secrets.Save(profile)); }
        catch (Exception ex) { Warn(s, Lang.T("The password could not be saved: {0}", ex.Message)); }
    }

    /// Opens the profile's SSH tunnel; the first time, the server's host key is remembered in the profile.
    private async Task OpenTunnel(Session s, CancellationToken token)
    {
        var tunnel = await SshTunnel.Open(s.Profile, token);
        s.Tunnel = tunnel;
        if (s.Profile.Ssh!.Fingerprint == null)
        {
            var remembered = s.Profile with { Ssh = s.Profile.Ssh with { Fingerprint = tunnel.Fingerprint } };
            try { ProfileStore.Save(remembered); } catch (IOException) { /* remembered next time */ }
            s.Profile = remembered;
        }
        s.Profile.TunnelPort = tunnel.LocalPort;
    }

    private static void CloseTunnel(Session s)
    {
        s.Tunnel?.Dispose();
        s.Tunnel = null;
        s.Profile.TunnelPort = null;
    }

    internal Task Disconnect(Session s)
    {
        if (s.Busy || Pending(s)) return Task.CompletedTask;
        if (s.Tunnel != null && s.Jobs.Count > 0) { Warn(s, Lang.T("Wait for the import or export to finish.")); return Task.CompletedTask; }
        CloseSession(s);
        UpdateChrome();
        return Task.CompletedTask;
    }

    /// Closes the session's documents and connection; callers check Pending first.
    private void CloseSession(Session s)
    {
        foreach (var tab in tabs.Items.OfType<TabItem>().Where(t => t.Tag is Document d && d.Session == s).ToList())
            RemoveDocument(tab);
        s.Database?.Dispose();
        s.Database = null;
        CloseTunnel(s);
        s.Status = null;
        s.Node.Items.Clear();
        UpdateNode(s);
    }

    internal Task RefreshTree(Session s) => s.Database == null ? Task.CompletedTask
        : Work(s, async token =>
        {
            await TableSql.ReloadTypes(s.Database!, token); // types made elsewhere or by an import since connecting
            var (schemas, tables) = await Catalog(s, token);
            FillTree(s, schemas, tables);
        });

    private bool Pending(Session s)
    {
        var dirty = tabs.Items.OfType<TabItem>().FirstOrDefault(t => t.Tag is Document d && d.Session == s && t.Content is (DataPage { HasChanges: true } or StructurePage { HasChanges: true } or ConsolePage { HasChanges: true }));
        if (dirty == null) return false;
        Activate(dirty);
        s.Status = () => $"{s.Profile.Name} · {Lang.T("Save or discard your changes first.")}";
        s.StatusTone = "Text.Warning";
        UpdateChrome();
        return true;
    }

    private async Task Edit(Session? s)
    {
        if (s != null && (s.Busy || Pending(s))) return;
        if (s != null && s.Jobs.Count > 0) { Warn(s, Lang.T("Wait for the import or export to finish.")); return; }
        // The dialog shows saved passwords as dots. If the store could not be read, an empty field means "unknown",
        // not "no password", so saving the dialog then leaves the stored entries alone.
        bool loaded = s == null || await Task.Run(() => Secrets.Load(s.Profile));
        var p = await new ProfileDialog(s?.Profile).ShowDialog<Profile?>(this);
        if (p == null) return;
        string? notSaved = null;
        try
        {
            ProfileStore.Save(p);
            try { await Task.Run(() => Secrets.Save(p, clearEmpty: loaded)); }
            catch (Exception ex) { notSaved = Lang.T("The password could not be saved: {0}", ex.Message); }
            if (s == null) s = AddSession(p);
            else
            {
                CloseSession(s);
                s.Profile = p;
                UpdateNode(s);
            }
            tree.SelectedItem = s.Node;
            Select(s);
            if (notSaved != null) Warn(s, notSaved);
        }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    private async Task Delete(Session s)
    {
        if (s.Busy || Pending(s)) return;
        if (s.Jobs.Count > 0) { Warn(s, Lang.T("Wait for the import or export to finish.")); return; }
        int count;
        try { count = SavedQueries.Default.Search(null, s.Profile.Id, false).Count; }
        catch (Exception ex) { status.Text = ex.Message; return; }
        string prompt = count == 0
            ? Lang.T("Delete the connection profile \"{0}\"? The database itself is not changed.", s.Profile.Name)
            : Lang.T("Delete the connection profile \"{0}\" and {1} saved queries? The database itself is not changed.", s.Profile.Name, count);
        if (!await Dialogs.Confirm(this, Lang.T("Delete profile"), prompt, "Delete", true))
            return;
        try
        {
            ProfileStore.Delete(s.Profile.Id);
            try { SavedQueries.Default.ForgetConnection(s.Profile.Id); }
            catch (Exception ex) { SavedWarning(ex.Message); }
            var id = s.Profile.Id;
            try { await Task.Run(() => Secrets.Forget(id)); } catch (Exception) { /* the profile is gone; a stale entry is harmless */ }
            CloseSession(s);
            sessions.Remove(s);
            tree.Items.Remove(s.Node);
            current = null;
            if (sessions.Count > 0) tree.SelectedItem = sessions[0].Node;
            UpdateChrome();
        }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    /// A long operation (import, export) on its own connection: logged with Stop, run off the UI thread, session stays usable.
    internal async Task RunJob(Session s, string title, Func<LogOperation, DbConnection, CancellationToken, Task> action)
    {
        var op = log.Start(title, s.Profile.Name);
        using var cts = new CancellationTokenSource();
        s.Jobs.Add(cts);
        op.Stop = cts.Cancel;
        UpdateChrome();
        try
        {
            using var db = await OpenJobConnection(s, cts.Token);
            await Task.Run(() => action(op, db, cts.Token), cts.Token);
            op.Finish(OperationState.Succeeded, op.Summary ?? Lang.T("Done"));
        }
        catch (Exception ex)
        {
            bool cancelled = cts.IsCancellationRequested || ex is OperationCanceledException;
            if (cancelled) op.Add(LogKind.Warning, Lang.T("Cancelled"));
            else if (op.Errors == 0) op.Error(ex.Message);
            op.Finish(cancelled ? OperationState.Cancelled : OperationState.Failed,
                cancelled ? Lang.T("Cancelled") : LogOperation.OneLine(ex.Message, 500));
            string message = ex.Message;
            s.Status = () => $"{s.Profile.Name} · {title} · {(cancelled ? Lang.T("Cancelled") : message)}";
            s.StatusTone = cancelled ? "Text.Warning" : "Text.Error";
        }
        finally
        {
            s.Jobs.Remove(cts);
            UpdateChrome();
        }
    }

    /// A fresh bulk connection with the session's settings; SQLite also gets the session's attached files.
    internal async Task<DbConnection> OpenJobConnection(Session s, CancellationToken token)
    {
        var attached = new List<(string Name, string File)>();
        if (s.Profile.Engine == Engine.SQLite && s.Database is { } main)
        {
            using var list = main.CreateCommand();
            list.CommandText = "SELECT name, file FROM pragma_database_list WHERE name NOT IN ('main', 'temp') AND file <> ''";
            using var reader = await list.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) attached.Add((reader.GetString(0), reader.GetString(1)));
        }
        var db = await s.Profile.Connect(token, bulk: true);
        try
        {
            foreach (var (name, file) in attached)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = SchemaOps.Attach(s.Profile, file, name);
                await cmd.ExecuteNonQueryAsync(token);
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal async Task ImportCsv(Session s, TableName table, Func<CsvImportDialog, Task<CsvImportRequest?>>? ask = null)
    {
        if (s.Database is not { } sessionDb || s.Busy || Blocked(s, table.Schema)) return;
        TableStructure? structure = null;
        await Work(s, async token => structure = await DbWork.Run(sessionDb, () => TableStructure.Load(sessionDb, s.Profile, table, token), token));
        if (structure == null) return;
        var dialog = new CsvImportDialog(table, structure.Columns, s.Profile);
        var request = await (ask?.Invoke(dialog) ?? dialog.Window.ShowDialog<CsvImportRequest?>(this));
        if (request == null || s.Database != sessionDb || Blocked(s, table.Schema)) return;
        bool done = false;
        await RunJob(s, Lang.T("Import CSV {0} → {1}", Path.GetFileName(request.Path), $"{table.Schema}.{table.Table}"), async (op, db, token) =>
        {
            await new CsvImporter(s.Profile, db, op).Run(request.Path, table, request.Options, token);
            done = true;
        });
        if (!done) return;
        while (s.Busy) await s.WhenIdle;
        if (s.Database != sessionDb) return;
        foreach (var tab in tabs.Items.OfType<TabItem>().ToArray())
            if (tab.Tag is Document doc && doc.Session == s && doc.Table == table && tab.Content is DataPage page && !page.HasChanges)
                await Work(s, page.RefreshAfterImport);
    }

    internal async Task ImportFile(Session s, string? schema, Func<ImportDialog, Task<ImportRequest?>>? ask = null)
    {
        if (s.Database == null || s.Busy || Blocked(s, schema)) return;
        List<string>? schemas = null;
        List<TableName>? tables = null;
        await Work(s, async token => (schemas, tables) = await Catalog(s, token));
        if (schemas == null || tables == null) return;
        // Offer only places the import may write into.
        schemas = schemas.Where(x => !s.Profile.IsReadOnly(x)).ToList();
        tables = tables.Where(t => !s.Profile.IsReadOnly(t.Schema)).ToList();
        var dialog = new ImportDialog(s.Profile, schemas, schema ?? DefaultSchema(s, schemas), tables);
        var request = await (ask ?? (d => d.Show(this)))(dialog);
        if (request == null) return;
        await RunJob(s, Lang.T("Import {0}", Path.GetFileName(request.Path)), async (op, db, token) =>
        {
            await new DumpImporter(s.Profile, db, op).Run(request.Path, request.Options, token);
            op.Add(LogKind.Success, Lang.T("Done"));
        });
        if (s.Database != null && !s.Busy) await RefreshTree(s);
    }

    /// Export of the chosen tables (all tables listed), one schema (its tables, all checked) or the whole database.
    /// Options of the last export in this window, offered again the next time.
    private ExportChoices? exportChoices;

    internal async Task ExportTables(Session s, IReadOnlyList<TableName> selected, string? schema, bool whole,
        Func<ExportDialog, Task<ExportRequest?>>? ask = null)
    {
        if (s.Database == null || s.Busy) return;
        List<string>? schemas = null;
        List<TableName>? all = null;
        await Work(s, async token => (schemas, all) = await Catalog(s, token));
        if (schemas == null || all == null) return;
        var engine = s.Profile.Engine;
        var list = schema != null ? all.Where(t => SameSchema(engine, t.Schema, schema)).ToList() : all;
        IReadOnlyCollection<TableName> check = schema != null || whole ? list : selected;
        IReadOnlyList<string> extras = schema != null ? [schema]
            // SQLite "main" is protected only from dropping; its views belong in the export.
            : whole ? schemas.Where(n => engine == Engine.SQLite ? !n.Equals("temp", StringComparison.OrdinalIgnoreCase) : !SchemaOps.IsProtected(engine, n)).ToList()
            : [];
        bool qualifyLabels = list.Select(t => t.Schema).Distinct(SchemaOps.SchemaComparer(engine)).Count() > 1;
        var dialog = new ExportDialog(s.Profile, list, check, extras, qualifyLabels, exportChoices);
        var request = await (ask ?? (d => d.Show(this)))(dialog);
        if (request == null) return;
        exportChoices = dialog.Choices;
        string name = Path.GetFileName(request.Target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        await RunJob(s, Lang.T("Export {0}", name), async (op, db, token) =>
        {
            var written = await new DumpExporter(s.Profile, db, op).Run(request.Target, request.Options, token);
            op.Add(LogKind.Success, Lang.T("Saved {0}", written.Count == 1 ? written[0] : request.Target));
        });
    }

    private static string? DefaultSchema(Session s, List<string> schemas) => s.Profile.Engine switch
    {
        Engine.SQLite => "main",
        Engine.MySQL when s.Profile.Database.Length > 0 => s.Profile.Database,
        Engine.PostgreSQL when schemas.Contains("public") => "public",
        _ => schemas.FirstOrDefault()
    };

    /// Refuses a change to a read-only connection or database with a warning in the status bar.
    private bool Blocked(Session s, string? schema)
    {
        if (!s.Profile.IsReadOnly(schema)) return false;
        Warn(s, s.Profile.ReadOnly ? Lang.T("The connection is read-only.") : Lang.T("{0} is read-only.", schema!));
        return true;
    }

    private void Warn(Session s, string message)
    {
        s.Status = () => $"{s.Profile.Name} · {message}";
        s.StatusTone = "Text.Warning";
        UpdateChrome();
    }

    // ---------- documents ----------

    /// The table of the selected document when it belongs to the session, used as SQL console context.
    private TableName? ActiveTable(Session s) =>
        tabs.SelectedItem is TabItem { Tag: Document { Table: { } table } d } && d.Session == s ? table : null;

    internal Task NewTable(Session s, string schema)
    {
        if (s.Database is not { } db || s.Profile.IsReadOnly(schema)) return Task.CompletedTask;
        int pane = FocusPane;
        return Run(s, Lang.T("New table…"), async (_, token) =>
        {
            var tables = await DbWork.Run(db, () => s.Profile.Tables(db, token), token);
            var page = new StructurePage(s.Profile, db, new(schema, ""), null, tables,
                job => Run(s, Lang.T("New table…"), job), (_, ct) => Refresh(s, ct));
            var tab = AddTab(s, null, page, Lang.T("New table…"), pane: pane);
            page.Created = async target =>
            {
                RemoveDocument(tab);
                await OpenTable(s, target);
            };
        });
    }

    /// Opens the table, or selects its open tab; with <paramref name="where"/> (foreign key navigation) shows the
    /// rows matching it.
    internal async Task OpenTable(Session s, TableName name, string? where = null, bool structure = false, bool view = false)
    {
        if (s.Database is not { } db) return;
        int pane = FocusPane; // the queue may run this after the focus has moved
        foreach (var item in tabs.Items.OfType<TabItem>())
            if (item.Tag is Document d && d.Session == s && Equals(d.Table, name)
                && item.Content is DataPage open && open.IsView == view)
            {
                tabs.SelectedItem = item;
                if (structure) await open.ShowStructure();
                else
                {
                    await open.ShowData();
                    if (where != null && open.Structure == null) await Work(s, token => open.Show(where, token));
                }
                return;
            }
        await Work(s, async token =>
        {
            var page = new DataPage(s.Profile, db, name, job => Work(s, job), () => NewConsole(s, name), (t, w) => OpenFromLink(s, t, w),
                job => Run(s, Lang.T("Save changes: {0}", $"{name.Schema}.{name.Table}"), job), (title, job) => RunJob(s, title, job),
                () => ImportCsv(s, name))
                { IsView = view, Locked = view || s.Profile.IsReadOnly(name.Schema) };
            page.StructureWork = job => Run(s, Lang.T("Structure") + " · " + name.Table, job);
            page.Warn = message => Warn(s, message);
            // A console result editing this table would save to columns that may no longer exist.
            page.CanChangeStructure = () => AffectedConsoles(s, name.Equals) != null;
            page.RefreshStructure = token =>
            {
                foreach (var console in AffectedConsoles(s, name.Equals) ?? []) console.ClearEditableResult();
                return Refresh(s, token);
            };
            var tab = AddTab(s, name, page, pane: pane);
            page.IsEnabled = false;
            try { await (structure ? page.LoadStructure(token, true) : where == null ? page.Load(0, token) : page.Show(where, token)); }
            catch { RemoveDocument(tab); throw; }
        });
    }

    /// A SQL console whose database picker starts on <paramref name="schema"/>, the table's database, or the one
    /// selected in the tree.
    internal ConsolePage? NewConsole(Session s, TableName? table, string? text = null, string? schema = null, SavedQuery? source = null, int? pane = null)
    {
        if (s.Database is not { } db) { Warn(s, Lang.T("Connect first.")); return null; }
        if (s.Busy) { Warn(s, Lang.T("The connection is busy. Try again when the current operation finishes.")); return null; }
        var schemas = s.Node.Items.OfType<TreeViewItem>().Select(i => i.Tag).OfType<SchemaNode>().Select(n => n.Schema).ToList();
        if (source?.ConnectionId == null || source.ConnectionId == s.Profile.Id) schema ??= source?.Database;
        schema ??= table?.Schema ?? (tree.SelectedItem as TreeViewItem)?.Tag switch
        {
            SchemaNode n when n.Session == s => n.Schema,
            TableNode t when t.Session == s => t.Table.Schema,
            ColumnNode c when c.Session == s => c.Table.Schema,
            _ => null
        };
        // PostgreSQL starts in public; when public is empty and one schema holds all the tables, the user works there.
        if (schema == null && s.Profile.Engine == Engine.PostgreSQL)
        {
            var filled = s.Node.Items.OfType<TreeViewItem>().Where(i => i.Tag is SchemaNode && ChildrenOfSchema(i).Any(c => c.Tag is TableNode))
                .Select(i => ((SchemaNode)i.Tag!).Schema).ToList();
            if (filled is [var only] && only != "public") schema = only;
        }
        var page = new ConsolePage(s.Profile, db, table, job => Work(s, job), log, source?.Sql ?? text, schemas, schema, QueryHistory.Default,
            (name, job) => Run(s, Lang.T("Save changes: {0}", $"{name.Schema}.{name.Table}"), job), source: source, openSaved: q => NewConsole(s, null, source: q));
        AddTab(s, null, page, source?.Name, pane);
        return page;
    }

    /// "Generate DDL": a structure-only export of the tables (and, for a schema, its views and routines) on a job
    /// connection, opened in a new SQL console.
    internal async Task GenerateDdl(Session s, IReadOnlyList<TableName> tables, string? schema)
    {
        if (s.Database == null || s.Busy) return;
        int pane = FocusPane;
        if (schema != null)
        {
            List<TableName>? all = null;
            await Work(s, async token => all = (await Catalog(s, token)).Tables);
            if (all == null) return;
            tables = all.Where(t => SameSchema(s.Profile.Engine, t.Schema, schema)).ToList();
        }
        string? ddl = null;
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-ddl-{Guid.NewGuid():N}.sql");
        string label = schema ?? string.Join(", ", tables.Select(t => t.Table));
        await RunJob(s, Lang.T("Generate DDL: {0}", label), async (op, db, token) =>
        {
            try
            {
                if (tables.Count > 0 || schema != null)
                    await new DumpExporter(s.Profile, db, op).Run(file, new ExportOptions(tables, ExportContent.StructureOnly, DropTables: false,
                        ExtrasSchemas: schema != null ? [schema] : null, ForConsole: true), token);
                ddl = File.Exists(file) ? await File.ReadAllTextAsync(file, token) : "";
                op.Add(LogKind.Success, Lang.T("Done"));
            }
            finally { File.Delete(file); }
        });
        if (ddl != null) NewConsole(s, null, ddl, schema ?? tables.FirstOrDefault()?.Schema, pane: pane);
    }

    /// The schema's tables emptied or dropped through the usual confirmation.
    internal async Task ClearSchema(Session s, string schema, bool truncate, Func<DropDialog, Task<IReadOnlyList<string>?>>? ask = null)
    {
        if (s.Database == null || s.Busy || Blocked(s, schema)) return;
        List<TableName>? all = null;
        await Work(s, async token => all = (await Catalog(s, token)).Tables);
        if (all == null) return;
        var tables = all.Where(t => SameSchema(s.Profile.Engine, t.Schema, schema)).ToList();
        if (tables.Count == 0) { Warn(s, Lang.T("No tables in {0}", schema)); return; }
        await DropTables(s, tables, truncate, ask);
    }

    internal async Task CopyText(string text)
    {
        if (Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    internal Task OpenServer(Session s, bool users)
    {
        if (s.Database == null || s.Profile.Engine == Engine.SQLite) return Task.CompletedTask;
        ServerPage page = users ? new UsersPage(this, s) : new SessionsPage(this, s);
        AddTab(s, null, page, page.Title);
        return page.Refresh();
    }

    /// <paramref name="pane"/>: the pane that had the focus when the user asked for the page; by default the focused one now.
    private TabItem AddTab(Session s, TableName? table, Control page, string? caption = null, int? pane = null)
    {
        string title = caption ?? table?.Table ?? (s.Consoles++ == 0 ? "console" : $"console_{s.Consoles - 1}");
        var close = new Button { Content = "", Classes = { "tabClose" } };
        ButtonIcons.Set(close, "M7,7 L17,17 M17,7 L7,17");
        close.Bind(ToolTip.TipProperty, Lang.Label("Close tab"));
        var icon = table == null ? ButtonIcons.Themed(page switch {
            SessionsPage => ButtonIcons.Sessions, UsersPage => ButtonIcons.Users, _ => ButtonIcons.Terminal
        }, "Icon.Console") : ButtonIcons.Themed(ButtonIcons.Table, "Icon.Table");
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines!.Add(new Run(title));
        text.Inlines.Add(new Run($" [@{s.Profile.Name}]").Res(TextElement.ForegroundProperty, "Text.Secondary"));
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 7 };
        // The connection's colour sits before the icon, so tabs of a production database stand out.
        icon = new StackPanel { Orientation = Orientation.Horizontal, Children = { ConnectionColors.Slot(s.Profile.Color), icon } };
        header.Children.Add(icon);
        Grid.SetColumn(text, 1); header.Children.Add(text);
        Grid.SetColumn(close, 2); header.Children.Add(close);
        var tab = new TabItem { Tag = new Document(s, table), Content = page, Header = header };
        ToolTip.SetTip(tab, table == null ? $"{s.Profile.Name} · {(page is ServerPage ? title : "SQL")}" : $"{s.Profile.Name} · {table.Schema}.{table.Table}");
        close.Click += (_, _) => CloseTab(tab);
        tab.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Middle) CloseTab(tab); };
        RegisterDocument(tab, pane ?? FocusPane);
        tabs.SelectedItem = tab;
        UpdateChrome();
        return tab;
    }

    internal void CloseTab(TabItem tab)
    {
        if (tab.Tag is not Document d || d.Session.Busy && tab.Content is Control { IsEnabled: false }) return;
        if (tab.Content is (DataPage { HasChanges: true } or StructurePage { HasChanges: true } or ConsolePage { HasChanges: true }))
        {
            // Closed from the tab strip, it may sit hidden in the other pane: show the changes the warning is about.
            Activate(tab);
            d.Session.Status = () => $"{d.Session.Profile.Name} · {Lang.T("Save or discard your changes first.")}";
            d.Session.StatusTone = "Text.Warning";
            UpdateChrome();
            return;
        }
        RemoveDocument(tab);
        UpdateChrome();
    }

    // ---------- chrome ----------

    internal void UpdateChrome()
    {
        var s = current;
        bool open = s?.Database != null, idle = s is { Busy: false };
        connectToggle.IsEnabled = connectionSettings.IsEnabled = idle;
        ButtonIcons.Set(connectToggle, open ? ButtonIcons.Disconnect : ButtonIcons.Connect);
        connectToggle.Bind(ToolTip.TipProperty, Lang.Label(open ? "Disconnect" : "Connect"));
        refreshTree.IsEnabled = console.IsEnabled = open && idle;
        treeHint.IsVisible = sessions.Count == 0;
        treeSearchBox.IsVisible = sessions.Count > 0;
        hintPanel.IsVisible = tabs.ItemCount == 0;
        hint.Bind(TextBlock.TextProperty, Lang.Label(open ? "Open a table or an SQL console." : "Create or open a connection."));
        workspaceTitle.Text = s?.Profile.Name ?? "RowPeek";
        workspaceTier.Content = ConnectionColors.TierBadge(s?.Profile.Tier ?? DeploymentTier.None);
        workspaceTier.IsVisible = workspaceTier.Content != null;
        var color = s?.Profile.Color ?? ConnectionColor.None;
        workspaceMark.IsVisible = color != ConnectionColor.None;
        if (ConnectionColors.Key(color) is { } colorKey) { workspaceMark.Res(Border.BackgroundProperty, colorKey); ToolTip.SetTip(workspaceMark, ConnectionColors.Name(color)); }
        titleBar.Res(Border.BackgroundProperty, ConnectionColors.TitleBackground(color));
        string? version = null;
        try { version = s?.Database?.ServerVersion; } catch (Exception) { /* a closing connection has none */ }
        string where = s == null ? "" : s.Profile.Engine == Engine.SQLite ? Path.GetFileName(s.Profile.Database) : s.Profile.Endpoint;
        workspaceDetail.Text = s == null ? "" : s.Database != null ? $"{ServerLabel(s.Profile.Engine, version)} · {where}" : where;
        ToolTip.SetTip(workspaceDetail, s?.Profile.Endpoint);
        signal.Res(Avalonia.Controls.Shapes.Shape.FillProperty, s == null ? "Status.Idle" : Signal(s));
        cancel.IsVisible = s?.Busy == true;
        status.Res(TextBlock.ForegroundProperty, s?.Status != null ? s.StatusTone : open ? "Text.Success" : "Text.Secondary");
        status.Bind(TextBlock.TextProperty, Lang.Live(() => s == null ? Lang.T("No connection")
            : s.Status?.Invoke() ?? $"{s.Profile.Name} · {s.Profile.Endpoint} · {(open ? Lang.T("Connected") : Lang.T("Disconnected"))}"));
    }
}

internal sealed record TableName(string Schema, string Table);
