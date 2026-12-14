using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class SavedQueriesTests
{
    public static string FileName() => Path.Combine(AppPaths.DataDirectory, Guid.NewGuid() + ".json");
    internal static SavedQuery Sample(Guid? id) => new(Guid.NewGuid(), "Orders", "Reports/Monthly",
        "SELECT * FROM orders", id, "shop", default, default);

    [Fact]
    public void Persists_replacements_and_filters_by_scope()
    {
        var path = FileName();
        var store = new SavedQueries(path);
        var id = Guid.NewGuid();
        var q = store.Save(Sample(id));
        var shared = store.Save(Sample(null));
        store.Save(Sample(Guid.NewGuid()));
        var updated = store.Save(q with { Sql = "SELECT 42" });
        store = new(path);
        Assert.Equal(updated, store.Find("orders", q.Folder, id));
        Assert.Equal(q.Created, updated.Created);
        Assert.Equal(updated, Assert.Single(store.Search("select 42", id, false)));
        Assert.Equal(2, store.Search("ORD", id, true).Count);
        Assert.Equal(3, store.Search("", null, true).Count);
        store.ForgetConnection(id);
        Assert.Equal(shared, Assert.Single(store.Search(null, id, true)));
        store.Delete(shared.Id);
        Assert.Single(store.All());
    }

    [Fact]
    public void Quarantines_corrupt_file_and_warns()
    {
        var path = FileName();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{");
        string? warning = null;
        Assert.Empty(new SavedQueries(path, x => warning = x).All());
        Assert.NotNull(warning);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".bad-*"));
    }
}