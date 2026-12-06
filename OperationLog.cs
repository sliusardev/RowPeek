using System.Text;

namespace RowPeek;

internal enum LogKind { Statement, Info, Warning, Error, Success }
internal enum OperationState { Running, Succeeded, Failed, Cancelled }

internal sealed record LogEntry(DateTime Time, LogKind Kind, string Text, TimeSpan? Duration = null, long? Rows = null, long? Line = null)
{
    /// Order of the entry inside its operation (1, 2, …); 0 for rows the panel makes itself.
    public long Seq { get; init; }
}

/// One logged operation (drop, import, console run …). Thread-safe: imports write from a worker thread,
/// the panel reads snapshots on a timer and compares Version.
internal sealed class LogOperation(string title, string connection)
{
    private readonly object gate = new();
    private readonly List<LogEntry> entries = [];
    private int kept, keptErrors;
    private long seq;

    public string Title { get; } = OneLine(title, 200);
    /// Sequence number of the newest stored entry.
    public long LastSeq { get; private set; }
    /// Grows each time old entries are dropped, so a reader that appends incrementally knows to start over.
    public int Resets { get; private set; }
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

    /// Collapses every whitespace run to one space, trims both ends and cuts the result to at most
    /// <paramref name="max"/> chars (plus "…" when cut). Single forward scan; stops once the cut is certain.
    public static string OneLine(string sql, int max = 200)
    {
        var sb = new StringBuilder(Math.Min(sql.Length, max + 1));
        bool pendingSpace = false;
        foreach (char c in sql)
        {
            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                pendingSpace = false;
                sb.Append(' ');
                if (sb.Length > max) break;
            }
            sb.Append(c);
            if (sb.Length > max) break;
        }
        if (sb.Length <= max) return sb.ToString();

        sb.Length = max;
        // Do not leave a lone high surrogate at the cut.
        if (max > 0 && char.IsHighSurrogate(sb[max - 1])) sb.Length--;
        sb.Append('…');
        return sb.ToString();
    }

    public LogEntry[] Entries() { lock (gate) return [.. entries]; }

    /// Stored entries newer than <paramref name="after"/>, oldest first.
    public LogEntry[] EntriesAfter(long after)
    {
        lock (gate)
        {
            int i = entries.Count;
            while (i > 0 && entries[i - 1].Seq > after) i--;
            return entries.GetRange(i, entries.Count - i).ToArray();
        }
    }

    public void Add(LogKind kind, string text)
    {
        lock (gate) AppendLocked(new LogEntry(DateTime.Now, kind, OneLine(text, 500)));
    }

    public void Statement(string sql, TimeSpan duration, long? rows, long? line = null)
    {
        var entry = new LogEntry(DateTime.Now, LogKind.Statement, OneLine(sql), duration, rows, line);
        lock (gate)
        {
            Statements++;
            AppendLocked(entry);
        }
    }

    public void Error(string message, string? sql = null, long? line = null)
    {
        string text = OneLine(sql == null ? message : $"{message} · {OneLine(sql, 120)}", 500);
        var entry = new LogEntry(DateTime.Now, LogKind.Error, text, null, null, line);
        lock (gate)
        {
            Errors++;
            AppendLocked(entry);
        }
    }

    public void Report(double? progress, string? summary)
    {
        lock (gate)
        {
            if (State != OperationState.Running) return;
            Progress = progress;
            Summary = summary == null ? null : OneLine(summary, 500);
            Version++;
        }
    }

    /// First finish wins: once the operation is no longer Running, later calls are ignored.
    public void Finish(OperationState state, string? summary = null)
    {
        lock (gate)
        {
            if (State != OperationState.Running) return;
            State = state;
            Finished = DateTime.Now;
            if (summary != null) Summary = OneLine(summary, 500);
            Progress = null;
            Stop = null;
            Version++;
        }
    }

    /// Requires <c>gate</c> to be held by the caller.
    private void AppendLocked(LogEntry entry)
    {
        Version++;
        bool error = entry.Kind == LogKind.Error;
        if (error && keptErrors >= OperationLog.MaxErrors) { Trimmed++; return; }
        entry = entry with { Seq = ++seq };
        LastSeq = seq;
        entries.Add(entry);
        if (error) keptErrors++; else kept++;
        if (kept <= OperationLog.MaxEntries) return;
        // Drop the oldest non-error entries in one pass (amortised), keeping every stored error.
        int drop = Math.Max(1, OperationLog.MaxEntries / 5), removed = 0, write = 0;
        for (int read = 0; read < entries.Count; read++)
        {
            var e = entries[read];
            if (removed < drop && e.Kind != LogKind.Error) { removed++; continue; }
            entries[write++] = e;
        }
        entries.RemoveRange(write, entries.Count - write);
        kept -= removed;
        Trimmed += removed;
        Resets++;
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
