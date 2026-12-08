using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

/// Small modal dialogs in the application's flat style.
internal static class Dialogs
{
    internal static Window Shell(string title, Control body, params Button[] actions)
    {
        var window = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontSize = 13, ShowInTaskbar = false
        };
        window.Res(Window.BackgroundProperty, "Bg.Panel").Res(Window.ForegroundProperty, "Text.Primary");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var action in actions) buttons.Children.Add(action);
        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16, 10), Child = buttons }
            .Res(Border.BackgroundProperty, "Bg.Footer").Res(Border.BorderBrushProperty, "Border.Divider");
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new Border { Padding = new Thickness(18, 16), Child = body });
        window.Content = root;
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(null); };
        return window;
    }

    internal static Button Action(string key, bool primary, bool danger = false)
    {
        var button = new Button { Content = Lang.T(key), MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
        if (primary) button.Classes.Add(danger ? "danger" : "primary");
        return button;
    }

    public static async Task<bool> Confirm(Window owner, string title, string message, string confirmKey, bool danger = false)
    {
        var ok = Action(confirmKey, true, danger);
        var cancel = Action("Cancel", false);
        var window = Shell(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, cancel, ok);
        ok.Click += (_, _) => window.Close(true);
        cancel.Click += (_, _) => window.Close(false);
        window.Opened += (_, _) => cancel.Focus();
        return await window.ShowDialog<bool?>(owner) == true;
    }

    /// Asks for a password after the server rejected the login; null when the user cancels.
    public static async Task<string?> AskPassword(Window owner, Profile profile, string reason, bool ssh = false)
    {
        var box = new TextBox { PasswordChar = '●', Text = "" };
        string who = ssh && profile.Ssh is { } t ? $"SSH · {t.User}@{t.Host}:{t.Port}" : Lang.T("{0} · {1}@{2}", profile.Name, profile.User, profile.Endpoint);
        var body = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = who, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap, FontSize = 12, Classes = { "caption" } },
                new TextBlock { Text = Lang.T(ssh ? (profile.Ssh?.KeyFile is { Length: > 0 } ? "Key passphrase · this session only" : "SSH password · this session only") : "Password · this session only"), Margin = new Thickness(0, 6, 0, 0) },
                box
            }
        };
        var ok = Action("Connect", true);
        var cancel = Action("Cancel", false);
        var window = Shell(Lang.T("Authentication required"), body, cancel, ok);
        ok.Click += (_, _) => window.Close(box.Text ?? "");
        cancel.Click += (_, _) => window.Close(null);
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; window.Close(box.Text ?? ""); } };
        window.Opened += (_, _) => box.Focus();
        return await window.ShowDialog<string?>(owner);
    }
}
