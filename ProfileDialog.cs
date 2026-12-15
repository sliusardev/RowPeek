using Avalonia;
using Avalonia.Input.Platform;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;

namespace RowPeek;

internal sealed class ProfileDialog : Window
{
    /// "~/.ssh/id_ed25519" → the user's home folder.
    internal static string ExpandHome(string path) => path.StartsWith("~/") || path.StartsWith("~\\")
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
        : path;

    internal Action<string> ApplyUrl { get; }
    internal readonly TextBox url, host;
    internal readonly CheckBox readOnly, noHistory;
    internal readonly ComboBox color;
    internal readonly CheckBox useSsh, savePassword, saveSshPassword;
    internal readonly TextBox sshHost, sshPort, sshUser, sshKey, sshPassword;
    internal readonly Button forgetKey;
    /// The Advanced part: shown or folded away by the toggle above it.
    internal readonly StackPanel advanced;
    internal readonly TextBox connectTimeout, queryTimeout, parameters;
    internal readonly TextBlock parameterProblems;
    /// The profile the fields describe, or null (with a message) when one is invalid; true requires a name.
    internal Func<bool, Profile?> Read { get; }
    private string? fingerprint;

    public ProfileDialog(Profile? original)
    {
        Title = original == null ? Lang.T("New connection") : Lang.T("Connection settings");
        Width = 500;
        var body = new StackPanel { Spacing = 14 };
        TextBox Input(string value) => new() { Text = value };
        // Two fields on one line, such as host and port: the second keeps a fixed width.
        Grid Pair(Control left, Control right, double rightWidth)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"*,{rightWidth}"), ColumnSpacing = 10 };
            Grid.SetColumn(right, 1);
            grid.Children.Add(left);
            grid.Children.Add(right);
            return grid;
        }
        // A text field with a folder button at its right edge.
        DockPanel WithBrowse(TextBox box, Button button)
        {
            button.Margin = new Thickness(6, 0, 0, 0);
            ButtonIcons.Set(button, ButtonIcons.Folder);
            button.Bind(ToolTip.TipProperty, Lang.Label("Browse…"));
            DockPanel.SetDock(button, Dock.Right);
            return new DockPanel { Children = { button, box } };
        }
        TextBlock Hint(string text, double indent = 0) => new()
        {
            Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(indent, 0, 0, 0), Classes = { "muted" }
        };
        CheckBox Option(string text, bool value) => new() { Content = text, IsChecked = value, Padding = new Thickness(8, 0, 0, 0), MinHeight = 22 };

        url = new TextBox { Watermark = "postgres://user:password@host:5432/database", PasswordChar = '●' };
        var fill = new Button { Content = Lang.T("Fill fields"), Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(fill, Dock.Right);
        var notice = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12, IsVisible = false };
        body.Children.Add(new StackPanel
        {
            Spacing = 4,
            Children = { Dialogs.Labeled(Lang.T("URL"), new DockPanel { Children = { fill, url } }), notice }
        });
        var name = Input(original?.Name ?? "");
        var engine = new ComboBox { ItemsSource = Enum.GetValues<Engine>(), SelectedItem = original?.Engine ?? Engine.MySQL, HorizontalAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(Pair(Dialogs.Labeled(Lang.T("Connection name"), name), Dialogs.Labeled(Lang.T("Database engine"), engine), 150));

        var network = new StackPanel { Spacing = 14 };
        body.Children.Add(network);
        host = Input(original?.Host ?? "127.0.0.1");
        var port = Input((original?.Port ?? 3306).ToString());
        network.Children.Add(Pair(Dialogs.Labeled(Lang.T("Host"), host), Dialogs.Labeled(Lang.T("Port"), port), 96));
        // "Remember" sits under each password: passwords live in the operating system's store, never in RowPeek's own
        // files. One setting covers all passwords of the connection.
        var store = Secrets.Store;
        CheckBox Remember()
        {
            var box = Option(Lang.T("Remember"), store != null && (original?.SavePassword ?? false));
            box.IsEnabled = store != null;
            box.HorizontalAlignment = HorizontalAlignment.Left;
            ToolTip.SetShowOnDisabled(box, true);
            ToolTip.SetTip(box, store != null
                ? Lang.T("When ticked, the passwords of this connection, SSH included, are kept in {0}.", store.Name)
                : Lang.T("No password store was found on this system, so passwords are kept for this session only."));
            return box;
        }
        savePassword = Remember();
        saveSshPassword = Remember();
        savePassword.IsCheckedChanged += (_, _) => saveSshPassword.IsChecked = savePassword.IsChecked;
        saveSshPassword.IsCheckedChanged += (_, _) => savePassword.IsChecked = saveSshPassword.IsChecked;
        var user = Input(original?.User ?? "root");
        var password = Input(original?.Password ?? "");
        password.PasswordChar = '●';
        var userField = Dialogs.Labeled(Lang.T("User"), user);
        userField.VerticalAlignment = VerticalAlignment.Top;
        var passwordField = Dialogs.Labeled(Lang.T("Password"), password);
        passwordField.Children.Add(savePassword);
        network.Children.Add(Pair(userField, passwordField, 190));
        var database = Input(original?.Database ?? "");
        network.Children.Add(Dialogs.Labeled(Lang.T("Database"), database));

        // Connection options, each with what it does underneath.
        var options = new StackPanel { Spacing = 10, Margin = new Thickness(0, 4, 0, 0) };
        network.Children.Add(new Border { Height = 1 }.Res(Border.BackgroundProperty, "Border.Divider"));
        network.Children.Add(options);
        var remote = Option(Lang.T("Remote server (TLS)"), original?.Remote ?? false);
        var verify = Option(Lang.T("Verify server certificate"), original?.VerifyServer ?? true);
        verify.Margin = new Thickness(28, -4, 0, 0);
        void SyncVerify() => verify.IsEnabled = remote.IsChecked == true;
        SyncVerify();
        remote.IsCheckedChanged += (_, _) => SyncVerify();
        options.Children.Add(remote);
        options.Children.Add(verify);

        var tls = new StackPanel { Spacing = 8, Margin = new Thickness(28, 0, 0, 0) };
        options.Children.Add(tls);
        Control PathField(string title, TextBox box, params string[] patterns)
        {
            var button = new Button();
            button.Click += async (_, _) =>
            {
                var paths = await StorageProvider.OpenFilePickerAsync(new()
                {
                    Title = title, FileTypeFilter = [new FilePickerFileType(title) { Patterns = patterns }, FilePickerFileTypes.All]
                });
                if (paths.FirstOrDefault()?.TryGetLocalPath() is string path) box.Text = path;
            };
            var field = Dialogs.Labeled(title, WithBrowse(box, button));
            tls.Children.Add(field);
            return field;
        }
        var ca = new TextBox { Text = original?.TlsCa };
        var cert = new TextBox { Text = original?.TlsCert };
        var keyBox = new TextBox { Text = original?.TlsKey };
        var keyPassword = new TextBox { PasswordChar = '●', Text = original?.TlsKeyPassword };
        PathField(Lang.T("CA certificate"), ca, "*.pem", "*.crt");
        var warning = Hint(Lang.T("The CA is not used while server verification is off."));
        warning.Res(TextBlock.ForegroundProperty, "Text.Warning");
        tls.Children.Add(warning);
        PathField(Lang.T("Client certificate"), cert, "*.pem", "*.crt", "*.pfx", "*.p12");
        var keyField = PathField(Lang.T("Client key"), keyBox, "*.pem", "*.key");
        var saveTlsPassword = Remember();
        savePassword.IsCheckedChanged += (_, _) => saveTlsPassword.IsChecked = savePassword.IsChecked;
        saveTlsPassword.IsCheckedChanged += (_, _) => savePassword.IsChecked = saveTlsPassword.IsChecked;
        var tlsPasswordField = Dialogs.Labeled(Lang.T("Key password"), keyPassword);
        tlsPasswordField.Children.Add(saveTlsPassword);
        tls.Children.Add(tlsPasswordField);
        void SyncTls()
        {
            tls.IsVisible = remote.IsChecked == true;
            keyField.IsVisible = !Profile.Bundle(cert.Text?.Trim());
            warning.IsVisible = verify.IsChecked != true && !string.IsNullOrWhiteSpace(ca.Text);
        }
        SyncTls();
        remote.IsCheckedChanged += (_, _) => SyncTls();
        verify.IsCheckedChanged += (_, _) => SyncTls();
        foreach (var box in new[] { ca, cert, keyBox })
            box.TextChanging += (_, _) =>
            {
                box.ClearValue(TextBox.BorderBrushProperty);
                SyncTls();
            };

        // SSH tunnel: the host and port above are then reached from the SSH server (often 127.0.0.1).
        var ssh = original?.Ssh;
        useSsh = Option(Lang.T("Connect through an SSH tunnel"), ssh != null);
        options.Children.Add(useSsh);
        var sshPanel = new StackPanel { Spacing = 12, Margin = new Thickness(28, -2, 0, 4) };
        options.Children.Add(sshPanel);
        sshPanel.Children.Add(Hint(Lang.T("The database host and port above are resolved on the SSH server, so a database on that machine is usually 127.0.0.1.")));
        sshHost = Input(ssh?.Host ?? "");
        sshPort = Input((ssh?.Port ?? 22).ToString());
        sshPanel.Children.Add(Pair(Dialogs.Labeled(Lang.T("SSH host"), sshHost), Dialogs.Labeled(Lang.T("SSH port"), sshPort), 96));
        sshUser = Input(ssh?.User ?? "");
        sshPanel.Children.Add(Dialogs.Labeled(Lang.T("SSH user"), sshUser));
        sshKey = new TextBox { Text = ssh?.KeyFile ?? "", Watermark = "~/.ssh/id_ed25519" };
        var browseKey = new Button();
        sshPanel.Children.Add(Dialogs.Labeled(Lang.T("Private key file · optional"), WithBrowse(sshKey, browseKey)));
        browseKey.Click += async (_, _) =>
        {
            var paths = await StorageProvider.OpenFilePickerAsync(new() { Title = Lang.T("Private key file · optional") });
            if (paths.FirstOrDefault()?.TryGetLocalPath() is string path) sshKey.Text = path;
        };
        sshPassword = Input(original?.SshPassword ?? "");
        sshPassword.PasswordChar = '●';
        var sshPasswordField = Dialogs.Labeled(Lang.T("SSH password or key passphrase"), sshPassword);
        sshPasswordField.Children.Add(saveSshPassword);
        sshPanel.Children.Add(sshPasswordField);
        fingerprint = ssh?.Fingerprint;
        var hostKey = new TextBlock { FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center };
        forgetKey = new Button { Content = Lang.T("Forget"), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(forgetKey, Dock.Right);
        var hostKeyRow = new DockPanel { Children = { forgetKey, hostKey } };
        sshPanel.Children.Add(hostKeyRow);
        void ShowHostKey()
        {
            hostKeyRow.IsVisible = fingerprint != null;
            hostKey.Text = Lang.T("Remembered host key: {0}", fingerprint ?? "");
        }
        ShowHostKey();
        forgetKey.Click += (_, _) => { fingerprint = null; ShowHostKey(); };
        // A different server has a different key: do not carry the old one over.
        foreach (var box in new[] { sshHost, sshPort })
            box.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBox.TextProperty && ssh != null && (sshHost.Text?.Trim() != ssh.Host || sshPort.Text?.Trim() != ssh.Port.ToString())) { fingerprint = null; ShowHostKey(); }
            };
        void SyncSsh() => sshPanel.IsVisible = useSsh.IsChecked == true;
        SyncSsh();
        useSsh.IsCheckedChanged += (_, _) => SyncSsh();

        var local = new StackPanel { Spacing = 14 };
        body.Children.Add(local);
        var file = Input(original?.Engine == Engine.SQLite ? original.Database : "");
        var browse = new Button();
        local.Children.Add(Dialogs.Labeled(Lang.T("SQLite file"), WithBrowse(file, browse)));
        browse.Click += async (_, _) =>
        {
            var paths = await StorageProvider.OpenFilePickerAsync(new() { Title = Lang.T("Open SQLite database") });
            if (paths.FirstOrDefault()?.TryGetLocalPath() is string path) file.Text = path;
        };
        local.Children.Add(new Border { Height = 1 }.Res(Border.BackgroundProperty, "Border.Divider"));
        void ShowFields()
        {
            local.IsVisible = Equals(engine.SelectedItem, Engine.SQLite);
            network.IsVisible = !local.IsVisible;
        }
        ShowFields();
        bool filling = false;
        engine.SelectionChanged += (_, _) =>
        {
            ShowFields();
            if (filling || !network.IsVisible) return;
            bool mysql = Equals(engine.SelectedItem, Engine.MySQL);
            port.Text = mysql ? "3306" : "5432";
            user.Text = mysql ? "root" : "postgres";
            database.Text = mysql ? "" : "postgres";
            password.Text = "";
        };
        // A label colour, such as red for production, marks the connection in the tree, the title bar and its tabs.
        color = new ComboBox
        {
            ItemsSource = Enum.GetValues<ConnectionColor>(), SelectedItem = original?.Color ?? ConnectionColor.None, Width = 170,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<ConnectionColor>((c, _) => ConnectionColors.Choice(c))
        };
        var tier = new ComboBox { ItemsSource = Enum.GetValues<DeploymentTier>().Select(t => Lang.T(t.ToString())).ToArray(),
            SelectedIndex = (int)(original?.Tier ?? DeploymentTier.None), HorizontalAlignment = HorizontalAlignment.Stretch };
        var safety = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        SafeMode? explicitSafety = original?.Safety;
        void SyncSafety()
        {
            var selected = explicitSafety;
            string[] labels = [Lang.T("Off"), Lang.T("Confirm changes"), Lang.T("Confirm every query")];
            safety.ItemsSource = new[] { Lang.T("Automatic ({0})", labels[(int)Profile.DefaultSafety((DeploymentTier)tier.SelectedIndex)]) }.Concat(labels).ToArray();
            safety.SelectedIndex = selected == null ? 0 : (int)selected + 1;
        }
        SyncSafety();
        safety.SelectionChanged += (_, _) => explicitSafety = safety.SelectedIndex <= 0 ? null : (SafeMode)(safety.SelectedIndex - 1);
        var colorHint = Hint(Lang.T("Marks the connection in the explorer, the title bar and its tabs; red for production, for example."));
        colorHint.VerticalAlignment = VerticalAlignment.Center;
        colorHint.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(color, Dock.Left);
        body.Children.Add(Dialogs.Labeled(Lang.T("Color"), new DockPanel { Children = { color, colorHint } }));
        body.Children.Add(Pair(Dialogs.Labeled(Lang.T("Environment"), tier), Dialogs.Labeled(Lang.T("Safe mode"), safety), 230));
        var red = new Button { Content = Lang.T("Use red") };
        var tip = new DockPanel();
        DockPanel.SetDock(red, Dock.Right);
        tip.Children.Add(red);
        tip.Children.Add(Hint(Lang.T("Tip: give production connections a colour, e.g. red.")));
        body.Children.Add(tip);
        void ShowTip() => tip.IsVisible = (DeploymentTier)tier.SelectedIndex == DeploymentTier.Production && color.SelectedItem is ConnectionColor.None;
        red.Click += (_, _) => color.SelectedItem = ConnectionColor.Red;
        color.SelectionChanged += (_, _) => ShowTip();
        tier.SelectionChanged += (_, _) => { SyncSafety(); ShowTip(); };
        ShowTip();
        readOnly = Option(Lang.T("Read-only connection"), original?.ReadOnly ?? false);
        body.Children.Add(new StackPanel
        {
            Spacing = 4, Margin = new Thickness(0, -4, 0, 0),
            Children = { readOnly, Hint(Lang.T("No edits, imports or drops; the server session is read-only too, so console SQL cannot change data."), 28) }
        });
        noHistory = Option(Lang.T("Do not keep query history"), original?.NoHistory ?? false);
        body.Children.Add(new StackPanel
        {
            Spacing = 4, Margin = new Thickness(0, -4, 0, 0),
            Children = { noHistory, Hint(Lang.T("Console SQL of this connection is not written to the query history, for production data or SQL with passwords."), 28) }
        });
        // Advanced: timeouts and extra driver options, folded away unless the connection already uses them.
        connectTimeout = Input((original?.ConnectTimeout ?? Profile.DefaultConnectTimeout).ToString());
        connectTimeout.Width = 120;
        connectTimeout.HorizontalAlignment = HorizontalAlignment.Left;
        queryTimeout = Input((original?.QueryTimeout ?? 0).ToString());
        queryTimeout.Width = 120;
        queryTimeout.HorizontalAlignment = HorizontalAlignment.Left;
        var connectField = Dialogs.Labeled(Lang.T("Connection timeout, s"), connectTimeout);
        var timeouts = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 16,
            Children = { connectField, Dialogs.Labeled(Lang.T("Console query timeout, s"), queryTimeout) }
        };
        parameters = new TextBox
        {
            Text = DriverParameters.Format(original?.DriverParameters), AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
            Height = 84, Watermark = Lang.T("key=value, one per line")
        };
        parameterProblems = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12, IsVisible = false };
        parameterProblems.Res(TextBlock.ForegroundProperty, "Text.Error");
        advanced = new StackPanel
        {
            Spacing = 12, Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                timeouts,
                Hint(Lang.T("Console queries that run longer are stopped; 0 means no limit.")),
                Dialogs.Labeled(Lang.T("Driver parameters"), parameters),
                parameterProblems,
                Hint(Lang.T("Passed to the driver as is. The host, port, user, password and database come from their own fields."))
            }
        };
        advanced.IsVisible = original != null && (original.ConnectTimeout != Profile.DefaultConnectTimeout || original.QueryTimeout != 0
            || original.DriverParameters is { Count: > 0 });
        var advancedToggle = new Button { Classes = { "disclosure" }, FontSize = 13 };
        void AdvancedLabel() => advancedToggle.Content = (advanced.IsVisible ? "▾  " : "▸  ") + Lang.T("Advanced");
        AdvancedLabel();
        advancedToggle.Click += (_, _) => { advanced.IsVisible = !advanced.IsVisible; AdvancedLabel(); };
        advanced.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) AdvancedLabel(); };
        body.Children.Add(new StackPanel { Margin = new Thickness(0, -4, 0, 0), Children = { advancedToggle, advanced } });
        void CheckParameters()
        {
            var problems = DriverParameters.Parse((Engine)engine.SelectedItem!, parameters.Text).Problems;
            parameterProblems.Text = string.Join("\n", problems);
            parameterProblems.IsVisible = problems.Count > 0;
            connectField.IsVisible = !Equals(engine.SelectedItem, Engine.SQLite); // a file has no server to wait for
        }
        CheckParameters();
        parameters.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) CheckParameters(); };
        engine.SelectionChanged += (_, _) => CheckParameters();

        void FillUrl(string text)
        {
            filling = true;
            try
            {
                var p = ConnectionUrl.Parse(text);
                engine.SelectedItem = p.Engine;
                if (p.Engine == Engine.SQLite) file.Text = p.Database;
                else
                {
                    host.Text = p.Host;
                    port.Text = p.Port.ToString();
                    if (p.User.Length > 0) user.Text = p.User;
                    if (p.Password.Length > 0) password.Text = p.Password;
                    if (p.Database.Length > 0) database.Text = p.Database;
                    if (p.HasTls || p.TlsCa != null || p.TlsCert != null || p.TlsKey != null)
                    {
                        ca.Text = p.TlsCa;
                        cert.Text = p.TlsCert;
                        keyBox.Text = p.TlsKey;
                        keyPassword.Text = "";
                        remote.IsChecked = true;
                        verify.IsChecked = true;
                    }
                    if (p.HasTls)
                    {
                        remote.IsChecked = p.Tls;
                        verify.IsChecked = p.VerifyServer;
                    }
                    if (p.ConnectTimeout is int seconds) connectTimeout.Text = seconds.ToString();
                }
                if (p.Parameters.Count > 0) parameters.Text = DriverParameters.Format(p.Parameters);
                if (p.Parameters.Count > 0 || p.ConnectTimeout != null)
                {
                    advanced.IsVisible = true;
                    AdvancedLabel();
                }
                url.Text = "";
                notice.Text = string.Join("\n", p.Warnings);
                notice.Res(TextBlock.ForegroundProperty, "Text.Warning");
                notice.IsVisible = p.Warnings.Count > 0;
            }
            catch (FormatException ex)
            {
                notice.Text = ex.Message;
                notice.Res(TextBlock.ForegroundProperty, "Text.Error");
                notice.IsVisible = true;
            }
            finally { filling = false; }
        }
        fill.Click += (_, _) => FillUrl(url.Text ?? "");
        url.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            e.Handled = true;
            FillUrl(url.Text ?? "");
        };
        ApplyUrl = FillUrl;
        foreach (var field in new[] { url, host })
            field.PastingFromClipboard += async (_, e) =>
            {
                if (Clipboard is not { } clipboard) return;
                e.Handled = true;
                if (await clipboard.TryGetTextAsync() is not { } text) return;
                if (field == host && !ConnectionUrl.LooksLikeUrl(text.Trim()))
                {
                    host.SelectedText = text;
                    return;
                }
                url.Text = text;
                FillUrl(text);
            };

        var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
        void Feedback(string text, string tone) { ToolTip.SetTip(error, null); error.Text = text; error.IsVisible = true; error.Res(TextBlock.ForegroundProperty, tone); }
        body.Children.Add(error);
        var save = new Button { Content = Lang.T("Save"), Classes = { "primary" } };

        Profile? ReadProfile(bool requireName)
        {
            var kind = (Engine)engine.SelectedItem!;
            int number = 0;
            if (requireName && string.IsNullOrWhiteSpace(name.Text)) { Feedback(Lang.T("Enter a connection name."), "Text.Error"); return null; }
            // A network path (\\host\share) is not probed here: an unreachable host would freeze the dialog, and touching it
            // sends the Windows login to that host. Connecting reports a missing file.
            static bool Missing(string path) => !ConnectionTransfer.IsNetworkPath(path) && !File.Exists(path);
            if (kind == Engine.SQLite && (string.IsNullOrWhiteSpace(file.Text) || Missing(file.Text))) { Feedback(Lang.T("Select an existing file."), "Text.Error"); return null; }
            if (kind != Engine.SQLite && (string.IsNullOrWhiteSpace(host.Text) || string.IsNullOrWhiteSpace(user.Text)
                || !int.TryParse(port.Text, out number) || number is < 1 or > 65535))
            { Feedback(Lang.T("Check the host, user, and port (1–65535)."), "Text.Error"); return null; }
            SshSettings? tunnel = null;
            if (kind != Engine.SQLite && useSsh.IsChecked == true)
            {
                if (string.IsNullOrWhiteSpace(sshHost.Text) || string.IsNullOrWhiteSpace(sshUser.Text)
                    || !int.TryParse(sshPort.Text, out int sp) || sp is < 1 or > 65535)
                { Feedback(Lang.T("Check the SSH host, user, and port (1–65535)."), "Text.Error"); return null; }
                string key = sshKey.Text?.Trim() ?? "";
                if (key.Length > 0 && Missing(ExpandHome(key))) { Feedback(Lang.T("The private key file was not found."), "Text.Error"); return null; }
                tunnel = new SshSettings(sshHost.Text.Trim(), sp, sshUser.Text.Trim(), key.Length > 0 ? ExpandHome(key) : null, fingerprint);
            }
            if (!int.TryParse(connectTimeout.Text, out int connectSeconds) || connectSeconds is < 1 or > 600
                || !int.TryParse(queryTimeout.Text, out int querySeconds) || querySeconds is < 0 or > 86400)
            {
                advanced.IsVisible = true;
                Feedback(Lang.T("Check the timeouts: connection 1–600 s, query 0–86400 s."), "Text.Error"); return null;
            }
            var (driverValues, driverProblems) = DriverParameters.Parse(kind, parameters.Text);
            if (driverProblems.Count > 0)
            {
                advanced.IsVisible = true;
                Feedback(Lang.T("Fix the driver parameters marked in red."), "Text.Error"); return null;
            }
            string? caPath = null, certPath = null, keyPath = null;
            if (kind != Engine.SQLite && remote.IsChecked == true)
            {
                static string? PathOf(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : ExpandHome(box.Text.Trim());
                caPath = PathOf(ca);
                certPath = PathOf(cert);
                keyPath = Profile.Bundle(certPath) ? null : PathOf(keyBox);
                Profile? InvalidFile(TextBox box, string message)
                {
                    box.Res(TextBox.BorderBrushProperty, "Text.Error");
                    Feedback(message, "Text.Error");
                    box.Focus();
                    return null;
                }
                if (certPath != null && !Profile.Bundle(certPath) && keyPath == null)
                    return InvalidFile(keyBox, Lang.T("Choose the client key for this certificate."));
                if (keyPath != null && certPath == null)
                    return InvalidFile(cert, Lang.T("Choose a client certificate."));
                foreach (var (box, path) in new[] { (ca, caPath), (cert, certPath), (keyBox, keyPath) })
                    if (path != null && Missing(path)) return InvalidFile(box, Lang.T("File not found: {0}", path));
            }
            return new Profile(original?.Id ?? Guid.NewGuid(), name.Text?.Trim() ?? "", kind, host.Text?.Trim() ?? "",
                number, user.Text?.Trim() ?? "", kind == Engine.SQLite ? Path.GetFullPath(file.Text!) : database.Text?.Trim() ?? "",
                kind != Engine.SQLite && remote.IsChecked == true, verify.IsChecked != false, readOnly.IsChecked == true,
                original?.ReadOnlySchemas, tunnel, kind != Engine.SQLite && (store != null ? savePassword.IsChecked == true : original?.SavePassword ?? false),
                (ConnectionColor)(color.SelectedItem ?? ConnectionColor.None), connectSeconds, querySeconds,
                driverValues.Count > 0 ? driverValues : null, noHistory.IsChecked == true, (DeploymentTier)tier.SelectedIndex, explicitSafety,
                caPath, certPath, keyPath)
            { TlsKeyPassword = certPath == null ? "" : keyPassword.Text ?? "", Password = password.Text ?? "", SshPassword = sshPassword.Text ?? "" };
        }
        Read = ReadProfile;
        var test = new Button { Content = Lang.T("Test connection") };
        ButtonIcons.Set(test, ButtonIcons.Check);
        ButtonIcons.Set(save, ButtonIcons.Save);
        var cancel = Dialogs.Action("Cancel", false);
        cancel.Click += (_, _) => Close(null);
        Dialogs.Frame(this, body, test, cancel, save);
        void ClearFeedback() { error.Text = ""; error.IsVisible = false; }
        foreach (var field in new[] { name, host, port, user, password, database, file, sshHost, sshPort, sshUser, sshKey, sshPassword, ca, cert, keyBox, keyPassword, connectTimeout, queryTimeout, parameters })
            field.TextChanged += (_, _) => ClearFeedback();
        remote.IsCheckedChanged += (_, _) => ClearFeedback();
        verify.IsCheckedChanged += (_, _) => ClearFeedback();
        useSsh.IsCheckedChanged += (_, _) => ClearFeedback();
        engine.SelectionChanged += (_, _) => ClearFeedback();
        save.Click += (_, _) => { if (ReadProfile(true) is { } profile) Close(profile); };

        CancellationTokenSource? pending = null;
        Closed += (_, _) => pending?.Cancel();
        test.Click += async (_, _) =>
        {
            if (ReadProfile(false) is not { } profile) return;
            // The driver gives up after the connection timeout (and the SSH server after its own); this is a last guard.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(profile.ConnectTimeout * (profile.Ssh != null ? 2 : 1) + 5));
            pending = timeout;
            body.IsEnabled = test.IsEnabled = save.IsEnabled = false;
            Feedback(Lang.T("Testing connection…"), "Text.Secondary");
            SshTunnel? tunnel = null;
            try
            {
                if (profile.Ssh != null)
                {
                    tunnel = await SshTunnel.Open(profile, timeout.Token);
                    profile.TunnelPort = tunnel.LocalPort;
                    if (fingerprint == null) { fingerprint = tunnel.Fingerprint; } // remembered when the profile is saved
                }
                using var db = await profile.Connect(timeout.Token);
                using var command = db.CreateCommand();
                command.CommandText = profile.Engine == Engine.SQLite ? "SELECT 1 FROM pragma_schema_version" : "SELECT 1";
                if (Convert.ToInt32(await command.ExecuteScalarAsync(timeout.Token)) != 1)
                    throw new InvalidOperationException(Lang.T("Unexpected test result."));
                Feedback("✓ " + Lang.T("Connected successfully.")
                    + (tunnel != null ? "\n" + Lang.T("SSH host key: {0}", tunnel.Fingerprint) : ""), "Text.Success");
            }
            catch (OperationCanceledException) { Feedback(Lang.T("Connection test cancelled or timed out."), "Text.Warning"); }
            catch (Exception ex) { Feedback(Lang.T("Connection failed: {0}", ex.Message), "Text.Error"); ToolTip.SetTip(error, ex.ToString()); }
            finally { tunnel?.Dispose(); pending = null; body.IsEnabled = test.IsEnabled = save.IsEnabled = true; }
        };
    }
}
