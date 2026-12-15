using System.Data.Common;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace RowPeek;

internal abstract class ServerPage : DockPanel
{
    protected readonly MainWindow Owner;
    protected readonly MainWindow.Session Session;
    protected ServerOps Ops => new(Session.Profile);
    protected DbConnection Db => Session.Database!;
    protected readonly WrapPanel Bar = new() { Margin = new Thickness(6) };
    public string Title { get; }
    public abstract Task Refresh();

    protected ServerPage(MainWindow owner, MainWindow.Session session, string title)
    {
        Owner = owner;
        Session = session;
        Title = title;
        SetDock(Bar, Dock.Top);
        Children.Add(Bar);
        var refresh = ButtonIcons.Tool("Refresh", ButtonIcons.Refresh);
        refresh.Click += async (_, _) => await Refresh();
        Bar.Children.Add(refresh);
        KeyDown += async (_, e) => {
            if (e.Key == Key.F5) { e.Handled = true; await Refresh(); }
        };
    }

    /// "Production · shop · detail": which connection a confirmation acts on, as the SQL console's safe mode shows it.
    internal string Banner(string? detail) => string.Join(" · ", new[] { SafeModeGate.Banner(Session.Profile, null), detail }
        .Where(s => !string.IsNullOrEmpty(s)));

    protected static CheckBox Check(string key, bool on = false) => new() {
        Content = Lang.T(key), IsChecked = on, Margin = new Thickness(6,0), VerticalAlignment = VerticalAlignment.Center
    };

    protected static void Column(DataGrid grid, string title, string property, double width)
    {
        grid.Columns.Add(new DataGridTextColumn {
            Header = title, Binding = new Binding(property), SortMemberPath = property,
            Width = width == 0 ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width),
            // Fixed columns keep their width: a narrow page scrolls sideways instead of squeezing them to stubs.
            MinWidth = width == 0 ? 320 : width
        });
    }
}

internal sealed class SessionsPage : ServerPage
{
    readonly ResultGrid grid = new() { CanUserSortColumns = true, SelectionMode = DataGridSelectionMode.Single };
    readonly CheckBox idle = Check("Hide idle", true), mine = Check("Only my user");
    readonly TextBox filter = new() { Watermark = Lang.T("Filter"), Width = 170 };
    readonly ValuePanel value = new() { Width = 420, IsVisible = false };
    readonly DispatcherTimer timer = new();
    List<ServerSession> rows = [];
    ServerSession? Selected => grid.SelectedItem as ServerSession;

