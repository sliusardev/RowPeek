namespace RowPeek;

internal enum LogKind { Statement, Info, Warning, Error, Success }
internal enum OperationState { Running, Succeeded, Failed, Cancelled }

internal sealed record LogEntry(DateTime Time, LogKind Kind, string Text, TimeSpan? Duration = null, long? Rows = null, long? Line = null);

/// One logged operation (drop, import, console run …). Thread-safe: imports write from a worker thread,
/// the panel reads snapshots on a timer and compares Version.
internal sealed class LogOperation(string title, string connection)
{
    private readonly object gate = new();
    private readonly List<LogEntry> entries = [];
    private int kept, keptErrors;

    public string Title { get; } = title;
    public string Connection { get; } = connection;
    public DateTime Started { get; } = DateTime.Now;
    public DateTime? Finished { get; private set; }
    public OperationState State { get; private set; } = OperationState.Running;
    public string? Summary { get; private set; }
    public double? Progress { get; private set; }
    public long Trimmed { get; private set; }
    public int Errors { get; private set; }
    public long Statements { get; private set; }
    public int Version { get; private set; }
    /// Cancels the operation while it runs; cleared when it finishes.
    public Action? Stop { get; set; }

    public static string OneLine(string sql, int max = 200)
    {
        var text = string.Join(' ', sql.Split((char[])['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= max ? text : text[..max] + "…";
    }

    public LogEntry[] Entries() { lock (gate) return [.. entries]; }

    public void Add(LogKind kind, string text) => Append(new LogEntry(DateTime.Now, kind, text));

    public void Statement(string sql, TimeSpan duration, long? rows, long? line = null)
    {
        lock (gate) Statements++;
        Append(new LogEntry(DateTime.Now, LogKind.Statement, OneLine(sql), duration, rows, line));
    }

    public void Error(string message, string? sql = null, long? line = null)
    {
        lock (gate) Errors++;
        string text = sql == null ? message : $"{message} · {OneLine(sql, 120)}";
        Append(new LogEntry(DateTime.Now, LogKind.Error, text, null, null, line));
    }

    public void Report(double? progress, string? summary)
    {
        lock (gate) { Progress = progress; Summary = summary; Version++; }
    }

    public void Finish(OperationState state, string? summary = null)
    {
        lock (gate)
        {
            State = state;
            Finished = DateTime.Now;
            if (summary != null) Summary = summary;
            Progress = null;
            Stop = null;
            Version++;
        }
    }

    private void Append(LogEntry entry)
    {
        lock (gate)
        {
            Version++;
            bool error = entry.Kind == LogKind.Error;
            if (error && keptErrors >= OperationLog.MaxErrors) { Trimmed++; return; }
            entries.Add(entry);
            if (error) keptErrors++; else kept++;
            if (kept <= OperationLog.MaxEntries) return;
            // Drop the oldest non-error entries in one pass (amortised), keeping every stored error.
            int drop = Math.Max(1, OperationLog.MaxEntries / 5), removed = 0;
            entries.RemoveAll(e => e.Kind != LogKind.Error && removed < drop && ++removed > 0);
            kept -= removed;
            Trimmed += removed;
        }
    }
}

/// All operations of this application run (not persisted).
internal sealed class OperationLog
{
    public const int MaxEntries = 5000, MaxErrors = 1000, MaxOperations = 200;
    private readonly object gate = new();
    private readonly List<LogOperation> operations = [];

    public event Action<LogOperation>? Started;
    public int Version { get; private set; }
    public IReadOnlyList<LogOperation> Operations { get { lock (gate) return [.. operations]; } }

    public LogOperation Start(string title, string connection)
    {
        var op = new LogOperation(title, connection);
        lock (gate)
        {
            operations.Add(op);
            while (operations.Count > MaxOperations && operations.FindIndex(o => o.State != OperationState.Running) is var i and >= 0)
                operations.RemoveAt(i);
            Version++;
        }
        Started?.Invoke(op);
        return op;
    }

    public void ClearFinished()
    {
        lock (gate) { operations.RemoveAll(o => o.State != OperationState.Running); Version++; }
    }
}
