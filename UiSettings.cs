namespace RowPeek;

/// Small persisted interface preferences (one text file per setting in local app data).
internal static class UiSettings
{
    private static string SettingsDirectory => AppPaths.DataDirectory;
    public static event Action? Changed;

    public static string Density { get; private set; } = Read("density.txt", ["comfortable", "compact"]);
    public static bool Compact => Density == "compact";
    public static string Theme { get; private set; } = Read("theme.txt", ["dark", "light", "system"]);
    public static double LogHeight { get; private set; } = LoadLogHeight();
    public static bool LogOpen { get; private set; } = Read("log-open.txt", ["true", "false"]) == "true";

    public static void SaveLog(bool open, double height)
    {
        LogOpen = Write("log-open.txt", open ? "true" : "false") == "true";
        LogHeight = Math.Clamp(height, 80, 2000);
        Write("log-height.txt", LogHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// Stored log panel height, clamped to 80-2000; anything unparsable or not finite (e.g. "NaN") falls back to 220.
    internal static double LoadLogHeight() =>
        double.TryParse(Read("log-height.txt", ["220"], any: true), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var h) && double.IsFinite(h)
            ? Math.Clamp(h, 80, 2000)
            : 220;

    public static void SaveDensity(string density)
    {
        Density = Write("density.txt", density == "compact" ? "compact" : "comfortable");
        Changed?.Invoke();
    }

    public static void SaveTheme(string theme)
    {
        Theme = Write("theme.txt", theme is "light" or "system" ? theme : "dark");
        Changed?.Invoke();
    }

    private static string Write(string file, string value)
    {
        Directory.CreateDirectory(SettingsDirectory);
        string path = Path.Combine(SettingsDirectory, file);
        string temp = path + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, value);
        File.Move(temp, path, true);
        return value;
    }

    /// Returns the stored value when it is allowed (or any non-empty value with <c>any</c>), otherwise the first (default) one.
    private static string Read(string file, string[] allowed, bool any = false)
    {
        try
        {
            string path = Path.Combine(SettingsDirectory, file);
            string value = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
            return allowed.Contains(value) || any && value.Length > 0 ? value : allowed[0];
        }
        catch (IOException) { return allowed[0]; }
        catch (UnauthorizedAccessException) { return allowed[0]; }
    }
}
