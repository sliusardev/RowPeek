using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

/// What the password prompt returns: the password and whether to keep it in the system store.
internal sealed record PasswordAnswer(string Password, bool Save);

/// Small modal dialogs in the application's flat style.
internal static class Dialogs
{
    internal static Window Shell(string title, Control body, params Button[] actions)
    {
        var window = new Window { Title = title, Width = 420 };
        Frame(window, body, null, actions);
        return window;
    }

    /// Gives a dialog window the shared look: the body scrolls between fixed margins, and the buttons sit in a footer
    /// that is always visible; leading controls (such as "Test connection") on its left, the actions on its right.
    /// The window grows with its content up to the height of the screen.
    internal static void Frame(Window window, Control body, Control? leading, params Button[] actions)
    {
        window.SizeToContent = SizeToContent.Height;
        window.CanResize = false;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        window.FontSize = 13;
        window.ShowInTaskbar = false;
        window.MaxHeight = 820;
        window.Res(Window.BackgroundProperty, "Bg.Panel").Res(Window.ForegroundProperty, "Text.Primary");
        var root = new DockPanel();
        root.Children.Add(Footer(leading, actions));
        root.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new Border { Padding = new Thickness(20, 18), Child = body }
        });
        window.Content = root;
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(null); };
        // Never taller than the screen the dialog opens on: the body scrolls instead.
        window.Opened += (_, _) =>
        {
            if (window.Screens.ScreenFromWindow(window) is { } screen)
                window.MaxHeight = Math.Min(window.MaxHeight, screen.WorkingArea.Height / screen.Scaling - 48);
        };
    }

    /// The dialog footer, docked to the bottom: leading controls on its left, the actions on its right.
    internal static Border Footer(Control? leading, params Button[] actions)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var action in actions) buttons.Children.Add(action);
        var bar = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        if (leading != null) { DockPanel.SetDock(leading, Dock.Left); bar.Children.Add(leading); }
        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(18, 12), Child = bar }
            .Res(Border.BackgroundProperty, "Bg.Footer").Res(Border.BorderBrushProperty, "Border.Divider");
        DockPanel.SetDock(footer, Dock.Bottom);
        return footer;
    }

    /// A label above its field, kept close to it; groups of these are spaced further apart by their parent.
    internal static StackPanel Labeled(string label, Control field) =>
        new() { Spacing = 5, Children = { new TextBlock { Text = label }, field } };

    /// Text shown as is: a CheckBox or Button would read an underscore in a name such as order_items as an access key.
    internal static TextBlock Plain(string text) => new() { Text = text };

    internal static Button Action(string key, bool primary, bool danger = false)
    {
        var button = new Button { Content = Lang.T(key), MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
        if (primary) button.Classes.Add(danger ? "danger" : "primary");
        return button;
    }

    public static async Task<bool> Confirm(Window owner, string title, string message, string confirmKey, bool danger = false) =>
        await ConfirmWindow(title, message, confirmKey, danger).ShowDialog<bool?>(owner) == true;

    internal static Window ConfirmWindow(string title, string message, string confirmKey, bool danger = false)
    {
        var ok = Action(confirmKey, true, danger);
        var cancel = Action("Cancel", false);
        var window = Shell(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, cancel, ok);
        ok.Click += (_, _) => window.Close(true);
        cancel.Click += (_, _) => window.Close(false);
        window.Opened += (_, _) => cancel.Focus();
        return window;
    }

    /// Asks for a password after the server rejected the login; null when the user cancels.
    public static Task<PasswordAnswer?> AskPassword(Window owner, Profile profile, string reason, bool ssh = false) =>
        PasswordWindow(profile, reason, ssh).ShowDialog<PasswordAnswer?>(owner);

    internal static Window PasswordWindow(Profile profile, string reason, bool ssh = false)
    {
        var box = new TextBox { PasswordChar = '●', Text = "" };
        string who = ssh && profile.Ssh is { } t ? $"SSH · {t.User}@{t.Host}:{t.Port}" : Lang.T("{0} · {1}@{2}", profile.Name, profile.User, profile.Endpoint);
        var save = new CheckBox
        {
            Content = Lang.T("Remember"), IsVisible = Secrets.Store != null,
            IsChecked = Secrets.Store != null && profile.SavePassword, Padding = new Thickness(8, 0, 0, 0), MinHeight = 22, Margin = new Thickness(0, 2, 0, 0)
        };
        if (Secrets.Store is { } store) ToolTip.SetTip(save, Lang.T("When ticked, the passwords of this connection, SSH included, are kept in {0}.", store.Name));
        var body = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = who, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap, FontSize = 12, Classes = { "caption" } },
                new TextBlock { Text = Lang.T(ssh ? (profile.Ssh?.KeyFile is { Length: > 0 } ? "Key passphrase" : "SSH password") : "Password"), Margin = new Thickness(0, 6, 0, 0) },
                box,
                save
            }
        };
        PasswordAnswer Answer() => new(box.Text ?? "", save.IsChecked == true);
        var ok = Action("Connect", true);
        var cancel = Action("Cancel", false);
        var window = Shell(Lang.T("Authentication required"), body, cancel, ok);
        ok.Click += (_, _) => window.Close(Answer());
        cancel.Click += (_, _) => window.Close(null);
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; window.Close(Answer()); } };
        window.Opened += (_, _) => box.Focus();
        return window;
    }
}
