using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

internal static class ButtonIcons
{
    public const string Back = "M19,12 H5 M11,5 L4,12 11,19";
    public const string New = "M12,5 V19 M5,12 H19";
    public const string Settings = "M3,7 H10 M15,7 H21 M3,17 H6 M11,17 H21 M10,4 H15 V10 H10 Z M6,14 H11 V20 H6 Z";
    public const string Connect = "M3,9 H9 V5 H15 V9 H21 V14 H15 V18 H9 V14 H3 Z";
    public const string Disconnect = "M3,9 H9 V5 H15 V9 H21 V14 H15 V18 H9 V14 H3 Z M16,4 L21,9 M21,4 L16,9";
    public const string Edit = "M4,20 L5,15 16,4 20,8 9,19 Z M14,6 L18,10";
    public const string Save = "M4,3 H17 L21,7 V21 H3 V3 Z M7,3 V9 H16 V3 M7,21 V14 H17 V21";
    public const string Filter = "M3,5 H21 L14,13 V18 L10,20 V13 Z";
    public const string Refresh = "M20,9 A8,8 0 1 0 20,16 M20,3 V9 H14";
    public const string Run = "M7,4 L20,12 7,20 Z";
    public const string Terminal = "M4,6 L10,12 4,18 M12,18 H20";
    public const string Check = "M4,12 L9,17 20,6";
    public const string Reset = "M4,10 A8,8 0 1 1 5,18 M4,4 V10 H10";
    public const string Folder = "M3,6 H9 L11,8 H21 V19 H3 Z";
    public const string Stop = "M5,5 H19 V19 H5 Z";

    public static void Set(Button button, string path)
    {
        var geometry = Geometry.Parse(path);
        button.ContentTemplate = new FuncDataTemplate<object?>((_, _) =>
        {
            var stroke = new Avalonia.Controls.Shapes.Path
            {
                Data = geometry, StrokeThickness = 1.4, StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round, [!Shape.StrokeProperty] = new Binding(nameof(Button.Foreground)) { Source = button }
            };
            var canvas = new Canvas { Width = 24, Height = 24, Children = { stroke } };
            return new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center,
                Children = { new Viewbox { Width = 14, Height = 14, Child = canvas },
                    new TextBlock { VerticalAlignment = VerticalAlignment.Center, [!TextBlock.TextProperty] = new Binding(".")
                    {
                        Converter = new FuncValueConverter<object?, string>(value => value?.ToString() ?? string.Empty)
                    } } }
            };
        });
    }
}
