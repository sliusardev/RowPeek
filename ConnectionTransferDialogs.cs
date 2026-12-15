using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

internal sealed class ConnectionExportDialog
{
    internal readonly TextBox Filter = new() { Watermark = Lang.T("Filter") };
    private readonly CheckBox ssh = new() { Content = Lang.T("Include SSH settings"), IsChecked = true };
    private readonly List<(Profile Profile, CheckBox Box)> rows = [];
    internal Window Window { get; }

    internal ConnectionExportDialog(IEnumerable<Profile> profiles)
    {
        var all = Dialogs.Action("Select all", false);
        var none = Dialogs.Action("Select none", false);
        var tools = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 6 };
        tools.Children.Add(Filter);
        Grid.SetColumn(all, 1);
        Grid.SetColumn(none, 2);
        tools.Children.Add(all);
        tools.Children.Add(none);
        var ok = Dialogs.Action("Export…", true);
        void Update()
        {
            ok.IsEnabled = Selected.Any();
            ok.Opacity = ok.IsEnabled ? 1 : 0.5;
        }
        Update();
        var cancel = Dialogs.Action("Cancel", false);
        var list = new StackPanel();
        foreach (var p in profiles)
        {
            var detail = Dialogs.Plain(p.Endpoint);
            detail.Res(TextBlock.ForegroundProperty, "Text.Secondary");
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
            label.Children.Add(ButtonIcons.Themed(ButtonIcons.Database, $"Engine.{p.Engine}", 15));
            label.Children.Add(Dialogs.Plain(p.Name));
            label.Children.Add(detail);
            var box = new CheckBox { Content = label };
            box.IsCheckedChanged += (_, _) => Update();
            rows.Add((p, box));
            list.Children.Add(box);
        }
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(tools);
        body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 330, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        body.Children.Add(ssh);
        body.Children.Add(Dialogs.Plain(Lang.T("Passwords are never exported.")));
        Window = Dialogs.Shell(Lang.T("Export connections…"), body, cancel, ok);
        Window.Width = 560;
        all.Click += (_, _) => SelectVisible(true);
        none.Click += (_, _) => SelectVisible(false);
        Filter.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ApplyFilter(); };
        cancel.Click += (_, _) => Window.Close(false);
        ok.Click += (_, _) => Window.Close(true);
    }

    private void ApplyFilter()
    {
        foreach (var (p, box) in rows)
            box.IsVisible = $"{p.Name} {p.Engine} {p.Endpoint}".Contains(Filter.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
    }

    internal void SelectVisible(bool value)
    {
        foreach (var (_, box) in rows)
            if (box.IsVisible) box.IsChecked = value;
    }

    internal IEnumerable<Profile> Selected => rows.Where(r => r.Box.IsChecked == true).Select(r => r.Profile);
    internal string Json() => ConnectionTransfer.Export(Selected, ssh.IsChecked == true);
}

internal sealed class ConnectionImportDialog
{
    internal Window Window { get; }
    private readonly List<(Profile Profile, CheckBox Box)> rows = [];
    internal IEnumerable<Profile> Selected => rows.Where(r => r.Box.IsChecked == true).Select(r => r.Profile);

    internal ConnectionImportDialog(ImportPlan plan)
    {
        var body = new StackPanel { Spacing = 8 };
        var list = new StackPanel();
        var ok = Dialogs.Action("Import {0}", true);
        var cancel = Dialogs.Action("Cancel", false);
        void Update()
        {
            int count = Selected.Count();
            ok.Content = Lang.T("Import {0}", count);
            ok.IsEnabled = count > 0;
            ok.Opacity = ok.IsEnabled ? 1 : 0.5;
        }
        // Network paths are never probed (see ConnectionTransfer.IsNetworkPath), so they may well exist.
        static string? Unchecked(string path) => ConnectionTransfer.IsNetworkPath(path)
            ? Lang.T("Network path, not checked: {0}", path) : null;
        void Warning(string text)
        {
            var warning = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            warning.Res(TextBlock.ForegroundProperty, "Text.Warning");
            list.Children.Add(warning);
        }
        Grid Row(params Control[] cells)
        {
            var row = new Grid { ColumnDefinitions = new("26,1.2*,104,1.6*,2*"), ColumnSpacing = 6, MinHeight = 30 };
            for (int i = 0; i < cells.Length; i++)
            {
                var cell = cells[i];
                cell.VerticalAlignment = VerticalAlignment.Center;
                if (cell is TextBlock text)
                {
                    text.TextTrimming = TextTrimming.CharacterEllipsis;
                    ToolTip.SetTip(text, text.Text);
                }
                Grid.SetColumn(cell, i);
                row.Children.Add(cell);
            }
            return row;
        }
        body.Children.Add(Row(new Border(), Dialogs.Plain(Lang.T("Name")), Dialogs.Plain(Lang.T("Engine")),
            Dialogs.Plain(Lang.T("Server")), Dialogs.Plain(Lang.T("Status"))));
        if (plan.Newer) Warning(Lang.T("Made by a newer RowPeek; some settings may be lost."));
        foreach (var item in plan.Items)
        {
            var p = item.Profile;
            bool enabled = item.Status != ImportStatus.Exists;
            var box = new CheckBox { IsChecked = enabled, IsEnabled = enabled };
            rows.Add((p, box));
            box.IsCheckedChanged += (_, _) => Update();
            var (message, tone) = item.Status switch
            {
                ImportStatus.Exists => (Lang.T("Already exists — skipped"), "Text.Secondary"),
                ImportStatus.Renamed => (Lang.T("Renamed to „{0}“", p.Name), "Text.Warning"),
                _ => (Lang.T("New"), "Text.Success")
            };
            var status = Dialogs.Plain(message);
            status.Res(TextBlock.ForegroundProperty, tone);
            list.Children.Add(Row(box, Dialogs.Plain(item.OriginalName), Dialogs.Plain(p.Engine.ToString()), Dialogs.Plain(p.Endpoint), status));
            if (item.Note != null) Warning(Unchecked(item.Note) ?? Lang.T("SSH key file not found: {0}", item.Note));
            foreach (var file in item.MissingTls) Warning(Unchecked(file) ?? Lang.T("TLS file not found: {0}", file));
        }
        body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360 });
        Window = Dialogs.Shell(Lang.T("Import connections…"), body, cancel, ok);
        Window.Width = 800;
        cancel.Click += (_, _) => Window.Close(false);
        ok.Click += (_, _) => Window.Close(true);
        Update();
    }
}
