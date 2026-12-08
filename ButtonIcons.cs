using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

/// Stroke icons drawn on a 24×24 canvas, shared by toolbars, the explorer tree and tabs.
internal static class ButtonIcons
{
    public const string Back = "M19,12 H5 M11,5 L4,12 11,19";
    public const string New = "M12,5 V19 M5,12 H19";
    public const string Minus = "M5,12 H19";
    public const string Settings = "M3,7 H10 M15,7 H21 M3,17 H6 M11,17 H21 M10,4 H15 V10 H10 Z M6,14 H11 V20 H6 Z";
    /// A plug (connect) and a plug pulled apart from its socket (disconnect); shapes after Lucide "plug"/"unplug" (ISC).
    public const string Connect = "M12,22 V17 M9,8 V2 M15,8 V2 M18,8 V13 A4,4 0 0 1 14,17 H10 A4,4 0 0 1 6,13 V8 Z";
    public const string Disconnect = "M19,5 L22,2 M2,22 L5,19 M6.3,20.3 A2.4,2.4 0 0 0 9.7,20.3 L12,18 L6,12 L3.7,14.3 A2.4,2.4 0 0 0 3.7,17.7 Z "
        + "M7.5,13.5 L10,11 M10.5,16.5 L13,14 M12,6 L18,12 L20.3,9.7 A2.4,2.4 0 0 0 20.3,6.3 L17.7,3.7 A2.4,2.4 0 0 0 14.3,3.7 Z";
    /// Panel toggles: up opens a bottom panel, down closes it.
    public const string ChevronUp = "M6,15 L12,9 18,15";
    public const string ChevronDown = "M6,9 L12,15 18,9";
    public const string Edit = "M4,20 L5,15 16,4 20,8 9,19 Z M14,6 L18,10";
    public const string Delete = "M4,7 H20 M9,7 V4 H15 V7 M6,7 L7,20 H17 L18,7 M10,11 V16 M14,11 V16";
    public const string Save = "M4,3 H17 L21,7 V21 H3 V3 Z M7,3 V9 H16 V3 M7,21 V14 H17 V21";
    public const string Submit = "M12,16 V4 M6,10 L12,4 18,10 M4,20 H20";
    public const string Export = "M12,4 V15 M7,10 L12,15 17,10 M4,20 H20";
    public const string Index = "M5,5 H19 M5,10 H15 M5,15 H11 M5,20 H8";
    public const string Lock = "M6,11 H18 V20 H6 Z M8.5,11 V8 A3.5,3.5 0 0 1 15.5,8 V11";
    public const string Search = "M4,11 A7,7 0 1 0 18,11 A7,7 0 1 0 4,11 Z M16,16 L21,21";
    public const string Close = "M6,6 L18,18 M18,6 L6,18";
    public const string Filter = "M3,5 H21 L14,13 V18 L10,20 V13 Z";
    public const string Refresh = "M20,9 A8,8 0 1 0 20,16 M20,3 V9 H14";
    public const string Run = "M7,4 L20,12 7,20 Z";
    /// A clock with a counter-clockwise arrow: the history of runs.
    public const string History = "M3,12 A9,9 0 1 0 6,5.3 M3,3 V8 H8 M12,7 V12 L15.5,14";
    public const string Terminal ="M4,6 L10,12 4,18 M12,18 H20";
    public const string Check = "M4,12 L9,17 20,6";
    public const string Reset = "M4,10 A8,8 0 1 1 5,18 M4,4 V10 H10";
    public const string Folder = "M3,6 H9 L11,8 H21 V19 H3 Z";
    public const string Stop = "M5,5 H19 V19 H5 Z";
    public const string Previous = "M15,5 L8,12 15,19";
    public const string Next = "M9,5 L16,12 9,19";
    public const string Database = "M4,6 A8,3 0 1 0 20,6 A8,3 0 1 0 4,6 Z M4,6 V18 A8,3 0 0 0 20,18 V6 M4,12 A8,3 0 0 0 20,12";
    public const string Schema = "M4,4 H20 V8 H4 Z M4,10 H20 V14 H4 Z M4,16 H20 V20 H4 Z";
    public const string Table = "M3,4 H21 V20 H3 Z M3,9 H21 M3,14.5 H21 M9,9 V20";
    public const string Column = "M4,4 H20 V20 H4 Z M10,4 V20";
    public const string Key = "M3,15 A4,4 0 1 0 11,15 A4,4 0 1 0 3,15 Z M9.8,12.2 L19,3 M15.5,6.5 L18.5,9.5 M13,9 L15.5,11.5";
    public const string SortBoth = "M8,4 V20 M4,8 L8,4 12,8 M16,20 V4 M12,16 L16,20 20,16";
    public const string SortAscending = "M12,20 V4 M6,10 L12,4 18,10";
    public const string SortDescending = "M12,4 V20 M6,14 L12,20 18,14";

    /// A stroked glyph of the given size, coloured by brush (or by the parent's Foreground when brush is null).
    public static Control Glyph(string path, IBrush? brush, double size = 14, double stroke = 1.6)
    {
        var shape = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(path), StrokeThickness = stroke, StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round, Stroke = brush
        };
        return new Viewbox
        {
            Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
            Child = new Canvas { Width = 24, Height = 24, Children = { shape } }
        };
    }

    /// A glyph whose stroke follows a palette key of the active theme.
    public static Control Themed(string path, string colorKey, double size = 14)
    {
        var glyph = (Viewbox)Glyph(path, null, size);
        ((Shape)((Canvas)glyph.Child!).Children[0]).Res(Shape.StrokeProperty, colorKey);
        return glyph;
    }

    public static void Set(Button button, string path)
    {
        var geometry = Geometry.Parse(path);
        button.ContentTemplate = new FuncDataTemplate<object?>((_, _) =>
        {
            var stroke = new Avalonia.Controls.Shapes.Path
            {
                Data = geometry, StrokeThickness = 1.6, StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round, [!Shape.StrokeProperty] = new Binding(nameof(Button.Foreground)) { Source = button }
            };
            var canvas = new Canvas { Width = 24, Height = 24, Children = { stroke } };
            var label = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                [!TextBlock.TextProperty] = new Binding(".") { Converter = new FuncValueConverter<object?, string>(v => v?.ToString() ?? "") },
                [!Visual.IsVisibleProperty] = new Binding(".") { Converter = new FuncValueConverter<object?, bool>(v => !string.IsNullOrEmpty(v?.ToString())) }
            };
            return new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
                Children = { new Viewbox { Width = 15, Height = 15, Child = canvas }, label }
            };
        });
    }

    /// Flat icon-only toolbar button with a localized tooltip.
    public static Button Tool(string tooltipKey, string path)
    {
        var button = new Button { Content = "", Classes = { "tool" } };
        button.Bind(ToolTip.TipProperty, Lang.Label(tooltipKey));
        Set(button, path);
        return button;
    }

    public static Border Separator() => new Border
    {
        Width = 1, Height = 16, Margin = new Thickness(5, 0), VerticalAlignment = VerticalAlignment.Center
    }.Res(Border.BackgroundProperty, "Border.Control");
}
