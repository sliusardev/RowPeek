using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

internal sealed class UsersPage : ServerPage
{
    readonly ListBox users = new() { Width = 245 };
    readonly CheckBox system = Check("Show system roles");
    readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10) };
    readonly ResultGrid grants = new() { SelectionMode = DataGridSelectionMode.Single };
    readonly TextBox raw = new() { IsReadOnly = true, MaxHeight = 180, TextWrapping = TextWrapping.Wrap, FontFamily = DataPage.Mono };
    readonly Expander statements = new() { Header = Lang.T("Show GRANT statements") };
    List<Account> accounts = [];
    Account? Selected => users.SelectedItem as Account;
    Permission? GrantRow => grants.SelectedItem as Permission;

    public UsersPage(MainWindow owner, MainWindow.Session session) : base(owner, session, Lang.T("Users and roles"))
    {
        if (!Ops.My) Bar.Children.Add(system);
        system.IsCheckedChanged += (_, _) => Filter();
        SetDock(users, Dock.Left);
        Children.Add(users);
        SetDock(details, Dock.Top);
        Children.Add(details);
        statements.Content = raw;
        statements.IsVisible = Ops.My;
        SetDock(statements, Dock.Bottom);
        Children.Add(statements);
        Column(grants, Lang.T("Object"), "Object", 325);
        Column(grants, Lang.T("Privileges"), "Rights", 0);
        grants.ContextMenu = null;
        Children.Add(grants);
        users.SelectionChanged += async (_, _) => {
            details.Text = Selected?.Details;
            Display([]);
            if (Selected is not { } u) return;
            await Session.WhenIdle;
            if (Selected != u || Session.Database == null) return;
            await Owner.Run(Session, $"{Title} · {u.Label}", async (_, token) => {
                var rows = await Ops.Privileges(Db, u, token);
                if (Selected == u) Display(rows);
            });
        };
        void Action(string key, Func<Account?,Task<AdminSql?>> edit, bool create = false, bool revoke = false, bool danger = false, bool password = false)
        {
            var button = Dialogs.Action(key, danger, danger);
            button.Margin = new Thickness(3,0);
            Bar.Children.Add(button);
            void Update()
            {
                bool locked = Ops.Locked || revoke && GrantRow?.Target is { } t && Ops.LockedTarget(t);
                bool role = password && Selected?.Role == true;
                button.IsEnabled = !locked && !role && (create || Selected != null) && (!revoke || GrantRow?.Target != null);
                ToolTip.SetTip(button, locked ? Lang.T("Read-only") : role ? Lang.T("A role has no password.") : null);
            }
            users.SelectionChanged += (_, _) => Update();
            grants.SelectionChanged += (_, _) => Update();
            Update();
            button.Click += async (_, _) => {
                if (Ops.Locked || Session.Busy) return;
                var u = create ? null : Selected;
                if (await edit(u) is not { } sql) return;
                if (!await SqlPreviewDialog.Show(Owner, Lang.T(key), Banner(u?.Label), new(sql.Display,null),
                    danger: danger || revoke, enterConfirms: false)) return;
                await Owner.Run(Session, Lang.T(key), async (log, token) => {
                    await Ops.Apply(Db, sql, log, token);
                    DisplayAccounts(await Ops.Users(Db, token));
                });
            };
        }
        Action("New user…", _ => Edit(null).ShowDialog<AdminSql?>(Owner), create: true);
        Action("Grant privileges…", async u => {
            List<GrantTarget>? targets = null;
            await Owner.Run(Session, Lang.T("Grant privileges…"), async (_, token) => targets = await Ops.Targets(Db, token));
            targets?.RemoveAll(Ops.LockedTarget);
            return targets == null ? null : await Grant(u!, targets).ShowDialog<AdminSql?>(Owner);
        });
        Action("Revoke…", u => Grant(u!, [GrantRow!.Target!], GrantRow).ShowDialog<AdminSql?>(Owner), revoke: true);
        Action("Change password…", u => Edit(u).ShowDialog<AdminSql?>(Owner), password: true);
        Action("Drop user…", u => Edit(u, true).ShowDialog<AdminSql?>(Owner), danger: true);
    }

    public override Task Refresh() => Owner.Run(Session, Title, async (_, token) => {
        DisplayAccounts(await Ops.Users(Db, token));
    });

    internal void Display(List<Permission> rows)
    {
        grants.ItemsSource = rows;
        raw.Text = string.Join("\n", rows.Select(x => x.Raw));
    }

    internal void DisplayAccounts(List<Account> data) { accounts = data; Filter(); }

    void Filter()
    {
        var previous = Selected;
        var visible = accounts.Where(a => Ops.My || system.IsChecked == true ||
            !a.Name.StartsWith("pg_", StringComparison.Ordinal)).ToList();
        users.SelectedItem = null;
        users.ItemsSource = visible;
        users.SelectedItem = visible.FirstOrDefault(a => a.Name == previous?.Name && a.Host == previous.Host && a.Role == previous.Role) ?? visible.FirstOrDefault();
    }

    static Window Form(string title, StackPanel body, Func<AdminSql?> build)
    {
        var cancel = Dialogs.Action("Cancel", false);
        var review = Dialogs.Action("Review SQL", true);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "Text.Error");
        body.Children.Add(error);
        var window = Dialogs.Shell(title, body, cancel, review);
        window.Width = 510;
        cancel.Click += (_, _) => window.Close();
        review.Click += (_, _) => {
            if (build() is { } sql) window.Close(sql);
            else error.Text = Lang.T("Check the entered values.");
        };
        return window;
    }

    Window Edit(Account? user, bool drop = false)
    {
        var body = new StackPanel { Spacing = 10 };
        var name = new TextBox();
        if (user != null) body.Children.Add(Dialogs.Plain(user.Label));
        if (drop)
        {
            if (!Ops.My) body.Children.Add(new TextBlock { Text = Lang.T("Roles that own objects cannot be dropped."), TextWrapping = TextWrapping.Wrap });
            body.Children.Add(Dialogs.Labeled(Lang.T("Type the name to confirm"), name));
            return Form(Lang.T("Drop user…"), body, () => name.Text == user!.Name ? Ops.Drop(user) : null);
        }
        var host = new TextBox { Text = "%" };
        var password = new TextBox { PasswordChar = '•' };
        var repeat = new TextBox { PasswordChar = '•' };
        var login = Check("Login", true);
        var db = Check("Create DB");
        var role = Check("Create role");
        var super = Check("Superuser");
        var tls = Check("Require TLS");
        if (user == null)
        {
            body.Children.Add(Dialogs.Labeled(Lang.T("Name"), name));
            if (Ops.My) body.Children.Add(Dialogs.Labeled(Lang.T("Host"), host));
            else body.Children.Add(new WrapPanel { Children = { login, db, role, super } });
        }
        body.Children.Add(Dialogs.Labeled(Lang.T("Password"), password));
        body.Children.Add(Dialogs.Labeled(Lang.T("Repeat password"), repeat));
        if (user == null && Ops.My) body.Children.Add(tls);
        return Form(user == null ? Lang.T("New user…") : Lang.T("Change password…"), body, () => {
            if (user == null && (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(host.Text))
                || string.IsNullOrEmpty(password.Text) || password.Text != repeat.Text
                || (name.Text + host.Text + password.Text).Contains('\0')) return null;
            return Ops.Password(user ?? new(name.Text!, host.Text!), password.Text, user == null,
                login.IsChecked == true, db.IsChecked == true, role.IsChecked == true, super.IsChecked == true, tls.IsChecked == true);
        });
    }

    internal Window Grant(Account user, List<GrantTarget> targets, Permission? revoke = null)
    {
        var levels = targets.Select(t => t.Kind).Distinct().OrderBy(k => k == "TABLE" ? 0 : 1).ToList();
        var level = new ComboBox { ItemsSource = levels.Select(k => k switch {
            "SERVER" => Lang.T("Server"), "DATABASE" => Lang.T("Database"), "SCHEMA" => Lang.T("Schema"),
            "ALL TABLES" => Lang.T("All tables in schema"), _ => Lang.T("Table")
        }).ToList(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var target = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 320 };
        var rights = new WrapPanel();
        var option = Check("With grant option");
        option.IsVisible = revoke == null;
        var defaults = Check("Alter default privileges");
        var body = new StackPanel { Spacing = 12, Children = { Dialogs.Plain(user.Label),
            Dialogs.Labeled(Lang.T("Scope"), level), Dialogs.Labeled(Lang.T("Object"), target), rights, option, defaults } };
        void Update()
        {
            rights.Children.Clear();
            if (target.SelectedItem is not GrantTarget t) return;
            defaults.IsVisible = t.Kind == "ALL TABLES";
            foreach (var right in Ops.Options(t))
            {
                var box = new CheckBox { Content = right, Width = 148, IsChecked = revoke?.Rights.Split(", ").Contains(right) == true };
                rights.Children.Add(box);
            }
        }
        target.SelectionChanged += (_, _) => Update();
        void Objects()
        {
            target.ItemsSource = targets.Where(t => t.Kind == levels.ElementAtOrDefault(level.SelectedIndex)).ToList();
            target.SelectedIndex = 0;
            Update();
        }
        level.SelectionChanged += (_, _) => Objects();
        Objects();
        return Form(revoke == null ? Lang.T("Grant privileges…") : Lang.T("Revoke…"), body, () => {
            var selected = rights.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Content!).ToArray();
            if (selected.Length == 0 || target.SelectedItem is not GrantTarget t) return null;
            if (selected.Contains("ALL PRIVILEGES")) selected = ["ALL PRIVILEGES"];
            return Ops.Grant(user, t, selected, revoke != null, option.IsChecked == true, defaults.IsChecked == true);
        });
    }
}
