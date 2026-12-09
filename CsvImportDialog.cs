using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;

namespace RowPeek;

internal sealed class CsvImportDialog
{
    private sealed record Choices(int Encoding, int Separator, string Custom, int Quote, bool? Header, int Skip);
    private static Choices saved = new(0, 0, "", 0, null, 0);
    private static readonly int[] Codes = [65001, 1200, 1201, 1251, 1252, 28591];
    private readonly IReadOnlyList<ColumnInfo> columns;
    internal readonly Window Window;
    internal readonly TextBox path = new();
    internal readonly Button ok = Dialogs.Action("Import", true);
    private readonly ComboBox encoding = Choice(["UTF-8", "UTF-16 LE", "UTF-16 BE", "Windows-1251", "Windows-1252", "ISO-8859-1"], saved.Encoding);
    private readonly ComboBox separator = Choice([Lang.T("Auto"), ",", ";", Lang.T("Tab"), "|", Lang.T("Custom")], saved.Separator);
    private readonly TextBox custom = new() { MaxLength = 1, Text = saved.Custom, Width = 44 };
    private readonly ComboBox quote = Choice(["\"", "'", Lang.T("None")], saved.Quote);
    private readonly CheckBox header = new() { Content = Lang.T("First row is a header") };
    private readonly NumericUpDown skip = Number(saved.Skip, 0);
    private readonly TextBlock info = new(), summary = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ResultGrid preview = new() { Height = 122 };
    private readonly StackPanel mappings = new() { Spacing = 3 };
    private readonly List<ComboBox> sources = [];
    private readonly CheckBox empty = new() { Content = Lang.T("Empty field → NULL"), IsChecked = true };
    private readonly CheckBox trim = new() { Content = Lang.T("Trim spaces") };
    private readonly TextBox nullText = new() { Width = 96 };
    private readonly ComboBox mode = Choice([Lang.T("All rows in one transaction"), Lang.T("Commit each batch")], 0);
    private readonly NumericUpDown batch = Number(1000, 1);
    private readonly CheckBox skipErrors = new() { Content = Lang.T("Skip the row and continue") };
    private bool? headerChoice = saved.Header;
    private bool updating;
    private CsvSample? sample;
    private CsvFormat? format;
    private CancellationTokenSource? reading;
    internal Task Reading { get; private set; } = Task.CompletedTask;

