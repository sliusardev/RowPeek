using System.Text.Json;

namespace RowPeek;

internal static class ProfileStore
{
    private static string DirectoryPath => AppPaths.DataDirectory;
    private static string FilePath => Path.Combine(DirectoryPath, "connections.json");

    public static List<Profile> Load() => File.Exists(FilePath)
        ? JsonSerializer.Deserialize<List<Profile>>(File.ReadAllText(FilePath))
          ?? throw new InvalidDataException(Lang.T("Could not read the connection list."))
        : [];

    public static void Save(Profile profile) => Update(profiles =>
    {
        int index = profiles.FindIndex(p => p.Id == profile.Id);
        if (index >= 0) profiles[index] = profile;
        else profiles.Add(profile);
    });

    public static List<Profile> Import(IEnumerable<Profile> selected)
    {
        var added = new List<Profile>();
        Update(profiles =>
        {
            foreach (var profile in selected)
            {
                if (profiles.Any(p => ConnectionTransfer.SameServer(p, profile))) continue;
                profiles.Add(profile);
                added.Add(profile);
            }
        });
        return added;
    }

    public static void Delete(Guid id)
    {
        Update(profiles => profiles.RemoveAll(p => p.Id == id));
        TableLayouts.Delete(id);
    }

    private static void Update(Action<List<Profile>> change)
    {
        Directory.CreateDirectory(DirectoryPath);
        using var guard = new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var profiles = Load();
        change(profiles);
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(profiles));
        File.Move(temporary, FilePath, true);
    }
}
