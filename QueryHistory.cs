using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RowPeek;

internal enum QueryOutcome { Succeeded, Failed, Cancelled }

/// One run of the SQL console: what ran, where, when, how long it took and how it ended.
internal sealed record QueryRecord(DateTimeOffset At, Guid ConnectionId, string Connection, string? Database, string Sql,
    long Milliseconds, long? Rows, QueryOutcome Outcome, string? Error = null);

/// Every SQL the console ran, kept in a file of one JSON object per line, newest last. Appending is cheap; the file
/// is rewritten with the newest <see cref="Limit"/> runs once it grows a tenth past that. A damaged line is skipped,
/// never the whole history.
internal sealed class QueryHistory(string path, int limit = 5000)
{
    /// Longer SQL (a pasted dump, say) is not kept.
    public const int MaxSql = 100_000;
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly object gate = new();
    private int? lines;

    public static QueryHistory Default { get; } = new(System.IO.Path.Combine(AppPaths.DataDirectory, "query-history.jsonl"));
    public string Path { get; } = path;
    public int Limit { get; } = Math.Max(1, limit);
    /// Raised after a run is added or the history is cleared, on the thread that did it.
    public event Action? Changed;

    public void Add(QueryRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.Sql) || record.Sql.Length > MaxSql) return;
        if (record.Error is { Length: > 500 } error) record = record with { Error = error[..500] + "…" };
        string line = JsonSerializer.Serialize(record, Json);
        lock (gate)
        {
            bool appended = false;
            if (!Retry(() =>
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                using var guard = new FileStream(Path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                lines ??= File.Exists(Path) ? File.ReadLines(Path).Count() : 0;
                if (!appended)
                {
                    using var file = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    var bytes = Encoding.UTF8.GetBytes(line + "\n");
                    file.Write(bytes);
                    appended = true;
                    lines++;
                }
                if (lines > Limit + Limit / 10) Rewrite(Read().TakeLast(Limit).ToList());
            }) && !appended) return;
        }
        Changed?.Invoke();
    }

    /// The kept runs, oldest first.
    public List<QueryRecord> Load()
    {
        lock (gate)
        {
            List<QueryRecord> all = [];
            Retry(() => all = Read().TakeLast(Limit).ToList());
            return all;
        }
    }

    public void Clear()
    {
        lock (gate) Retry(() =>
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            using var guard = new FileStream(Path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            Rewrite([]);
        });
        Changed?.Invoke();
    }

    private List<QueryRecord> Read()
    {
        var found = new List<QueryRecord>();
        if (!File.Exists(Path)) return found;
        using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            try
            {
                if (JsonSerializer.Deserialize<QueryRecord>(line, Json) is { Sql: not null, Connection: not null } r) found.Add(r);
            }
            catch (JsonException) { /* a line cut short by a crash; the rest still count */ }
        }
        return found;
    }

    private void Rewrite(List<QueryRecord> records)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        string temp = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(temp, records.Select(r => JsonSerializer.Serialize(r, Json)), new UTF8Encoding(false));
            File.Move(temp, Path, true);
        }
        finally { File.Delete(temp); }
        lines = records.Count;
    }

    /// Another RowPeek window may hold the file for a moment; a history that cannot be written is not worth an error.
    private static bool Retry(Action action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { action(); return true; }
            catch (IOException) when (attempt < 4) { Thread.Sleep(25); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
