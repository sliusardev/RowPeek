using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

internal sealed record RowFormColumn(string Name, string SqlType, bool Key, bool ForeignKey, bool Binary);

internal sealed class RowForm : DockPanel
{
    internal readonly Button previous = ButtonIcons.Tool("Previous row", ButtonIcons.Previous);
    internal readonly Button next = ButtonIcons.Tool("Next row", ButtonIcons.Next);
    internal readonly TextBox filter = new() { [!TextBox.WatermarkProperty] = Lang.Label("Filter fields") };
    private readonly TextBlock title = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel fields = new() { Spacing = 4, Margin = new Thickness(8) };
    private TableRow? current;
    private readonly List<Action> unsubscribe = [];
    private Action? commit;
    private Func<bool>? pending;
    internal bool HasDraft => pending?.Invoke() == true;
    internal event Action? DraftChanged;
    public event Action<int>? Move;
    public event Action<int>? OpenValue;
    public void Commit() => commit?.Invoke();

    public RowForm()
    {
        this.Res(BackgroundProperty, "Bg.Panel");
        var bar = new DockPanel { Margin = new Thickness(8, 3) };
        SetDock(next, Dock.Right); SetDock(previous, Dock.Right);
        bar.Children.Add(next); bar.Children.Add(previous); bar.Children.Add(title);
        var head = new StackPanel { Spacing = 3, Children = { bar, filter }, Margin = new Thickness(6, 2) };
        SetDock(head, Dock.Top);
        Children.Add(head);
        Children.Add(new ScrollViewer { Content = fields });
        previous.Click += (_, _) => Move?.Invoke(-1);
        next.Click += (_, _) => Move?.Invoke(1);
        filter.TextChanged += (_, _) => Filter();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.Control || e.Key is not (Key.Up or Key.Down)) return;
            e.Handled = true;
            if (e.Key == Key.Up ? previous.IsEnabled : next.IsEnabled) Move?.Invoke(e.Key == Key.Up ? -1 : 1);
        }, RoutingStrategies.Tunnel);
    }

    private void Filter()
    {
        foreach (var field in fields.Children)
            field.IsVisible = field.Tag is not string name || name.Contains(filter.Text ?? "", StringComparison.OrdinalIgnoreCase);
    }

    public void Show(RowFormColumn[] columns, TableRow? row, int number, long total, bool first, bool last,
        Func<TableRow, int, bool> editable, bool refresh = false)
    {
        title.Text = row == null ? Lang.T("Row form") : Lang.T("Row {0} of {1}", number, total);
        previous.IsEnabled = row != null && !first;
        next.IsEnabled = row != null && !last;
        if (!refresh && row == current && fields.Children.Count > 0) return;
        Commit();
        commit = null;
        pending = null;
        foreach (var remove in unsubscribe) remove();
        unsubscribe.Clear();
        current = row;
        fields.Children.Clear();
        if (row == null)
        {
            fields.Children.Add(new TextBlock { Text = Lang.T("Select a row to see its fields."), Classes = { "caption" } });
            return;
        }
        for (int i = 0; i < columns.Length; i++) AddField(row, columns[i], i, editable);
        Filter();
    }

    private void AddField(TableRow row, RowFormColumn column, int index, Func<TableRow, int, bool> editable)
    {
        var cell = row[index];
        var field = new Grid { ColumnDefinitions = new ColumnDefinitions("38*,62*,Auto"), Tag = column.Name, Margin = new Thickness(0, 2) };
        var name = new TextBlock { Text = column.Name, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(name, column.Name);
        var heading = new DockPanel();
        if (column.Key || column.ForeignKey)
        {
            var glyph = ButtonIcons.Themed(ButtonIcons.Key, column.Key ? "Icon.Key" : "Icon.Schema", 12);
            SetDock(glyph, Dock.Left); heading.Children.Add(glyph);
        }
        heading.Children.Add(name);
        var type = new TextBlock { Text = column.SqlType, FontFamily = DataPage.Mono, FontSize = 11, Classes = { "caption" }, TextTrimming = TextTrimming.CharacterEllipsis };
        field.Children.Add(new StackPanel { Children = { heading, type }, Margin = new Thickness(4, 2) });
        var input = new TextBox { Tag = index, FontFamily = DataPage.Mono, FontSize = UiSettings.Compact ? 12 : 13,
            MaxHeight = UiSettings.Compact ? 108 : 124, VerticalAlignment = VerticalAlignment.Center };
        var more = new Button { Content = "⋯", Classes = { "tool" }, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(more, Lang.T("Field actions"));
        var menu = new ContextMenu();
        MenuItem Item(string key, Action act)
        {
            var item = new MenuItem { Header = Lang.T(key) };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
            return item;
        }
        var setNull = Item("Set NULL", () => cell.Set(null));
        var setEmpty = Item("Set empty string", () => cell.Set(""));
        var setDefault = Item("Set DEFAULT", cell.ResetToDefault);
        setDefault.IsVisible = row.Inserted;
        Item("Open in value panel", () => OpenValue?.Invoke(index));
        var copy = new MenuItem { Header = Lang.T("Copy value") };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(cell.Original is byte[] bytes ? Convert.ToHexString(bytes) : cell.Value ?? "");
        };
        menu.Items.Add(copy);
        more.ContextMenu = menu;
        more.Click += (_, _) => menu.Open(more);
        var open = ButtonIcons.Tool("Open in value panel", ButtonIcons.Next);
        open.Click += (_, _) => OpenValue?.Invoke(index);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { open, more } };
        Grid.SetColumn(actions, 2); field.Children.Add(actions);
        Grid.SetColumn(input, 1); field.Children.Add(input);
        fields.Children.Add(field);
        string baseline = "";
        void Update()
        {
            bool binary = column.Binary || cell.Original is byte[];
            bool large = cell.Text.Length > 10000;
            input.IsReadOnly = !editable(row, index) || binary || large;
            setNull.IsEnabled = setEmpty.IsEnabled = setDefault.IsEnabled = !input.IsReadOnly;
            open.IsVisible = large || binary;
            baseline = cell.Original is byte[] bytes ? Lang.T("binary, {0} bytes", bytes.Length)
                : large ? cell.Text[..10000] : cell.Text;
            input.Text = baseline;
            input.Watermark = cell.IsDefault ? "<default>" : cell.IsNull ? "<null>" : null;
            input.AcceptsReturn = baseline.Length > 80 || baseline.Contains('\n');
            input.TextWrapping = input.AcceptsReturn ? TextWrapping.Wrap : TextWrapping.NoWrap;
            field.Opacity = row.Deleted ? 0.7 : 1;
            // A field that cannot be edited sits flat on the panel with dimmer text, so it reads as fixed before anyone types.
            string tone = row.Deleted ? "Row.Deleted" : row.Inserted ? "Row.Inserted" : cell.Dirty ? "Cell.Modified"
                : input.IsReadOnly ? "Bg.Panel" : "Bg.Editor";
            input.Res(TextBox.BackgroundProperty, tone);
            input.Res(TextBox.ForegroundProperty, input.IsReadOnly && !row.Deleted ? "Text.Secondary" : "Text.Primary");
        }
        void Save() { if (!input.IsReadOnly && input.Text != baseline) cell.Set(input.Text ?? ""); }
        input.GotFocus += (_, _) => { commit = Save; pending = () => !input.IsReadOnly && input.Text != baseline; };
        input.TextChanged += (_, _) => { if (input.IsFocused) DraftChanged?.Invoke(); };
        input.LostFocus += (_, _) => { Save(); commit = null; pending = null; DraftChanged?.Invoke(); };
        input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { input.Text = baseline; e.Handled = true; }
            if (e.Key == Key.Enter && (!input.AcceptsReturn || e.KeyModifiers == KeyModifiers.Control))
            { Save(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        void Changed(object? sender, PropertyChangedEventArgs e) => Update();
        cell.PropertyChanged += Changed; row.PropertyChanged += Changed;
        unsubscribe.Add(() => { cell.PropertyChanged -= Changed; row.PropertyChanged -= Changed; });
        Update();
    }
}
