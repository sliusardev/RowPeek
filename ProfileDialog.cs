using Avalonia;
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

    internal readonly CheckBox readOnly;
    internal readonly CheckBox useSsh;
    internal readonly TextBox sshHost, sshPort, sshUser, sshKey, sshPassword;
    internal readonly Button forgetKey;
    /// The profile the fields describe, or null (with a message) when one is invalid; true requires a name.
    internal Func<bool, Profile?> Read { get; }
    private string? fingerprint;

    public ProfileDialog(Profile? original)
    {
        Title = original == null ? Lang.T("New connection") : Lang.T("Connection settings");
        Width = 430;
        Height = 760;
        MinHeight = 420;
        this.Res(BackgroundProperty, "Bg.Panel");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Spacing = 8, Margin = new Thickness(22) };
        Content = new ScrollViewer { Content = body };
        TextBox Field(StackPanel parent, string label, string value)
        {
            parent.Children.Add(new TextBlock { Text = label });
            var input = new TextBox { Text = value };
            parent.Children.Add(input);
            return input;
        }
        var name = Field(body, Lang.T("Connection name"), original?.Name ?? "");
        body.Children.Add(new TextBlock { Text = Lang.T("Database engine") });
        var engine = new ComboBox { ItemsSource = Enum.GetValues<Engine>(), SelectedItem = original?.Engine ?? Engine.MySQL, HorizontalAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(engine);
        var network = new StackPanel { Spacing = 5 };
        body.Children.Add(network);
        var remote = new CheckBox { Content = Lang.T("Remote server (TLS)"), IsChecked = original?.Remote ?? false };
        network.Children.Add(remote);
        var verify = new CheckBox { Content = Lang.T("Verify server certificate"), IsChecked = original?.VerifyServer ?? true,
            Margin = new Thickness(24, 0, 0, 0) };
        void SyncVerify() => verify.IsEnabled = remote.IsChecked == true;
        SyncVerify();
        remote.IsCheckedChanged += (_, _) => SyncVerify();
        network.Children.Add(verify);
        var host = Field(network, Lang.T("Host"), original?.Host ?? "127.0.0.1");
        var port = Field(network, Lang.T("Port"), (original?.Port ?? 3306).ToString());
        var user = Field(network, Lang.T("User"), original?.User ?? "root");
        var password = Field(network, Lang.T("Password · this session only"), original?.Password ?? "");
        password.PasswordChar = '●';
        var database = Field(network, Lang.T("Database"), original?.Database ?? "");

        // SSH tunnel: the host and port above are then reached from the SSH server (often 127.0.0.1).
        var ssh = original?.Ssh;
        useSsh = new CheckBox { Content = Lang.T("Connect through an SSH tunnel"), IsChecked = ssh != null, Margin = new Thickness(0, 8, 0, 0) };
        network.Children.Add(useSsh);
        var sshPanel = new StackPanel { Spacing = 5, Margin = new Thickness(24, 0, 0, 0) };
        network.Children.Add(sshPanel);
        sshPanel.Children.Add(new TextBlock
        {
            Text = Lang.T("The database host and port above are resolved on the SSH server, so a database on that machine is usually 127.0.0.1."),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12, Classes = { "muted" }
        });
        sshHost = Field(sshPanel, Lang.T("SSH host"), ssh?.Host ?? "");
        sshPort = Field(sshPanel, Lang.T("SSH port"), (ssh?.Port ?? 22).ToString());
        sshUser = Field(sshPanel, Lang.T("SSH user"), ssh?.User ?? "");
        sshPanel.Children.Add(new TextBlock { Text = Lang.T("Private key file · optional") });
        sshKey = new TextBox { Text = ssh?.KeyFile ?? "", Watermark = "~/.ssh/id_ed25519" };
        var browseKey = new Button { Content = "", Margin = new Thickness(6, 0, 0, 0) };
        ButtonIcons.Set(browseKey, ButtonIcons.Folder);
        browseKey.Bind(ToolTip.TipProperty, Lang.Label("Browse…"));
        DockPanel.SetDock(browseKey, Dock.Right);
        sshPanel.Children.Add(new DockPanel { Children = { browseKey, sshKey } });
        browseKey.Click += async (_, _) =>
        {
            var paths = await StorageProvider.OpenFilePickerAsync(new() { Title = Lang.T("Private key file · optional") });
            if (paths.FirstOrDefault()?.TryGetLocalPath() is string path) sshKey.Text = path;
        };
        sshPassword = Field(sshPanel, Lang.T("SSH password or key passphrase · this session only"), original?.SshPassword ?? "");
        sshPassword.PasswordChar = '●';
        fingerprint = ssh?.Fingerprint;
        var hostKey = new TextBlock { FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center };
        forgetKey = new Button { Content = Lang.T("Forget"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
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
        var local = new StackPanel { Spacing = 6 };
        body.Children.Add(local);
        var file = Field(local, Lang.T("SQLite file"), original?.Engine == Engine.SQLite ? original.Database : "");
        var browse = new Button { Content = Lang.T("Browse…") };
        local.Children.Add(browse);
        browse.Click += async (_, _) =>
        {
            var paths = await StorageProvider.OpenFilePickerAsync(new() { Title = Lang.T("Open SQLite database") });
            if (paths.FirstOrDefault()?.TryGetLocalPath() is string path) file.Text = path;
        };
        void ShowFields()
        {
            local.IsVisible = Equals(engine.SelectedItem, Engine.SQLite);
            network.IsVisible = !local.IsVisible;
        }
        ShowFields();
        engine.SelectionChanged += (_, _) =>
        {
            ShowFields();
            if (!network.IsVisible) return;
            bool mysql = Equals(engine.SelectedItem, Engine.MySQL);
            port.Text = mysql ? "3306" : "5432";
            user.Text = mysql ? "root" : "postgres";
            database.Text = mysql ? "" : "postgres";
            password.Text = "";
        };
        readOnly = new CheckBox { Content = Lang.T("Read-only connection"), IsChecked = original?.ReadOnly ?? false, Margin = new Thickness(0, 6, 0, 0) };
        body.Children.Add(readOnly);
        body.Children.Add(new TextBlock
        {
            Text = Lang.T("No edits, imports or drops; the server session is read-only too, so console SQL cannot change data."),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(24, -4, 0, 4), Classes = { "muted" }
        });
        var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        void Feedback(string text, string tone) { error.Text = text; error.Res(TextBlock.ForegroundProperty, tone); }
        body.Children.Add(error);
        var save = new Button { Content = Lang.T("Save connection"), Classes = { "primary" } };

        Profile? ReadProfile(bool requireName)
        {
            var kind = (Engine)engine.SelectedItem!;
            int number = 0;
            if (requireName && string.IsNullOrWhiteSpace(name.Text)) { Feedback(Lang.T("Enter a connection name."), "Text.Error"); return null; }
            if (kind == Engine.SQLite && !File.Exists(file.Text)) { Feedback(Lang.T("Select an existing file."), "Text.Error"); return null; }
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
                if (key.Length > 0 && !File.Exists(ExpandHome(key))) { Feedback(Lang.T("The private key file was not found."), "Text.Error"); return null; }
                tunnel = new SshSettings(sshHost.Text.Trim(), sp, sshUser.Text.Trim(), key.Length > 0 ? ExpandHome(key) : null, fingerprint);
            }
            return new Profile(original?.Id ?? Guid.NewGuid(), name.Text?.Trim() ?? "", kind, host.Text?.Trim() ?? "",
                number, user.Text?.Trim() ?? "", kind == Engine.SQLite ? Path.GetFullPath(file.Text!) : database.Text?.Trim() ?? "",
                kind != Engine.SQLite && remote.IsChecked == true, verify.IsChecked != false, readOnly.IsChecked == true,
                original?.ReadOnlySchemas, tunnel) { Password = password.Text ?? "", SshPassword = sshPassword.Text ?? "" };
        }
        Read = ReadProfile;
        var test = new Button { Content = Lang.T("Test connection") };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { test, save } };
        ButtonIcons.Set(test, ButtonIcons.Check);
        ButtonIcons.Set(save, ButtonIcons.Save);
        ButtonIcons.Set(browse, ButtonIcons.Folder);
        body.Children.Add(actions);
        void ClearFeedback() => error.Text = "";
        foreach (var field in new[] { name, host, port, user, password, database, file, sshHost, sshPort, sshUser, sshKey, sshPassword })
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
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            pending = timeout;
            body.IsEnabled = false;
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
                using var db = profile.CreateConnection();
                await profile.Open(db, timeout.Token);
                using var command = db.CreateCommand();
                command.CommandText = profile.Engine == Engine.SQLite ? "SELECT 1 FROM pragma_schema_version" : "SELECT 1";
                if (Convert.ToInt32(await command.ExecuteScalarAsync(timeout.Token)) != 1)
                    throw new InvalidOperationException(Lang.T("Unexpected test result."));
                Feedback("✓ " + Lang.T("Connected successfully.")
                    + (tunnel != null ? "\n" + Lang.T("SSH host key: {0}", tunnel.Fingerprint) : ""), "Text.Success");
            }
            catch (OperationCanceledException) { Feedback(Lang.T("Connection test cancelled or timed out."), "Text.Warning"); }
            catch (Exception ex) { Feedback(Lang.T("Connection failed: {0}", ex.Message), "Text.Error"); }
            finally { tunnel?.Dispose(); pending = null; body.IsEnabled = true; }
        };
    }
}
