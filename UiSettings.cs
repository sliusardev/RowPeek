namespace RowPeek;

/// Small persisted interface preferences (one text file per setting in local app data).
internal static class UiSettings
{
    private static string SettingsDirectory => AppPaths.DataDirectory;
    public static event Action? Changed;

    public static bool SplitDown { get; private set; } = Read("split-direction.txt", ["right", "down"]) == "down";
    public static double SplitRatio { get; private set; } = LoadWidth("split-percent.txt", 50, 20, 80) / 100;
    public static void SaveSplit(bool down, double ratio)
    {
        SplitDown = Write("split-direction.txt", down ? "down" : "right") == "down";
        SplitRatio = SaveWidth("split-percent.txt", ratio * 100, 20, 80) / 100;
    }

    public static int PageSize { get; private set; } = int.Parse(Read("page-size.txt", ["100", "300", "1000"]));
    public static void SavePageSize(int size)
    {
        if (size is not (100 or 300 or 1000)) throw new ArgumentOutOfRangeException(nameof(size));
        Write("page-size.txt", size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        PageSize = size;
    }

    public static string Density { get; private set; } = Read("density.txt", ["comfortable", "compact"]);
    public static bool Compact => Density == "compact";
    public static bool FilterBuilderOpen { get; private set; } = Read("filter-builder.txt", ["false", "true"]) == "true";
    public static void SaveFilterBuilder(bool open) => FilterBuilderOpen = Write("filter-builder.txt", open ? "true" : "false") == "true";
    public static bool PreviewChanges { get; private set; } = Read("preview-changes.txt", ["true", "false"]) == "true";
    public static void SavePreviewChanges(bool on) => PreviewChanges = Write("preview-changes.txt", on ? "true" : "false") == "true";
    public static string Theme { get; private set; } = Read("theme.txt", ["dark", "light", "system"]);
    public static double LogHeight { get; private set; } = LoadLogHeight();
    public static bool LogOpen { get; private set; } = Read("log-open.txt", ["true", "false"]) == "true";
    public static double ExplorerWidth { get; private set; } = LoadWidth("explorer-width.txt", 280, 180, 720);
    public static double TabsWidth { get; private set; } = LoadWidth("tabs-width.txt", 240, 150, 640);

    public static bool SearchColumns { get; private set; } = Read("search-columns.txt", ["false", "true"]) == "true";
    public static void SaveSearchColumns(bool on) => SearchColumns = Write("search-columns.txt", on ? "true" : "false") == "true";

    public static bool ValueOpen { get; private set; } = Read("value-open.txt", ["false", "true"]) == "true";
    public static bool RowFormOpen { get; private set; } = Read("row-form-open.txt", ["false", "true"]) == "true";
    public static double RowFormWidth { get; private set; } = LoadWidth("row-form-width.txt", 420, 300, 1200);
    public static void SaveRowForm(bool open, double width)
    {
        RowFormOpen = Write("row-form-open.txt", open ? "true" : "false") == "true";
        RowFormWidth = SaveWidth("row-form-width.txt", width, 300, 1200);
    }
    public static double ValueWidth { get; private set; } = LoadWidth("value-width.txt", 360, 220, 1200);
    public static void SaveValuePanel(bool open, double width)
    {
        ValueOpen = Write("value-open.txt", open ? "true" : "false") == "true";
        ValueWidth = SaveWidth("value-width.txt", width, 220, 1200);
    }

    public static void SaveExplorerWidth(double width) => ExplorerWidth = SaveWidth("explorer-width.txt", width, 180, 720);
    public static void SaveTabsWidth(double width) => TabsWidth = SaveWidth("tabs-width.txt", width, 150, 640);

    /// A stored panel width, clamped; anything unparsable or not finite falls back to the default.
    internal static double LoadWidth(string file, double fallback, double min, double max) =>
        double.TryParse(Read(file, [fallback.ToString(System.Globalization.CultureInfo.InvariantCulture)], any: true),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w) && double.IsFinite(w)
            ? Math.Clamp(w, min, max)
            : fallback;

    private static double SaveWidth(string file, double width, double min, double max)
    {
        double value = double.IsFinite(width) ? Math.Clamp(Math.Round(width), min, max) : min;
        Write(file, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return value;
    }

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
        string path = Path.Combine(SettingsDirectory, file);
        string temp = path + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            try
            {
                File.WriteAllText(temp, value);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (IOException) { /* keep the preference for this session */ }
        catch (UnauthorizedAccessException) { /* keep the preference for this session */ }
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
