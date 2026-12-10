using System.Text.Json;

namespace RowPeek;

internal sealed record ColumnLayout(string Name, bool Hidden, double? Width);
internal sealed record TableLayout(DateTime Modified, ColumnLayout[] Columns);

internal static class TableLayouts
{
    private static string PathName => Path.Combine(AppPaths.DataDirectory, "table-layouts.json");
    private static string Key(Guid profile, TableName table) =>
        $"{profile}/{Uri.EscapeDataString(table.Schema)}/{Uri.EscapeDataString(table.Table)}";

    private static Dictionary<string, TableLayout> Read()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, TableLayout>>(File.ReadAllText(PathName)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            if (e is not FileNotFoundException and not DirectoryNotFoundException) System.Diagnostics.Trace.TraceWarning(e.Message);
            return [];
        }
    }

    public static ColumnLayout[] Load(Guid profile, TableName table) =>
        Read().GetValueOrDefault(Key(profile, table))?.Columns?.Where(c => c?.Name != null).DistinctBy(c => c.Name).ToArray() ?? [];

    public static void Save(Guid profile, TableName table, ColumnLayout[] columns) => Update(layouts =>
    {
        string key = Key(profile, table);
        if (columns.Length == 0) layouts.Remove(key);
        else layouts[key] = new(DateTime.UtcNow, columns);
        foreach (var stale in layouts.OrderByDescending(pair => pair.Value?.Modified).Skip(2000).ToList())
            layouts.Remove(stale.Key);
    });

    public static void Delete(Guid profile) => Update(layouts =>
    {
        foreach (var key in layouts.Keys.Where(key => key.StartsWith(profile + "/", StringComparison.Ordinal)).ToList())
            layouts.Remove(key);
    });

    private static void Update(Action<Dictionary<string, TableLayout>> change)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            using var guard = new FileStream(PathName + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            var layouts = Read();
            change(layouts);
            string temp = PathName + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(layouts));
            File.Move(temp, PathName, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning(e.Message); }
    }
}
