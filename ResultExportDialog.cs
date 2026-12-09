using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;

namespace RowPeek;

/// "Export {table / result}": format, its options and the file. The choices last until the application closes.
internal sealed class ResultExportDialog
{
    private sealed record Choices(int Format, int Delimiter, bool Header, string NullText, bool QuoteAll, int Encoding, int Json, string Rows, bool Compress);
    private static Choices? remembered;
    private static string? lastFolder;

    private static readonly char[] Delimiters = [',', ';', '\t', '|'];

    internal readonly Window Window;
    internal readonly ComboBox format = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly ComboBox delimiter = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly CheckBox header = new() { IsChecked = true };
    internal readonly TextBox nullText = new();
    internal readonly CheckBox quoteAll = new();
    internal readonly ComboBox encoding = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly ComboBox json = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly TextBox rows = new() { Text = "1", Width = 110, HorizontalAlignment = HorizontalAlignment.Left };
    internal readonly TextBox insertTable = new();
    internal readonly CheckBox compress = new();
    internal readonly TextBox path = new();
    internal readonly Button choose = new() { Content = Lang.T("Choose file…") };
    internal readonly TextBlock pathHint = new() { FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    internal readonly Button ok;
    private readonly string stem;
    private readonly List<Control> csvRows = [], jsonRows = [], insertRows = [];
    private bool fixing;

    /// <param name="title">The window title.</param>
    /// <param name="stem">The file name without extension that the dialog suggests.</param>
    /// <param name="table">The table an INSERT export targets.</param>
    /// <param name="unsavedChanges">Whether the page holds edits that the export leaves out.</param>
    public ResultExportDialog(string title, ExportFormat initial, string stem, string table, bool unsavedChanges = false)
    {
        this.stem = stem;
        format.ItemsSource = new[] { "CSV", "JSON", "SQL INSERT" };
        delimiter.ItemsSource = new[] { ",", ";", Lang.T("Tab"), "|" };
        encoding.ItemsSource = new[] { Lang.T("UTF-8 with BOM"), "UTF-8" };
        json.ItemsSource = new[] { Lang.T("Array of objects"), "JSON Lines" };
        format.SelectedIndex = (int)initial;
        delimiter.SelectedIndex = encoding.SelectedIndex = json.SelectedIndex = 0;
        insertTable.Text = table;
        header.Content = Lang.T("Header row");
        quoteAll.Content = Lang.T("Quote all fields");
        compress.Content = Lang.T("Compress (.gz)");
        if (remembered is { } r)
        {
            format.SelectedIndex = r.Format;
            delimiter.SelectedIndex = Math.Clamp(r.Delimiter, 0, Delimiters.Length - 1);
            header.IsChecked = r.Header;
            nullText.Text = r.NullText;
            quoteAll.IsChecked = r.QuoteAll;
            encoding.SelectedIndex = Math.Clamp(r.Encoding, 0, 1);
            json.SelectedIndex = Math.Clamp(r.Json, 0, 1);
            rows.Text = r.Rows;
            compress.IsChecked = r.Compress;
        }
        // The caller's format wins over the remembered one: the console menu names it.
        format.SelectedIndex = (int)initial;

        var body = new StackPanel { Spacing = 12 };
        if (unsavedChanges)
        {
            var note = new TextBlock { Text = Lang.T("Unsaved changes are not exported."), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            note.Res(TextBlock.ForegroundProperty, "Text.Warning");
            body.Children.Add(note);
        }
        var grid = new StackPanel { Spacing = 8 };
        void Row(string label, Control field, List<Control>? group = null)
        {
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*") };
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(field, 1);
            line.Children.Add(text);
            line.Children.Add(field);
            grid.Children.Add(line);
            group?.Add(line);
        }
        Row(Lang.T("Format"), format);
        Row(Lang.T("Delimiter"), delimiter, csvRows);
        Row(Lang.T("NULL as"), nullText, csvRows);
        Row(Lang.T("Encoding"), encoding, csvRows);
        Row(Lang.T("JSON"), json, jsonRows);
        Row(Lang.T("Rows per INSERT"), rows, insertRows);
        Row(Lang.T("Table"), insertTable, insertRows);
        body.Children.Add(grid);
        body.Children.Add(new StackPanel { Spacing = 2, Children = { header, quoteAll, compress } });
        var file = new DockPanel();
        choose.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(choose, Dock.Right);
        file.Children.Add(choose);
        file.Children.Add(path);
        body.Children.Add(Dialogs.Labeled(Lang.T("File"), file));
        pathHint.Res(TextBlock.ForegroundProperty, "Text.Muted");
        pathHint.Margin = new Thickness(0, -6, 0, 0);
        body.Children.Add(pathHint);

        ok = Dialogs.Action("Export", true);
        var cancel = Dialogs.Action("Cancel", false);
        Window = Dialogs.Shell(title, body, cancel, ok);
        Window.Width = 520;
        ok.Click += (_, _) => Window.Close(Request);
        cancel.Click += (_, _) => Window.Close(null);

        path.Text = Path.Combine(lastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), stem + Extension);
        choose.Click += async (_, _) => await Choose();
        format.SelectionChanged += (_, _) => { FixExtension(); Update(); };
        compress.IsCheckedChanged += (_, _) => { FixExtension(); Update(); };
        foreach (var box in new[] { path, rows, nullText, insertTable })
            box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Update(); };
        foreach (var combo in new[] { delimiter, encoding, json }) combo.SelectionChanged += (_, _) => Update();
        foreach (var check in new[] { header, quoteAll }) check.IsCheckedChanged += (_, _) => Update();
        Update();
    }

