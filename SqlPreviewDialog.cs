using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using AvaloniaEdit;

namespace RowPeek;

internal static class SqlPreviewDialog
{
    public static async Task<bool> Show(Window owner, string title, string summary, ReviewSql sql,
        string applyKey = "Apply", bool danger = false, string? warning = null, bool enterConfirms = true, string? error = null) =>
        await Create(title, summary, sql, applyKey, danger, warning, enterConfirms, error).ShowDialog<bool?>(owner) == true;

    internal static Window Create(string title, string summary, ReviewSql sql, string applyKey = "Apply",
        bool danger = false, string? warning = null, bool enterConfirms = true, string? error = null)
    {
        var window = new Window { Title = title, Width = 760 };
        // Long statements wrap, so an UPDATE of many columns reads without scrolling sideways.
        int lines = sql.Display.Split('\n').Sum(line => Math.Max(1, (int)Math.Ceiling(line.Length / 84.0)));
        var editor = new TextEditor
        {
            Text = sql.Display, IsReadOnly = true, ShowLineNumbers = true, FontFamily = DataPage.Mono, WordWrap = true,
            FontSize = 13, Padding = new Thickness(8), Height = Math.Clamp(22.0 + 18.0 * lines, 90, 700)
        };
        ConsolePage.UseSqlColors(editor);
        var body = new StackPanel { Spacing = 10 };
        if (warning != null) body.Children.Add(new TextBlock { Text = warning }.Res(TextBlock.ForegroundProperty, "Text.Warning"));
        if (error != null) body.Children.Add(new TextBlock { Text = error, TextWrapping = Avalonia.Media.TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "Text.Error"));
        if (summary.Length > 0) body.Children.Add(new TextBlock { Text = summary, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        body.Children.Add(editor);
        if (!danger && enterConfirms) body.Children.Add(new TextBlock { Text = Lang.T("You can turn this preview off in Settings."), Classes = { "caption" } });
        var copy = Dialogs.Action("Copy SQL", false);
        var copied = new TextBlock { Text = Lang.T("Copied"), IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        copied.Res(TextBlock.ForegroundProperty, "Text.Success");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { timer.Stop(); copied.IsVisible = false; };
        copy.Click += async (_, _) =>
        {
            if (window.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(sql.Full);
            copied.IsVisible = true;
            timer.Stop();
            timer.Start();
        };
        window.Closed += (_, _) => timer.Stop();
        var cancel = Dialogs.Action("Cancel", false);
        var apply = Dialogs.Action(applyKey, true, danger);
        apply.IsDefault = enterConfirms;
        if (!enterConfirms) window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; window.Close(false); }
            if (e.Key == Key.R && e.KeyModifiers == KeyModifiers.Alt) { e.Handled = true; window.Close(true); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        cancel.Click += (_, _) => window.Close(false);
        apply.Click += (_, _) => window.Close(true);
        Dialogs.Frame(window, body, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { copy, copied } }, cancel, apply);
        window.Opened += (_, _) =>
        {
            if (window.Screens.ScreenFromWindow(window) is { } screen)
                editor.MaxHeight = screen.WorkingArea.Height / screen.Scaling * 0.6;
            (enterConfirms ? apply : cancel).Focus();
        };
        return window;
    }
}
