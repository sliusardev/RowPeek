using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// Source-level rules that keep the app themeable and fully translated.
public class GuardTests
{
    private static IEnumerable<string> Sources(string pattern) =>
        Directory.GetFiles(TestApp.RepoRoot, pattern, SearchOption.TopDirectoryOnly);

    [AvaloniaFact]
    public void Every_theme_defines_the_same_keys()
    {
        var palette = Application.Current!.Resources.MergedDictionaries.OfType<ResourceDictionary>().Single();
        var dark = ((ResourceDictionary)palette.ThemeDictionaries[ThemeVariant.Dark]).Keys.Select(k => k.ToString()).ToHashSet();
        var light = ((ResourceDictionary)palette.ThemeDictionaries[ThemeVariant.Light]).Keys.Select(k => k.ToString()).ToHashSet();
        Assert.Empty(dark.Except(light));
        Assert.Empty(light.Except(dark));
        Assert.Contains("TextControlBackground", dark);
        Assert.Contains("Text.Success", dark);
    }

    [Fact]
    public void No_colours_are_hardcoded_outside_the_theme()
    {
        var offenders = Sources("*.cs").Concat(Sources("*.axaml")).Where(f => !f.EndsWith("Themes.axaml"))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (f, i, line)))
            .Where(x => Regex.IsMatch(x.line, "Brush\\.Parse|Color\\.Parse|\"#[0-9A-Fa-f]{6,8}\""))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}: {x.line.Trim()}").ToList();
        Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders));
    }

    private static Dictionary<string, string> Ukrainian() =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(TestApp.RepoRoot, "Locales", "uk.json")))!;

    [Fact]
    public void Every_interface_string_has_a_ukrainian_translation()
    {
        var keys = new HashSet<string>();
        var call = new Regex("(?:Lang\\.T|Lang\\.Label|ButtonIcons\\.Tool)\\(\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        foreach (var file in Sources("*.cs"))
            foreach (Match m in call.Matches(File.ReadAllText(file))) keys.Add(Regex.Unescape(m.Groups[1].Value));
        foreach (Match m in Regex.Matches(File.ReadAllText(Path.Combine(TestApp.RepoRoot, "MainWindow.axaml")), "local:Tr (?:'([^']*)'|([A-Za-z]+))\\}"))
            keys.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        var missing = keys.Except(Ukrainian().Keys).ToList();
        Assert.True(missing.Count == 0, "Missing uk translations: " + string.Join(" | ", missing));
    }

    [Fact]
    public void Translations_keep_every_placeholder()
    {
        var placeholder = new Regex("\\{\\d+(?::[^}]*)?\\}");
        var broken = Ukrainian().Where(p =>
            !placeholder.Matches(p.Key).Select(m => m.Value).Order().SequenceEqual(placeholder.Matches(p.Value).Select(m => m.Value).Order()))
            .Select(p => p.Key).ToList();
        Assert.True(broken.Count == 0, "Placeholders differ: " + string.Join(" | ", broken));
    }
}
