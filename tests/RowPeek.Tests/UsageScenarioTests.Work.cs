using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public partial class UsageScenarioTests
{
    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Compare_dev_with_prod_and_apply_the_migration(string engine)
    {
        using var lab = await Lab.Start(engine, "compare");
        var w = lab.Window;
        var prodProfile = lab.Second("prod");
        string prodSchema = engine == "sqlite" ? "main" : Lab.Scratch + "_prod";
        // Work done on dev that prod does not have yet.
        lab.Exec($"ALTER TABLE {lab.T("customers")} ADD COLUMN phone varchar(30)");
        lab.Exec($"CREATE INDEX ix_orders_status ON {lab.T("orders")} (status)");
        lab.Exec($"CREATE TABLE {lab.T("coupons")} (id int PRIMARY KEY, code varchar(20) NOT NULL)");
        await lab.RefreshTree();
        var prod = w.AddSession(prodProfile);
        await w.Connect(prod);
        await lab.Idle();
        var compare = lab.MenuItem(lab.SchemaItem(lab.Session, lab.Schema), "Compare with…");
        var picker = await lab.WaitForDialog();
        var combos = picker.GetVisualDescendants().OfType<ComboBox>().ToList();
        combos[1].SelectedItem = combos[1].Items.OfType<SchemaChoice>().Single(c => c.Session == prod && c.Schema.Equals(prodSchema, StringComparison.OrdinalIgnoreCase));
        lab.ShotOf(picker, "picker");
        await lab.Click(Lab.Primary(picker));
        var page = await lab.WaitFor(() => w.tabs.SelectedContent as ComparePage);
        await compare;
        lab.Shot("differences");
        var script = page.GetVisualDescendants().OfType<TextEditor>().Last().Text;
        Assert.Contains("phone", script);
        Assert.Contains("ix_orders_status", script);
        Assert.Contains("coupons", script);
        await lab.Click(lab.Tool(page, "Open in console"));
        var console = Assert.IsType<ConsolePage>(w.tabs.SelectedContent);
        Assert.Same(prod, ((MainWindow.Document)((TabItem)w.tabs.SelectedItem!).Tag!).Session);
        await lab.Click(console.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll")), prod);
        Assert.True(prod.StatusTone != "Text.Error", prod.Status?.Invoke());
        lab.Shot("migrated");
        Assert.Equal(0, lab.CountIn(prodProfile, prodSchema, "coupons"));
        // Comparing again finds nothing left to do.
        var again = lab.MenuItem(lab.SchemaItem(lab.Session, lab.Schema), "Compare with…");
        picker = await lab.WaitForDialog();
        combos = picker.GetVisualDescendants().OfType<ComboBox>().ToList();
        combos[1].SelectedItem = combos[1].Items.OfType<SchemaChoice>().Single(c => c.Session == prod && c.Schema.Equals(prodSchema, StringComparison.OrdinalIgnoreCase));
        await lab.Click(Lab.Primary(picker));
        var second = await lab.WaitFor(() => w.tabs.SelectedContent is ComparePage p && p != page ? p : null);
        await again;
        lab.Shot("in-sync");
        Assert.Equal("", second.GetVisualDescendants().OfType<TextEditor>().Last().Text.Trim());
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Cancel_a_long_query_and_give_a_colleague_access(string engine)
    {
        using var lab = await Lab.Start(engine, "server");
        var w = lab.Window;
        var menu = w.ContextMenuFor(lab.Session.Node).Items.OfType<MenuItem>().Select(i => i.Header as string).ToList();
        if (engine == "sqlite")
        {
            // A file has no server: the menu does not offer server pages at all.
            Assert.DoesNotContain(Lang.T("Server sessions"), menu);
            Assert.DoesNotContain(Lang.T("Users and roles"), menu);
            return;
        }
        // A colleague's report runs for minutes.
        using var other = lab.Session.Profile.CreateConnection();
        other.Open();
        using var slow = other.CreateCommand();
        slow.CommandText = lab.MySql ? "SELECT SLEEP(60) AS slow_report" : "SELECT pg_sleep(60) AS slow_report";
        var started = DateTime.UtcNow;
        var running = Task.Run(async () => { try { await slow.ExecuteScalarAsync(); } catch (Exception) { /* cancelled */ } });
        await Task.Delay(500);
        await w.OpenServer(lab.Session, false);
        await lab.Idle();
        var sessions = Assert.IsType<SessionsPage>(w.tabs.SelectedContent);
        var grid = sessions.GetVisualDescendants().OfType<DataGrid>().Single();
        var row = grid.ItemsSource!.Cast<ServerSession>().Single(r => r.Query.Contains("slow_report"));
        grid.SelectedItem = row;
        lab.Shot("sessions");
        // A narrow page scrolls; no column is squeezed below its width (State, Wait used to show "Stat", "Wai").
        Assert.All(grid.Columns, c => Assert.True(c.ActualWidth >= c.MinWidth - 0.5, $"{c.Header}: {c.ActualWidth} < {c.MinWidth}"));
        Assert.True(grid.Columns[^1].ActualWidth >= 320);
        var cancel = lab.Click(lab.Tool(sessions, "Cancel query"));
        var confirm = await lab.WaitForDialog();
        lab.ShotOf(confirm, "cancel-confirm");
        await lab.Click(Lab.Primary(confirm));
        await cancel;
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(30));
        lab.Shot("cancelled");
        // A new account for a colleague who may read the orders.
        lab.Exec(lab.MySql ? "DROP USER IF EXISTS 'rp_colleague'@'%'" : "DROP ROLE IF EXISTS rp_colleague");
        try
        {
            await w.OpenServer(lab.Session, true);
            await lab.Idle();
            var users = Assert.IsType<UsersPage>(w.tabs.SelectedContent);
            var add = lab.Click(users.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Lang.T("New user…"))));
            var form = await lab.WaitForDialog();
            var boxes = form.GetVisualDescendants().OfType<TextBox>().ToList();
            boxes[0].Text = "rp_colleague";
            boxes[^2].Text = boxes[^1].Text = "S3cret-pass";
            lab.ShotOf(form, "new-user");
            await lab.Click(Lab.Primary(form));
            var review = await lab.WaitForDialog();
            lab.ShotOf(review, "new-user-sql");
            await lab.Click(Lab.Primary(review));
            await add;
            await lab.Idle();
            Assert.Null(lab.Error());
            var list = users.GetVisualDescendants().OfType<ListBox>().First();
            list.SelectedItem = list.Items.OfType<Account>().Single(a => a.Name == "rp_colleague");
            await lab.Idle();
            var grant = lab.Click(users.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Lang.T("Grant privileges…"))));
            var grantForm = await lab.WaitForDialog();
            var target = grantForm.GetVisualDescendants().OfType<ComboBox>().ElementAt(1);
            target.SelectedItem = target.Items.OfType<GrantTarget>().First(t => t.Kind == "TABLE" && t.Table == "orders" && t.Schema == Lab.Scratch);
            await lab.Idle();
            grantForm.GetVisualDescendants().OfType<CheckBox>().First(c => Equals(c.Content, "SELECT")).IsChecked = true;
            lab.ShotOf(grantForm, "grant");
            await lab.Click(Lab.Primary(grantForm));
            var grantSql = await lab.WaitForDialog();
            await lab.Click(Lab.Primary(grantSql));
            await grant;
            await lab.Idle();
            Assert.Null(lab.Error());
            lab.Shot("granted");
            var colleague = lab.Session.Profile with { User = "rp_colleague", Database = lab.MySql ? Lab.Scratch : lab.Session.Profile.Database };
            colleague.Password = "S3cret-pass";
            using var db = colleague.CreateConnection();
            db.Open();
            using var read = db.CreateCommand();
            read.CommandText = $"SELECT count(*) FROM {lab.T("orders")}";
            Assert.Equal(lab.Count("orders"), Convert.ToInt32(await read.ExecuteScalarAsync()));
            read.CommandText = $"SELECT count(*) FROM {lab.T("customers")}";
            await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => read.ExecuteScalarAsync());
        }
        finally
        {
            if (lab.Postgres) lab.Exec($"DROP OWNED BY rp_colleague");
            lab.Exec(lab.MySql ? "DROP USER IF EXISTS 'rp_colleague'@'%'" : "DROP ROLE IF EXISTS rp_colleague");
        }
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Work_with_two_connections_side_by_side(string engine)
    {
        using var lab = await Lab.Start(engine, "panes");
        var w = lab.Window;
        var prod = w.AddSession(lab.Second("prod"));
        await w.Connect(prod);
        await lab.Idle();
        string prodSchema = engine == "sqlite" ? "main" : Lab.Scratch + "_prod";
        await w.OpenTable(lab.Session, lab.Name("customers"));
        var devTab = (TabItem)w.tabs.SelectedItem!;
        var console = w.NewConsole(lab.Session, null, "SELECT count(*) FROM orders")!;
        await w.OpenTable(prod, new(prodSchema, "customers"));
        await lab.Idle();
        var prodTab = (TabItem)w.tabs.SelectedItem!;
        // Each tab says which connection it belongs to.
        Assert.Contains("@shop", TabText(devTab));
        Assert.Contains("@prod", TabText(prodTab));
        w.SplitTab(prodTab, false);
        await lab.Idle();
        Assert.Equal((0, 1), (w.PaneOf(devTab), w.PaneOf(prodTab)));
        lab.Shot("split");
        // The console goes to the other pane by dragging; then the panes stack.
        var consoleTab = w.tabs.Items.OfType<TabItem>().Single(t => t.Content == console);
        w.DropTab(consoleTab, false, false);
        Assert.Equal(1, w.PaneOf(consoleTab));
        w.SplitTab(devTab, true);
        await lab.Idle();
        lab.Shot("stacked");
        // Ctrl+Tab goes through the documents.
        w.Activate(devTab);
        lab.Key(Key.Tab, RawInputModifiers.Control);
        Assert.NotSame(devTab, w.tabs.SelectedItem);
        // Closing everything and the connections, then coming back.
        foreach (var tab in w.tabs.Items.OfType<TabItem>().ToList()) w.CloseTab(tab);
        Assert.Empty(w.tabs.Items);
        await w.Disconnect(lab.Session);
        await w.Disconnect(prod);
        lab.Shot("closed");
        await w.Connect(prod);
        await lab.Idle();
        Assert.NotNull(prod.Database);
        await w.OpenTable(prod, new(prodSchema, "orders"));
        await lab.Idle();
        Assert.NotEmpty(lab.Page("orders").Rows());
        lab.Shot("reconnected");
        Assert.Null(lab.Error());
    }

    private static string TabText(TabItem tab) => string.Concat(((TextBlock)((Grid)tab.Header!).Children[1]).Inlines!
        .OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task A_read_only_production_connection_refuses_changes_clearly(string engine)
    {
        using var lab = await Lab.Start(engine, "readonly", connect: false);
        var w = lab.Window;
        var p = lab.Session.Profile;
        var production = p with { ReadOnly = true, Tier = DeploymentTier.Production, Color = ConnectionColor.Red, Name = "prod" };
        production.Password = p.Password;
        lab.Session.Profile = production;
        await w.Connect(lab.Session);
        await lab.Idle();
        Assert.NotNull(lab.Session.Database);
        await w.OpenTable(lab.Session, lab.Name("orders"));
        await lab.Idle();
        var page = lab.Page("orders");
        Assert.True(page.Locked);
        Assert.False(page.addRow.IsEffectivelyEnabled);
        Assert.False(page.removeRow.IsEffectivelyEnabled);
        lab.Shot("table");
        var tableMenu = w.ContextMenuFor(lab.TableItem(lab.Session, "orders")).Items.OfType<MenuItem>().ToList();
        Assert.False(tableMenu.Single(i => Equals(i.Header, Lang.T("Drop table…"))).IsEnabled);
        Assert.False(tableMenu.Single(i => Equals(i.Header, Lang.T("Import CSV…"))).IsEnabled);
        // Reading works; a change typed in the console is refused before it reaches the server.
        var console = w.NewConsole(lab.Session, null, $"SELECT count(*) FROM orders;\nDELETE FROM orders WHERE id = 1;")!;
        await lab.Idle();
        var editor = console.GetVisualDescendants().OfType<TextEditor>().First();
        editor.TextArea.Focus();
        editor.CaretOffset = 3;
        await lab.Press(Key.Enter, RawInputModifiers.Control);
        if (lab.Window.OwnedWindows.OfType<Window>().FirstOrDefault(x => x.IsVisible) is { } ask)
        {
            lab.ShotOf(ask, "confirm-select");
            await lab.Click(Lab.Primary(ask));
        }
        Assert.Null(lab.Error());
        Assert.Equal([lab.Count("orders").ToString()], console.results.Shown!.Rows.Single());
        editor.CaretOffset = editor.Text.Length - 3;
        await lab.Press(Key.Enter, RawInputModifiers.Control);
        await lab.Idle();
        lab.Shot("delete-refused");
        foreach (var dialog in lab.Window.OwnedWindows.OfType<Window>().Where(x => x.IsVisible).ToList()) dialog.Close();
        Assert.Equal("1", lab.Scalar($"SELECT count(*) FROM {lab.T("orders")} WHERE id = 1"));
        string said = string.Join(" | ", console.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Where(t => !string.IsNullOrEmpty(t)))
            + " | " + lab.Session.Status?.Invoke();
        Assert.True(said.Contains(Lang.T("read-only"), StringComparison.OrdinalIgnoreCase), said);
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Switch_theme_language_and_density_in_a_small_window(string engine)
    {
        using var lab = await Lab.Start(engine, "settings");
        var w = lab.Window;
        string language = Lang.Current, theme = UiSettings.Theme, density = UiSettings.Compact ? "compact" : "comfortable";
        try
        {
            await w.OpenTable(lab.Session, lab.Name("customers"));
            await lab.Idle();
            await lab.Click(w.settingsButton);
            w.language.SelectedIndex = Array.FindIndex(Lang.Languages, x => x.Code == "uk");
            w.densityMode.SelectedIndex = 1;
            w.themeMode.SelectedIndex = Array.FindIndex(AppTheme.Variants, v => v.Code == "light");
            lab.Shot("settings");
            await lab.Click(w.saveSettings);
            Assert.Equal("uk", Lang.Current);
            Assert.True(UiSettings.Compact);
            lab.Shot("saved");
            lab.Key(Key.Escape);
            await lab.Idle();
            Assert.True(w.workspace.IsVisible);
            // The window made small: everything that matters still fits.
            w.Width = 820;
            w.Height = 520;
            await lab.Idle();
            lab.Shot("small");
            var page = lab.Page("customers");
            foreach (var tool in new Control[] { page.save, page.addRow, page.refresh })
                Assert.True(tool.IsEffectivelyVisible && tool.Bounds.Width > 0 && tool.TranslatePoint(default, w) is { } at && at.X + tool.Bounds.Width <= w.Bounds.Width,
                    $"{ToolTip.GetTip(tool)} is outside the window");
            await w.NewTable(lab.Session, lab.Schema);
            await lab.Idle();
            lab.Shot("small-new-table");
            // The side panels lent their width to the document, and take it back when the window grows.
            var explorer = w.workspace.ColumnDefinitions[0];
            Assert.True(explorer.ActualWidth <= 242, $"explorer {explorer.ActualWidth}");
            var panes = w.tabs.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "Panes");
            Assert.True(panes.Bounds.Width >= w.Bounds.Width * 0.55, $"document {panes.Bounds.Width} of {w.Bounds.Width}");
            w.Width = 1400;
            w.Height = 860;
            await lab.Idle();
            Assert.Equal(UiSettings.ExplorerWidth, explorer.ActualWidth, 0.5);
        }
        finally
        {
            Lang.Save(language);
            UiSettings.SaveDensity(density);
            UiSettings.SaveTheme(theme);
            AppTheme.Apply(Avalonia.Application.Current!, theme);
        }
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task The_connection_breaks_in_the_middle_of_work(string engine)
    {
        using var lab = await Lab.Start(engine, "dropped");
        var w = lab.Window;
        await w.OpenTable(lab.Session, lab.Name("customers"));
        await lab.Idle();
        var page = lab.Page("customers");
        page.Rows()[0][page.Column("name")].Set("Unsaved edit");
        if (engine == "sqlite")
        {
            // Another program holds the file: the save waits, then says so; the edit stays.
            lab.Exec("BEGIN EXCLUSIVE");
            try
            {
                var waited = System.Diagnostics.Stopwatch.StartNew();
                await lab.Save(page);
                lab.Shot("locked");
                // A short wait, then a reason the user can act on (not "database is locked").
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(12), $"waited {waited.Elapsed}");
                Assert.Contains(Lang.T("Another program or connection is writing to the database file. Try again when it has finished."), lab.Error());
                Assert.True(page.HasChanges);
            }
            finally { lab.Exec("ROLLBACK"); }
            await lab.Save(page);
            Assert.Null(lab.Error());
            Assert.Equal("Unsaved edit", lab.Scalar($"SELECT name FROM {lab.T("customers")} WHERE id = 1"));
            return;
        }
        // The server drops the session (a restart, a network cut, an admin).
        string id = await lab.SessionId();
        lab.Exec(lab.MySql ? $"KILL {id}" : $"SELECT pg_terminate_backend({id})");
        await Task.Delay(300);
        await lab.Save(page);
        lab.Shot("save-failed");
        Assert.NotNull(lab.Error());
        Assert.True(page.HasChanges, "the edit must survive a lost connection");
        Assert.Equal("Status.Lost", lab.Dot());
        // Trying again reconnects and saves.
        await lab.Save(page);
        lab.Shot("retried");
        Assert.Null(lab.Error());
        Assert.Equal("Status.Connected", lab.Dot());
        Assert.False(page.HasChanges);
        Assert.Equal("Unsaved edit", lab.Scalar($"SELECT name FROM {lab.T("customers")} WHERE id = 1"));
    }
}
