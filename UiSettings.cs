namespace RowPeek;

/// Small persisted interface preferences (one text file per setting in local app data).
internal static class UiSettings
{
    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RowPeek");
    public static event Action? Changed;

    public static string Density { get; private set; } = Read("density.txt", ["comfortable", "compact"]);
    public static bool Compact => Density == "compact";
    public static string Theme { get; private set; } = Read("theme.txt", ["dark", "light", "system"]);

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

    /// Returns the stored value when it is one of the allowed values, otherwise the first (default) one.
    private static string Read(string file, string[] allowed)
    {
        try
        {
            string path = Path.Combine(SettingsDirectory, file);
            string value = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
            return allowed.Contains(value) ? value : allowed[0];
        }
        catch (IOException) { return allowed[0]; }
        catch (UnauthorizedAccessException) { return allowed[0]; }
    }
}
