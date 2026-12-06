namespace RowPeek;

internal static class UiSettings
{
    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RowPeek");
    private static readonly string DensityPath = Path.Combine(SettingsDirectory, "density.txt");
    public static event Action? Changed;

    public static string Density { get; private set; } = ReadDensity();
    public static bool Compact => Density == "compact";

    public static void SaveDensity(string density)
    {
        string normalized = density == "compact" ? "compact" : "comfortable";
        Directory.CreateDirectory(SettingsDirectory);
        string temp = DensityPath + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, normalized);
        File.Move(temp, DensityPath, true);
        Density = normalized;
        Changed?.Invoke();
    }

    private static string ReadDensity()
    {
        try
        {
            string value = File.Exists(DensityPath) ? File.ReadAllText(DensityPath).Trim() : "";
            return value == "compact" ? "compact" : "comfortable";
        }
        catch (IOException) { return "comfortable"; }
        catch (UnauthorizedAccessException) { return "comfortable"; }
    }
}