    public SessionsPage(MainWindow owner, MainWindow.Session session) : base(owner, session, Lang.T("Server sessions"))
    {
        var interval = new ComboBox { ItemsSource = new[] { Lang.T("Off"), Lang.T("2 s"), Lang.T("5 s"), Lang.T("10 s") }, SelectedIndex = 0 };
        Bar.Children.Add(new TextBlock { Text = Lang.T("Auto refresh"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6,0) });
        Bar.Children.Add(interval);
        Bar.Children.Add(idle);
        Bar.Children.Add(mine);
        Bar.Children.Add(filter);
        idle.IsCheckedChanged += (_, _) => Filter();
        mine.IsCheckedChanged += (_, _) => Filter();
        filter.TextChanged += (_, _) => Filter();
        timer.Tick += async (_, _) => {
            if (IsEffectivelyVisible && !Session.Busy && Session.Database != null) await Refresh(quiet: true);
        };
        void Schedule()
        {
            timer.Stop();
            if (interval.SelectedIndex <= 0) return;
            timer.Interval = TimeSpan.FromSeconds(new[] { 0,2,5,10 }[interval.SelectedIndex]);
            timer.Start();
        }
        interval.SelectionChanged += (_, _) => Schedule();
        AttachedToVisualTree += (_, _) => Schedule();
        DetachedFromVisualTree += (_, _) => timer.Stop();

        bool my = Ops.My;
        Column(grid, my ? "Id" : "PID", "Id", 74);
        void Styled(string label, string property, double width, Func<ServerSession,string> text, Func<ServerSession,string> tone)
        {
            grid.Columns.Add(new DataGridTemplateColumn {
                Header = label, SortMemberPath = property, Width = new DataGridLength(width), MinWidth = width,
                CellTemplate = new FuncDataTemplate<ServerSession>((r, _) =>
                    new TextBlock { Text = text(r), Margin = new Thickness(6,0), VerticalAlignment = VerticalAlignment.Center }
                        .Res(TextBlock.ForegroundProperty, tone(r)))
            });
        }
        Styled(Lang.T("User"), "User", 195, r => r.Label, r => r.Self ? "Text.Secondary" : "Text.Primary");
        Column(grid, my ? Lang.T("Host") : Lang.T("Client"), "Client", 145);
        Column(grid, Lang.T("Database"), "Database", 115);
        Column(grid, my ? Lang.T("Command") : Lang.T("Application"), "Activity", 125);
        Column(grid, Lang.T("State"), "State", 105);
        if (!my) Column(grid, Lang.T("Wait"), "Wait", 115);
        Styled(my ? Lang.T("Time (s)") : Lang.T("Duration (s)"), "Seconds", 155,
            r => r.Seconds.ToString(), r => r.Seconds > 600 ? "Text.Error" : r.Seconds > 60 ? "Text.Warning" : "Text.Primary");
        Column(grid, Lang.T("Query"), "Query", 0);
        SetDock(value, Dock.Right);
        Children.Add(value);
        Children.Add(grid);
        grid.ContextMenu = new ContextMenu();
        grid.AddHandler(PointerPressedEvent, (_, e) => {
            if (e.GetCurrentPoint(grid).Properties.IsRightButtonPressed && e.Source is Control control)
                grid.SelectedItem = control.FindAncestorOfType<DataGridRow>()?.DataContext;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        void Action(string key, string icon, Func<ServerSession, Task> run, bool stop = false)
        {
            var button = ButtonIcons.Tool(key, icon);
            var item = new MenuItem { Header = Lang.T(key) };
            if (stop) button.Classes.Add("danger");
            void Update()
            {
                item.IsEnabled = button.IsEnabled = Selected is { } r && (stop ? !r.Self : r.Query.Length > 0);
                var tip = stop && Selected?.Self == true ? Lang.T("Cannot stop this connection.") : Lang.T(key);
                ToolTip.SetTip(button, tip);
                ToolTip.SetTip(item, tip);
            }
            Update();
            grid.SelectionChanged += (_, _) => Update();
            button.Click += async (_, _) => { if (Selected is { } r) await run(r); };
            item.Click += async (_, _) => { if (Selected is { } r) await run(r); };
            Bar.Children.Add(button);
            grid.ContextMenu.Items.Add(item);
        }
        Action("Cancel query", ButtonIcons.Stop, r => Stop(r,false), true);
        Action("Kill session", ButtonIcons.Disconnect, r => Stop(r,true), true);
        Action("Copy query", ButtonIcons.CopyQuery, r => Owner.CopyText(r.Query));
        Action("Open query in console", ButtonIcons.Terminal, r => {
            Owner.NewConsole(Session, null, r.Query);
            return Task.CompletedTask;
        });
        grid.SelectionChanged += (_, _) => { if (value.IsVisible) value.Show(Lang.T("Query"), Selected?.Query); };
        grid.AddHandler(KeyDownEvent, (_, e) => {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.Shift) return;
            e.Handled = true;
            value.IsVisible = !value.IsVisible;
            if (value.IsVisible) value.Show(Lang.T("Query"), Selected?.Query);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    internal void Display(List<ServerSession> data) { rows = data; Filter(); }

    void Filter()
    {
        var id = Selected?.Id;
        string term = filter.Text ?? "";
        var shown = rows.Where(r => !(idle.IsChecked == true && r.Idle) && (mine.IsChecked != true || r.Mine)
            && new[] { r.User, r.Database, r.Query }.Any(s => s.Contains(term, StringComparison.OrdinalIgnoreCase))).ToList();
        grid.ItemsSource = shown;
        grid.SelectedItem = shown.FirstOrDefault(r => r.Id == id);
    }

    // Work, not Run: auto refresh would otherwise evict the rest of the capped operation log.
    public override Task Refresh() => Refresh(quiet: false);

    internal Task Refresh(bool quiet) => Owner.Work(Session, async token =>
        Display(await Ops.Sessions(Db, token)), quiet);

    internal string StopMessage(ServerSession row, bool kill) => Banner(row.Database) + "\n\n" + (kill
        ? Lang.T("Close session {0} ({1})? Its open transaction is rolled back.", row.Id, row.User)
        : Lang.T("Cancel the query of session {0} ({1})?", row.Id, row.User));

    async Task Stop(ServerSession row, bool kill)
    {
        string key = kill ? "Kill session" : "Cancel query";
        string message = StopMessage(row, kill);
        if (row.Self || !await Dialogs.Confirm(Owner, Lang.T(key), message, key, true)) return;
        // A side connection: the session's own queue may be stuck behind the very query being cancelled.
        long? own = rows.FirstOrDefault(r => r.Self)?.Id;
        await Owner.RunJob(Session, $"{Lang.T(key)} {row.Id}", (_, db, token) => Ops.Stop(db, row.Id, kill, token, own));
        await Refresh();
    }
}
