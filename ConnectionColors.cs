using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;

namespace RowPeek;

/// How a connection's label colour is drawn: a short bar before its name in the tree, the title bar and its tabs,
/// and a tint over the title bar. The colours are palette keys, so each theme has its own shade.
internal static class ConnectionColors
{
    public static Control? TierBadge(DeploymentTier tier)
    {
        if (tier == DeploymentTier.None) return null;
        string key = $"Env.{tier}";
        var text = new TextBlock { FontSize = 10, Text = tier switch {
            DeploymentTier.Production => "PROD", DeploymentTier.Staging => "STAGE", DeploymentTier.Development => "DEV", _ => "LOCAL" } };
        return new Border { BorderThickness = new Thickness(1), Padding = new Thickness(3, 0), Margin = new Thickness(5, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = text.Res(TextBlock.ForegroundProperty, key) }.Res(Border.BorderBrushProperty, key);
    }

    internal static void AddBanner(StackPanel body, Profile? profile, string? schema)
    {
        if (profile?.Tier is DeploymentTier.Staging or DeploymentTier.Production)
            body.Children.Insert(0, new TextBlock { Text = SafeModeGate.Banner(profile, schema) }.Res(TextBlock.ForegroundProperty, $"Env.{profile.Tier}"));
    }

    /// The palette key of the colour, or null for no colour.
    public static string? Key(ConnectionColor color) => color == ConnectionColor.None ? null : $"Connection.{color}";

    /// The title bar background: the colour's soft tint, or the plain panel colour.
    public static string TitleBackground(ConnectionColor color) => color == ConnectionColor.None ? "Bg.Panel" : $"Connection.{color}.Tint";

    public static string Name(ConnectionColor color) => Lang.T(color == ConnectionColor.None ? "No color" : color.ToString());

    /// The bar before a connection's name; null when the connection has no colour.
    public static Border? Mark(ConnectionColor color)
    {
        if (Key(color) is not { } key) return null;
        var bar = new Border
        {
            Width = 3, Height = 14, CornerRadius = new CornerRadius(1.5), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0), Tag = color
        };
        ToolTip.SetTip(bar, Name(color));
        return bar.Res(Border.BackgroundProperty, key);
    }

    /// The mark, or an empty space of the same width, so icons in a list of connections and tabs stay in line.
    public static Control Slot(ConnectionColor color) =>
        Mark(color) ?? new Border { Width = 3, Height = 14, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };

    /// A choice in the connection dialog: a round swatch (an empty ring for no colour) and the colour's name.
    public static Control Choice(ConnectionColor color)
    {
        var swatch = new Ellipse { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
        if (Key(color) is { } key) swatch.Res(Shape.FillProperty, key);
        else { swatch.StrokeThickness = 1; swatch.Res(Shape.StrokeProperty, "Text.Muted"); }
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { swatch, new TextBlock { Text = Name(color), VerticalAlignment = VerticalAlignment.Center } }
        };
    }
}
