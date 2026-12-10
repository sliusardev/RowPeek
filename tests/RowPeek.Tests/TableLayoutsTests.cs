using System.Text.Json;
using Xunit;

namespace RowPeek.Tests;

public class TableLayoutsTests
{
    [Fact]
    public void Damaged_layouts_recover_and_eviction_preserves_recent_tables()
    {
        string path = Path.Combine(AppPaths.DataDirectory, "table-layouts.json");
        Directory.CreateDirectory(AppPaths.DataDirectory);
        byte[]? before = File.Exists(path) ? File.ReadAllBytes(path) : null;
        try
        {
            var profile = Guid.NewGuid();
            var table = new TableName("a/b", "c");
            File.WriteAllText(path, "{");
            Assert.Empty(TableLayouts.Load(profile, table));
            var old = Enumerable.Range(0, 2000).ToDictionary(i => i.ToString(),
                i => new TableLayout(DateTime.UnixEpoch.AddSeconds(i), []));
            File.WriteAllText(path, JsonSerializer.Serialize(old));
            TableLayouts.Save(profile, table, [new("value", true, 100)]);
            Assert.True(Assert.Single(TableLayouts.Load(profile, table)).Hidden);
            Assert.Empty(TableLayouts.Load(profile, new TableName("a", "b/c")));
            var kept = JsonSerializer.Deserialize<Dictionary<string, TableLayout>>(File.ReadAllText(path))!;
            Assert.Equal(2000, kept.Count);
            Assert.False(kept.ContainsKey("0"));
            TableLayouts.Delete(profile);
            Assert.Empty(TableLayouts.Load(profile, table));
        }
        finally
        {
            if (before == null) File.Delete(path);
            else File.WriteAllBytes(path, before);
        }
    }
}
