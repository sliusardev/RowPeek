using System.ComponentModel;
using Avalonia.Data;
using Avalonia.Data.Converters;
using System.Globalization;
using System.Text.Json;
using Avalonia.Markup.Xaml;

namespace RowPeek;

internal static class Lang
{
    private static readonly string Settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RowPeek", "language.txt");
    public static readonly (string Code, string Label)[] Languages = [("en", "English"), ("uk", "Українська")];
    public static string Current { get; private set; } = ReadLanguage();
    private static Dictionary<string, string> Messages = Load(Current);

    private static string ReadLanguage()
    {
        try { return File.Exists(Settings) && File.ReadAllText(Settings).Trim() is string code && Languages.Any(x => x.Code == code) ? code : "en"; }
        catch (IOException) { return "en"; }
        catch (UnauthorizedAccessException) { return "en"; }
    }

    private static Dictionary<string, string> Load(string code)
    {
        if (code == "en") return [];
        using var file = typeof(Lang).Assembly.GetManifestResourceStream($"RowPeek.Locales.{code}.json");
        return file == null ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(file) ?? [];
    }

    public static string T(string english, params object[] args)
    {
        string text = Messages.GetValueOrDefault(english, english);
        return args.Length == 0 ? text : string.Format(CultureInfo.GetCultureInfo(Current), text, args);
    }

    private sealed class LanguageSource : INotifyPropertyChanged
    {
        public string Code => Current;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Refresh() => PropertyChanged?.Invoke(this, new(nameof(Code)));
    }

    private static readonly LanguageSource Source = new();

    public static Binding Live(Func<string> render) => new(nameof(LanguageSource.Code))
    {
        Source = Source, Mode = BindingMode.OneWay,
        Converter = new FuncValueConverter<string, string>(_ => render())
    };

    public static Binding Label(string key) => Live(() => T(key));

    public static void Save(string code)
    {
        var translations = Load(code);
        Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
        string temp = Settings + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, code);
        File.Move(temp, Settings, true);
        Current = code;
        Messages = translations;
        Source.Refresh();
    }
}

public sealed class TrExtension(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Lang.Label(text);
}
