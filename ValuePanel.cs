using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using AvaloniaEdit;

namespace RowPeek;

internal enum ValueMode { Text, Json, Hex, Image }

/// Side panel with the whole value of the current cell: long text, formatted JSON, BLOB as hex or as a picture.
/// A table cell can be edited here; Ctrl+Enter (or moving to another cell) applies the edit.
internal sealed class ValuePanel : DockPanel
{
    internal const int HexLimit = 64 * 1024;
    internal readonly TextEditor editor = new()
    {
        ShowLineNumbers = false, WordWrap = true, FontSize = 13, FontFamily = DataPage.Mono, Padding = new Thickness(8, 6)
    };
    internal readonly ComboBox mode = new() { MinWidth = 90, VerticalAlignment = VerticalAlignment.Center, Classes = { "toolbarCombo" } };
    internal readonly Button apply = ButtonIcons.Tool("Apply (Ctrl+Enter)", ButtonIcons.Check);
    internal readonly Button saveFile = ButtonIcons.Tool("Save to file…", ButtonIcons.Export);
    private readonly ToggleButton wrap = new() { Content = "", Classes = { "tool" }, IsChecked = true };
    private readonly TextBlock title = new() { VerticalAlignment = VerticalAlignment.Center, FontFamily = DataPage.Mono, FontSize = 12,
        Margin = new Thickness(8, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 180 };
    internal readonly TextBlock status = new() { FontSize = 12, Margin = new Thickness(8, 4), TextWrapping = TextWrapping.Wrap };
    private readonly Image image = new() { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    private readonly ScrollViewer imageView;
    private readonly TextBlock empty = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12) };
    private object? value;
    private Action<string?>? onApply;
    private string shownText = "";
    private bool showing;
    private Bitmap? bitmap;

    /// What the panel shows; null when no cell is current.
    internal object? Value => value;
    internal bool Editable => onApply != null;
    internal ValueMode Mode => mode.SelectedItem is ValueMode m ? m : ValueMode.Text;
    internal bool Changed => Editable && editor.Text != shownText;

