using System.Text.Json;

namespace RowPeek;

internal static class ProfileStore
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RowPeek");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "connections.json");

    public static List<Profile> Load() => File.Exists(FilePath)
        ? JsonSerializer.Deserialize<List<Profile>>(File.ReadAllText(FilePath))
          ?? throw new InvalidDataException(Lang.T("Could not read the connection list."))
        : [];

    public static void Save(Profile profile)
    {
        Directory.CreateDirectory(DirectoryPath);
        using var guard = new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var profiles = Load();
        int index = profiles.FindIndex(p => p.Id == profile.Id);
        if (index >= 0) profiles[index] = profile;
        else profiles.Add(profile);
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(profiles));
        File.Move(temporary, FilePath, true);
    }
}
