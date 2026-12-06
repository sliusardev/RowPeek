namespace RowPeek;

/// Where RowPeek keeps its local data (profiles, settings). ROWPEEK_DATA_DIR overrides it, e.g. for tests.
internal static class AppPaths
{
    public static string DataDirectory { get; } =
        Environment.GetEnvironmentVariable("ROWPEEK_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RowPeek");
}