    private static ComboBox Choice(string[] items, int index) => new() { ItemsSource = items, SelectedIndex = index, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static NumericUpDown Number(int value, int min) => new() { Minimum = min, Maximum = int.MaxValue, Value = value, FormatString = "0", Increment = 1, Width = 148 };
    private static StackPanel Line(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        foreach (var item in items) row.Children.Add(item);
        return row;
    }

    public CsvImportDialog(TableName table, IReadOnlyList<ColumnInfo> columns, Profile? profile = null)
    {
        this.columns = columns;
        Window = new Window { Title = Lang.T("Import CSV into {0}", $"{table.Schema}.{table.Table}"), Width = 900 };
        var choose = new Button { Content = Lang.T("Choose file…"), Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(choose, Dock.Right);
        var file = new DockPanel { Children = { choose, path } };
        var cancel = Dialogs.Action("Cancel", false);
        var body = new StackPanel { Spacing = 10, Children =
        {
            Dialogs.Labeled(Lang.T("File"), file),
            Line(Dialogs.Labeled(Lang.T("Encoding"), encoding), Dialogs.Labeled(Lang.T("Delimiter"), Line(separator, custom)),
                Dialogs.Labeled(Lang.T("Quote"), quote), Dialogs.Labeled(Lang.T("Skip first lines"), skip), header),
            preview, info,
            new ScrollViewer { MaxHeight = 174, Content = mappings },
            Line(empty, Dialogs.Labeled(Lang.T("Treat as NULL text"), nullText), trim),
            Line(Dialogs.Labeled(Lang.T("Transaction"), mode), Dialogs.Labeled(Lang.T("Rows per batch"), batch), skipErrors)
        }};
        ConnectionColors.AddBanner(body, profile, table.Schema);
        Dialogs.Frame(Window, body, summary, cancel, ok);
        Window.Opened += (_, _) =>
        {
            if (Window.Screens.ScreenFromWindow(Window) is { } screen)
                Window.MaxHeight = Math.Min(Window.MaxHeight, screen.WorkingArea.Height * .85 / screen.Scaling);
        };
        choose.Click += async (_, _) =>
        {
            var files = await Window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = Lang.T("Choose file…"),
                FileTypeFilter = [new FilePickerFileType("CSV / TSV") { Patterns = ["*.csv", "*.tsv", "*.txt", "*.gz"] }] });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } name) path.Text = name;
        };
        cancel.Click += (_, _) => Window.Close(null);
        ok.Click += (_, _) =>
        {
            if (Request is not { } request) return;
            saved = new(encoding.SelectedIndex, separator.SelectedIndex, custom.Text ?? "", quote.SelectedIndex, headerChoice, request.Options.Format.SkipLines);
            Window.Close(request);
        };
        Window.Closed += (_, _) => reading?.Cancel();
        path.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Refresh(); };
        custom.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Refresh(); };
        foreach (var box in new[] { encoding, separator, quote }) box.SelectionChanged += (_, _) => Refresh();
        skip.ValueChanged += (_, _) => Refresh();
        header.IsCheckedChanged += (_, _) => { if (!updating) { headerChoice = header.IsChecked; Refresh(); } };
        mode.SelectionChanged += (_, _) => Update();
        batch.ValueChanged += (_, _) => Update();
        Refresh();
    }

    private void Refresh() => Reading = Read();

    private async Task Read()
    {
        reading?.Cancel();
        using var active = new CancellationTokenSource();
        reading = active;
        sample = null;
        format = null;
        sources.Clear();
        mappings.Children.Clear();
        preview.Columns.Clear();
        preview.ItemsSource = null;
        info.Text = "";
        custom.IsVisible = separator.SelectedIndex == 5;
        Update();
        try
        {
            string file = path.Text?.Trim() ?? "";
            if (file.Length == 0 || skip.Value == null) return;
            char delim = separator.SelectedIndex switch { 2 => ';', 3 => '\t', 4 => '|', 5 => custom.Text?.FirstOrDefault() ?? '\0', _ => ',' };
            char? q = quote.SelectedIndex switch { 0 => '"', 1 => '\'', _ => null };
            if (delim is '\0' or '\r' or '\n' || delim == q) { info.Text = Lang.T("Choose a valid delimiter."); return; }
            var selected = new CsvFormat(Encoding.GetEncoding(Codes[encoding.SelectedIndex]), delim, q, false, (int)skip.Value.Value);
            bool auto = separator.SelectedIndex == 0;
            bool? h = headerChoice;
            info.Text = Lang.T("Reading…");
            var loaded = await Task.Run(() => CsvSample.Load(file, selected, auto, h, active.Token), active.Token);
            if (active.IsCancellationRequested) return;
            sample = loaded;
            format = selected with { Delimiter = loaded.Delimiter, Header = loaded.Header };
            updating = true;
            try { header.IsChecked = loaded.Header; }
            finally { updating = false; }
            preview.Show(new(loaded.Names, new bool[loaded.Names.Length], loaded.Rows, false, [], []));
            bool uneven = loaded.Rows.Any(r => r.Length != loaded.Names.Length);
            info.Text = Lang.T("{0} fields", loaded.Names.Length) + (uneven ? " · " + Lang.T("Rows have different field counts.") : "");
            info.Res(TextBlock.ForegroundProperty, uneven ? "Text.Warning" : "Text.Secondary");
            BuildMapping(loaded);
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (active.IsCancellationRequested) return;
            info.Text = ex.Message;
            info.Res(TextBlock.ForegroundProperty, "Text.Error");
        }
        finally
        {
            if (reading == active) { reading = null; Update(); }
        }
    }

    private void BuildMapping(CsvSample loaded)
    {
        static string Normalize(string name) => string.Concat(name.Where(c => !char.IsWhiteSpace(c) && c != '_'));
        var choices = new[] { Lang.T("(skip — use DEFAULT)") }.Concat(loaded.Names).ToArray();
        void Row(Control name, Control type, Control source)
        {
            var grid = new Grid { ColumnDefinitions = new("2*,*,2*"), ColumnSpacing = 10 };
            Grid.SetColumn(type, 1);
            Grid.SetColumn(source, 2);
            grid.Children.Add(name);
            grid.Children.Add(type);
            grid.Children.Add(source);
            mappings.Children.Add(grid);
        }
        Row(Dialogs.Plain(Lang.T("Table column")), Dialogs.Plain(Lang.T("Type")), Dialogs.Plain(Lang.T("From file")));
        foreach (var col in columns)
        {
            int index = loaded.Header ? Array.FindIndex(loaded.Names, n => Normalize(n).Equals(Normalize(col.Name), StringComparison.OrdinalIgnoreCase)) : sources.Count;
            var source = Choice(choices, col.AutoIncrement || index >= loaded.Names.Length ? 0 : index + 1);
            sources.Add(source);
            source.SelectionChanged += (_, _) => Update();
            var label = Dialogs.Plain(col.Name);
            Row(col.PrimaryKey ? Line(ButtonIcons.Themed(ButtonIcons.Key, "Icon.Key"), label) : label, Dialogs.Plain(col.Type), source);
        }
    }

    private CsvMapping[] Mapping() => sources.Select((c, i) => new CsvMapping(columns[i].Name, c.SelectedIndex - 1)).Where(m => m.FileIndex >= 0).ToArray();
    internal CsvImportRequest? Request => format == null || !ok.IsEnabled ? null : new(path.Text!.Trim(),
        new(format, Mapping(), empty.IsChecked == true, nullText.Text, trim.IsChecked == true,
            mode.SelectedIndex == 0 ? null : (int)batch.Value!.Value, mode.SelectedIndex == 1 && skipErrors.IsChecked == true));
    private void Update()
    {
        int mapped = sources.Count(c => c.SelectedIndex > 0);
        summary.Text = Lang.T("{0} columns mapped", mapped) + (sample?.Estimate is long n ? " · " + Lang.T("file ~{0:N0} rows", n) : "");
        batch.IsEnabled = skipErrors.IsEnabled = mode.SelectedIndex == 1;
        ok.IsEnabled = format != null && mapped > 0 && (!batch.IsEnabled || batch.Value >= 1);
    }
}
