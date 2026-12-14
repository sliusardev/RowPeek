using System.Text.Json;

namespace RowPeek;

internal sealed record SavedQuery(Guid Id, string Name, string Folder, string Sql, Guid? ConnectionId,
    string? Database, DateTimeOffset Created, DateTimeOffset Updated);

internal sealed class SavedQueries(string path, Action<string>? warning = null)
{
    private static readonly object Gate = new();
    public static SavedQueries Default { get; } = new(Path.Combine(AppPaths.DataDirectory, "saved-queries.json"));
    public event Action<string>? Warning;

    public IReadOnlyList<SavedQuery> All()
    {
        lock (Gate)
        {
            if (!File.Exists(path)) return [];
            try
            {
                var rows = JsonSerializer.Deserialize<List<SavedQuery>>(File.ReadAllText(path));
                if (rows == null || rows.Any(q => q == null || q.Id == Guid.Empty || string.IsNullOrWhiteSpace(q.Name)
                    || q.Folder == null || q.Sql == null) || rows.DistinctBy(q => q.Id).Count() != rows.Count)
                    throw new JsonException();
                return rows;
            }
            catch (JsonException)
            {
                string bad = $"{path}.bad-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}";
                File.Move(path, bad);
                string message = Lang.T("Damaged saved queries moved to {0}", bad);
                warning?.Invoke(message);
                Warning?.Invoke(message);
                return [];
            }
        }
    }

    public SavedQuery? Find(string name, string folder, Guid? connectionId) =>
        All().FirstOrDefault(q => q.ConnectionId == connectionId && q.Folder == folder &&
            q.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<SavedQuery> Search(string? text, Guid? connectionId, bool includeShared) =>
        Filter(All(), text, connectionId, includeShared);

    internal static IReadOnlyList<SavedQuery> Filter(IReadOnlyList<SavedQuery> rows, string? text, Guid? connectionId, bool includeShared) =>
        rows.Where(q => (q.ConnectionId == null ? includeShared : connectionId == null || q.ConnectionId == connectionId)
            && (string.IsNullOrWhiteSpace(text) || q.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                || q.Sql.Contains(text, StringComparison.OrdinalIgnoreCase))).ToList();

    public SavedQuery Save(SavedQuery query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Name);
        lock (Gate)
        {
            var rows = All().ToList();
            int index = rows.FindIndex(q => q.Id == query.Id);
            var now = DateTimeOffset.UtcNow;
            query = query with { Created = index < 0 ? now : rows[index].Created, Updated = now };
            if (index < 0) rows.Add(query);
            else rows[index] = query;
            Write(rows);
            return query;
        }
    }

    public void Delete(Guid id) => Remove(q => q.Id == id);
    public void ForgetConnection(Guid connectionId) => Remove(q => q.ConnectionId == connectionId);

    private void Remove(Predicate<SavedQuery> match)
    {
        lock (Gate)
        {
            var rows = All().ToList();
            if (rows.RemoveAll(match) > 0) Write(rows);
        }
    }

    private void Write(List<SavedQuery> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = $"{path}.{Guid.NewGuid()}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(rows));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}