    public ValuePanel()
    {
        this.Res(BackgroundProperty, "Bg.Editor");
        editor.Res(TextEditor.BackgroundProperty, "Bg.Editor").Res(TextEditor.ForegroundProperty, "Text.Primary");
        ButtonIcons.Set(wrap, "M4,6 H20 M4,12 H17 A3,3 0 0 1 17,18 H13 M15,16 L13,18 15,20 M4,18 H9");
        wrap.Bind(ToolTip.TipProperty, Lang.Label("Wrap lines"));
        wrap.IsCheckedChanged += (_, _) => editor.WordWrap = wrap.IsChecked == true;
        mode.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<ValueMode>((m, _) =>
            new TextBlock { [!TextBlock.TextProperty] = Lang.Label(m switch
            {
                ValueMode.Json => "JSON", ValueMode.Hex => "Hex", ValueMode.Image => "Image", _ => "Text"
            }) });
        mode.SelectionChanged += (_, _) => { if (!showing) Render(); };
        apply.Click += (_, _) => Commit();
        saveFile.Click += async (_, _) => await SaveToFile();
        editor.TextChanged += (_, _) => { if (!showing) UpdateStatus(); };
        editor.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control) { e.Handled = true; Commit(); }
            else if (e.Key == Key.Escape && Changed) { e.Handled = true; Render(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        imageView = new ScrollViewer { Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(8), IsVisible = false };

        var caption = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold, Margin = new Thickness(8, 0, 0, 0) };
        caption.Bind(TextBlock.TextProperty, Lang.Label("Value"));
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
            Children = { mode, wrap, saveFile, apply } };
        var row = new DockPanel { Children = { right, caption, title } };
        SetDock(right, Dock.Right); SetDock(caption, Dock.Left);
        var toolbar = new Border { Classes = { "toolbar" }, Child = row };
        SetDock(toolbar, Dock.Top);
        status.Res(TextBlock.ForegroundProperty, "Text.Muted");
        title.Res(TextBlock.ForegroundProperty, "Text.Muted");
        var footer = new Border { Child = status, BorderThickness = new Thickness(0, 1, 0, 0) }.Res(Border.BorderBrushProperty, "Border.Subtle");
        SetDock(footer, Dock.Bottom);
        Children.Add(toolbar);
        Children.Add(footer);
        Children.Add(new Grid { Children = { editor, imageView, empty } });
        Show(null, null);
    }

    /// Shows a value (DBNull or null for NULL; null name for no cell). With apply the text can be edited and is passed back.
    public void Show(string? name, object? shown, Action<string?>? applyEdit = null, Func<object, string>? format = null)
    {
        Commit();
        bitmap?.Dispose();
        bitmap = null;
        value = name == null ? null : shown ?? DBNull.Value;
        formatter = format ?? TableSql.Format;
        onApply = name == null ? null : applyEdit;
        title.Text = name ?? "";
        showing = true;
        var modes = Modes(value);
        mode.ItemsSource = modes;
        mode.SelectedItem = DefaultMode(value, modes);
        mode.IsEnabled = modes.Length > 1;
        showing = false;
        Render();
    }

    private Func<object, string> formatter = TableSql.Format;

    /// Drops an edit not yet applied, so it is not applied when the cell changes.
    public void Discard() => shownText = editor.Text;

    /// Applies an edit made in the panel to the cell, if the text changed.
    public void Commit()
    {
        if (!Changed) return;
        string? text = editor.Text;
        shownText = text;
        onApply!(text);
        UpdateStatus();
    }

    internal static ValueMode[] Modes(object? value) => value switch
    {
        byte[] bytes when ImageKind(bytes) != null => [ValueMode.Image, ValueMode.Hex, ValueMode.Text],
        byte[] => [ValueMode.Hex, ValueMode.Text],
        string s when PrettyJson(s) != null => [ValueMode.Json, ValueMode.Text],
        _ => [ValueMode.Text]
    };

    private static ValueMode DefaultMode(object? value, ValueMode[] modes) => modes[0];

    private void Render()
    {
        showing = true;
        bool picture = false;
        string text = "";
        if (value is null) empty.Bind(TextBlock.TextProperty, Lang.Label("Select a cell to see its value."));
        else if (value is DBNull) text = "";
        else if (value is byte[] bytes)
        {
            switch (Mode)
            {
                case ValueMode.Image:
                    try { bitmap ??= new Bitmap(new MemoryStream(bytes)); image.Source = bitmap; picture = true; }
                    catch (Exception) { text = Hex(bytes); }
                    break;
                case ValueMode.Text: text = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, HexLimit * 16)); break;
                default: text = Hex(bytes); break;
            }
        }
        else
        {
            string raw = value is string s ? s : formatter(value);
            text = Mode == ValueMode.Json ? PrettyJson(raw) ?? raw : raw;
        }
        empty.IsVisible = value is null;
        imageView.IsVisible = picture;
        editor.IsVisible = value is not null && !picture;
        editor.IsReadOnly = !Editable || value is byte[];
        editor.Text = text;
        shownText = text;
        editor.ScrollToHome();
        apply.IsVisible = Editable && value is not byte[];
        saveFile.IsVisible = value is byte[];
        showing = false;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        apply.IsEnabled = Changed;
        apply.Classes.Set("accent", Changed);
        status.Res(TextBlock.ForegroundProperty, "Text.Muted");
        if (value is null) { status.Text = ""; return; }
        if (value is DBNull && !Changed) { status.Text = "NULL" + (Editable ? " · " + Lang.T("type a value and press Ctrl+Enter") : ""); return; }
        if (value is byte[] bytes)
        {
            status.Text = Mode == ValueMode.Image && bitmap != null
                ? Lang.T("{0} × {1} px · {2:N0} bytes", bitmap.PixelSize.Width, bitmap.PixelSize.Height, bytes.Length)
                : Lang.T("{0:N0} bytes", bytes.Length) + (bytes.Length > HexLimit && Mode == ValueMode.Hex
                    ? " · " + Lang.T("first {0:N0} bytes shown", HexLimit) : "");
            return;
        }
        string text = editor.Text;
        string info = Lang.T("{0:N0} characters", text.Length);
        if (Mode == ValueMode.Json && PrettyJson(text) == null)
        {
            status.Res(TextBlock.ForegroundProperty, "Text.Warning");
            info += " · " + Lang.T("not valid JSON");
        }
        if (Changed) info += " · " + Lang.T("not applied: Ctrl+Enter applies, Esc reverts");
        else if (!Editable) info += " · " + Lang.T("Read-only");
        status.Text = info;
    }

    private async Task SaveToFile()
    {
        if (value is not byte[] bytes || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        string extension = ImageKind(bytes) ?? "bin";
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Lang.T("Save to file…"), SuggestedFileName = (title.Text is { Length: > 0 } t ? t : "value") + "." + extension,
            DefaultExtension = extension
        });
        if (file == null) return;
        await using var stream = await file.OpenWriteAsync();
        await stream.WriteAsync(bytes);
        status.Text = Lang.T("Exported: {0}", file.Name);
    }

    /// The JSON indented with two spaces and readable non-ASCII text; null when the text is not a JSON object or array.
    internal static string? PrettyJson(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length < 2 || !(trimmed[0] == '{' && trimmed[^1] == '}' || trimmed[0] == '[' && trimmed[^1] == ']')) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                document.WriteTo(writer);
            return Encoding.UTF8.GetString(buffer.ToArray()).Replace("\r\n", "\n");
        }
        catch (JsonException) { return null; }
    }

    /// The file extension of a PNG, JPEG, GIF, BMP or WebP picture, from its first bytes; null for other data.
    internal static string? ImageKind(byte[] b) =>
        b.Length >= 8 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G' ? "png"
        : b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ? "jpg"
        : b.Length >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8' ? "gif"
        : b.Length >= 14 && b[0] == 'B' && b[1] == 'M' ? "bmp"
        : b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P' ? "webp"
        : null;

    /// Offset, 16 bytes in hex and their printable ASCII, per line; at most HexLimit bytes.
    internal static string Hex(byte[] bytes)
    {
        int length = Math.Min(bytes.Length, HexLimit);
        var text = new StringBuilder(length / 16 * 78 + 80);
        for (int line = 0; line < length; line += 16)
        {
            text.Append(line.ToString("X8")).Append("  ");
            for (int i = 0; i < 16; i++)
            {
                if (line + i < length) text.Append(bytes[line + i].ToString("X2")).Append(' ');
                else text.Append("   ");
                if (i == 7) text.Append(' ');
            }
            text.Append(' ');
            for (int i = line; i < Math.Min(line + 16, length); i++)
                text.Append(bytes[i] is >= 0x20 and < 0x7F ? (char)bytes[i] : '.');
            text.Append('\n');
        }
        return text.ToString().TrimEnd('\n');
    }

    /// The main view with this panel beside it on the right, behind a draggable divider; the panel's width and visibility persist.
    internal static Grid Beside(Control main, ValuePanel panel, ToggleButton toggle, RowForm? form = null, ToggleButton? showForm = null)
    {
        var host = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        var split = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Width = 1 };
        split.Res(GridSplitter.BackgroundProperty, "Border.Divider");
        Grid.SetColumn(split, 1); Grid.SetColumn(panel, 2);
        host.Children.Add(main); host.Children.Add(split); host.Children.Add(panel);
        if (form != null) { Grid.SetColumn(form, 2); host.Children.Add(form); }
        void Apply()
        {
            bool record = showForm?.IsChecked == true;
            if (form != null) form.IsVisible = record;
            panel.IsVisible = toggle.IsChecked == true && !record;
            split.IsVisible = panel.IsVisible || record;
            var column = host.ColumnDefinitions[2];
            column.MinWidth = record ? 300 : panel.IsVisible ? 220 : 0;
            column.MaxWidth = 1200;
            column.Width = split.IsVisible ? new GridLength(record ? UiSettings.RowFormWidth : UiSettings.ValueWidth) : GridLength.Auto;
        }
        split.DragCompleted += (_, _) =>
        {
            double width = host.ColumnDefinitions[2].ActualWidth;
            if (showForm?.IsChecked == true) UiSettings.SaveRowForm(true, width);
            else UiSettings.SaveValuePanel(true, width);
        };
        if (showForm != null) showForm.IsChecked = UiSettings.RowFormOpen;
        toggle.IsChecked = showForm?.IsChecked != true && UiSettings.ValueOpen;
        Apply();
        if (showForm != null) showForm.IsCheckedChanged += (_, _) =>
        {
            bool open = showForm.IsChecked == true;
            if (open) toggle.IsChecked = false;
            else form?.Commit();
            UiSettings.SaveRowForm(open, UiSettings.RowFormWidth);
            Apply();
        };
        toggle.IsCheckedChanged += (_, _) =>
        {
            bool open = toggle.IsChecked == true;
            if (!open) panel.Commit();
            if (open && showForm != null) showForm.IsChecked = false;
            Apply();
            UiSettings.SaveValuePanel(open, UiSettings.ValueWidth);
            if (open) panel.Refresh?.Invoke();
        };
        return host;
    }

    /// Re-reads the current cell; set by the page that hosts the panel.
    internal Action? Refresh { get; set; }

    internal static ToggleButton Toggle()
    {
        var toggle = new ToggleButton { Content = "", Classes = { "tool", "valuePanel" } };
        ButtonIcons.Set(toggle, "M3,4 H21 V20 H3 Z M14,4 V20 M16.5,9 H19 M16.5,12 H19 M16.5,15 H19");
        toggle.Bind(ToolTip.TipProperty, Lang.Label("Value panel (Shift+Enter)"));
        return toggle;
    }
}
