using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;

namespace RowPeek;

/// Theme registry: loads Themes.axaml, maps Fluent control resources onto the semantic
/// palette per variant, and binds control properties to palette keys from code.
internal static class AppTheme
{
    /// Fluent resource → semantic palette key. Applied inside every theme dictionary so it follows the variant.
    private static readonly (string Alias, string Key)[] Aliases =
    [
        ("TextControlBackground", "Bg.Input"),
        ("TextControlBackgroundPointerOver", "Bg.Input"),
        ("TextControlBackgroundFocused", "Bg.Input"),
        ("TextControlBorderBrush", "Border.Control"),
        ("TextControlBorderBrushPointerOver", "Border.Control"),
        ("TextControlBorderBrushFocused", "Border.Focus"),
        ("TextControlForeground", "Text.Primary"),
        ("TextControlForegroundPointerOver", "Text.Primary"),
        ("TextControlForegroundFocused", "Text.Primary"),
        ("TextControlPlaceholderForeground", "Text.Muted"),
        ("TextControlPlaceholderForegroundPointerOver", "Text.Muted"),
        ("TextControlPlaceholderForegroundFocused", "Text.Muted"),
        ("ButtonBackground", "Bg.Panel"),
        ("ButtonBackgroundPointerOver", "Bg.Hover"),
        ("ButtonBackgroundPressed", "Bg.Hover"),
        ("ButtonBorderBrush", "Border.Control"),
        ("ButtonBorderBrushPointerOver", "Border.Control"),
        ("ButtonBorderBrushPressed", "Border.Control"),
        ("ButtonForeground", "Text.Primary"),
        ("ButtonForegroundPointerOver", "Text.Primary"),
        ("ButtonForegroundPressed", "Text.Primary"),
        ("ComboBoxBackground", "Bg.Input"),
        ("ComboBoxBackgroundPointerOver", "Bg.Input"),
        ("ComboBoxBorderBrush", "Border.Control"),
        ("ComboBoxBorderBrushPointerOver", "Border.Control"),
        ("TreeViewItemBackgroundPointerOver", "Bg.Hover"),
        ("TreeViewItemBackgroundPressed", "Bg.Hover"),
        ("TreeViewItemBackgroundSelected", "Bg.Selected"),
        ("TreeViewItemBackgroundSelectedPointerOver", "Bg.Selected"),
        ("TreeViewItemBackgroundSelectedPressed", "Bg.Selected"),
        ("TreeViewItemForeground", "Text.Primary"),
        ("TreeViewItemForegroundPointerOver", "Text.Primary"),
        ("TreeViewItemForegroundSelected", "Text.Primary"),
        ("TreeViewItemForegroundSelectedPointerOver", "Text.Primary"),
        ("ListBoxItemBackgroundPointerOver", "Bg.Hover"),
        ("ListBoxItemBackgroundSelected", "Bg.Selected"),
        ("ListBoxItemBackgroundSelectedPointerOver", "Bg.Selected"),
        ("DataGridColumnHeaderBackgroundBrush", "Grid.Header"),
        ("DataGridColumnHeaderHoveredBackgroundBrush", "Bg.Hover"),
        ("DataGridColumnHeaderPressedBackgroundBrush", "Bg.Hover"),
        ("DataGridColumnHeaderForegroundBrush", "Text.Primary"),
        ("DataGridGridLinesBrush", "Grid.Lines"),
        ("DataGridFillerColumnGridLinesBrush", "Grid.Lines"),
        ("DataGridRowSelectedBackgroundBrush", "Bg.Selected"),
        ("DataGridRowSelectedHoveredBackgroundBrush", "Bg.Selected"),
        ("DataGridRowSelectedUnfocusedBackgroundBrush", "Bg.SelectedInactive"),
        ("DataGridRowSelectedHoveredUnfocusedBackgroundBrush", "Bg.SelectedInactive"),
        ("DataGridCellFocusVisualPrimaryBrush", "Accent"),
        ("DataGridCellFocusVisualSecondaryBrush", "Accent"),
        ("DataGridCurrencyVisualPrimaryBrush", "Accent")
    ];

    public static readonly (string Code, string Label, ThemeVariant Variant)[] Variants =
    [
        ("dark", "Dark", ThemeVariant.Dark),
        ("light", "Light", ThemeVariant.Light),
        ("system", "System", ThemeVariant.Default)
    ];

    public static void Install(Application app)
    {
        var include = new ResourceInclude(new Uri("avares://RowPeek/"))
        {
            Source = new Uri("avares://RowPeek/Themes.axaml")
        };
        var palette = (ResourceDictionary)include.Loaded;
        foreach (var variant in palette.ThemeDictionaries.Values.OfType<ResourceDictionary>())
            foreach (var (alias, key) in Aliases)
                if (variant.TryGetValue(key, out var value)) variant[alias] = value;
        app.Resources.MergedDictionaries.Add(palette);
        Apply(app, UiSettings.Theme);
    }

    public static void Apply(Application app, string code) =>
        app.RequestedThemeVariant = Variants.FirstOrDefault(v => v.Code == code).Variant ?? ThemeVariant.Dark;

    /// Binds a property to a palette key so it follows theme switches.
    public static T Res<T>(this T control, AvaloniaProperty property, string key) where T : StyledElement
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }

    public static Color ColorOf(Control anchor, string key) =>
        anchor.TryFindResource(key, anchor.ActualThemeVariant, out var value) && value is Color c ? c : Colors.Gray;
}