    internal ExportFormat Format => (ExportFormat)Math.Max(0, format.SelectedIndex);

    private string Extension => "." + ResultExport.Extension(Format) + (compress.IsChecked == true ? ".gz" : "");

    /// Keeps the extension of the path in step with the format and the gzip box (a name with another extension is left alone).
    private void FixExtension()
    {
        string name = path.Text?.Trim() ?? "";
        foreach (var f in Enum.GetValues<ExportFormat>())
            foreach (string known in new[] { "." + ResultExport.Extension(f) + ".gz", "." + ResultExport.Extension(f) })
                if (name.EndsWith(known, StringComparison.OrdinalIgnoreCase))
                {
                    fixing = true;
                    path.Text = name[..^known.Length] + Extension;
                    fixing = false;
                    return;
                }
    }

    private int? RowsPerInsert => int.TryParse(rows.Text?.Trim(), out int n) && n is >= 1 and <= 1000 ? n : null;

    public ResultExportRequest? Request
    {
        get
        {
            string file = path.Text?.Trim() ?? "";
            if (file.Length == 0 || Path.GetFileName(file).Length == 0) return null;
            if (Format == ExportFormat.Insert && (RowsPerInsert == null || string.IsNullOrWhiteSpace(insertTable.Text))) return null;
            var csv = new CsvOptions(Delimiters[Math.Max(0, delimiter.SelectedIndex)], header.IsChecked == true, nullText.Text ?? "", quoteAll.IsChecked == true);
            var settings = new ExportSettings(Format, csv, json.SelectedIndex == 1, RowsPerInsert ?? 1,
                Format == ExportFormat.Insert ? insertTable.Text!.Trim() : null);
            return new ResultExportRequest(file, settings, encoding.SelectedIndex == 0, compress.IsChecked == true);
        }
    }

    private void Update()
    {
        if (fixing) return;
        bool csv = Format == ExportFormat.Csv, jsonFormat = Format == ExportFormat.Json, insert = Format == ExportFormat.Insert;
        foreach (var c in csvRows) c.IsVisible = csv;
        foreach (var c in jsonRows) c.IsVisible = jsonFormat;
        foreach (var c in insertRows) c.IsVisible = insert;
        header.IsVisible = quoteAll.IsVisible = csv;
        string file = path.Text?.Trim() ?? "";
        pathHint.Text = file.Length == 0 ? ""
            : File.Exists(file) ? Lang.T("Will be written to: {0} (the file exists and will be replaced)", file)
            : Lang.T("Will be written to: {0}", file);
        ok.IsEnabled = Request != null;
    }

    private async Task Choose()
    {
        string current = path.Text?.Trim() ?? "";
        var start = Path.GetDirectoryName(current) is { Length: > 0 } dir && Directory.Exists(dir) ? await Window.StorageProvider.TryGetFolderFromPathAsync(dir) : null;
        var picked = await Window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Lang.T("Choose file…"), SuggestedFileName = Path.GetFileName(current) is { Length: > 0 } n ? n : stem + Extension,
            DefaultExtension = ResultExport.Extension(Format), SuggestedStartLocation = start,
            FileTypeChoices = [new FilePickerFileType(Format == ExportFormat.Insert ? "SQL" : Format.ToString().ToUpperInvariant()) { Patterns = ["*." + ResultExport.Extension(Format)] }]
        });
        if (picked?.TryGetLocalPath() is { } local) path.Text = local;
    }

    /// Shows the dialog; what was chosen is remembered for the next one.
    public async Task<ResultExportRequest?> Show(Window owner)
    {
        var request = await Window.ShowDialog<ResultExportRequest?>(owner);
        if (request != null) Remember(request);
        return request;
    }

    internal void Remember(ResultExportRequest request)
    {
        remembered = new Choices(format.SelectedIndex, Math.Max(0, delimiter.SelectedIndex), header.IsChecked == true, nullText.Text ?? "",
            quoteAll.IsChecked == true, encoding.SelectedIndex, json.SelectedIndex, rows.Text?.Trim() ?? "1", compress.IsChecked == true);
        lastFolder = Path.GetDirectoryName(request.Path);
    }

    /// Forgets the choices, as at a fresh start; for tests.
    internal static void Forget() => (remembered, lastFolder) = (null, null);
}
