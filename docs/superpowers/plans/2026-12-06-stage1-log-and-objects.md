# Етап 1: журнал операцій і керування об'єктами — план реалізації

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Панель «Журнал» унизу робочої області, яка показує кожну SQL-команду операцій і консолі, плюс створення/видалення схем і видалення/очищення таблиць з Провідника для PostgreSQL, MySQL і SQLite.

**Architecture:** Модель журналу (`OperationLog`) без залежності від Avalonia, потокобезпечна, з межею записів; панель (`LogPanel`) опитує версію моделі таймером раз на 100 мс. Генерація SQL для об'єктів — статичний клас `SchemaOps` (тестується без UI). Діалоги (`SchemaDialog`, `DropDialog`) — окремі вікна з internal-полями для тестів. `MainWindow` лише з'єднує це з деревом і вкладками через новий метод `Run`, що обгортає наявний `Work` і веде запис у журналі.

**Tech Stack:** .NET 10, Avalonia 11.3.7, Npgsql 9, MySqlConnector 3, Microsoft.Data.Sqlite, xUnit + Avalonia.Headless.XUnit.

**Spec:** `docs/superpowers/specs/2026-12-06-objects-dumps-connections-design.md`, розділ «Етап 1».

## Global Constraints

- Усе працює для PostgreSQL, MySQL і форків (MariaDB, Percona), SQLite; відмінності рушіїв — тільки в `SchemaOps`.
- Кольори тільки через семантичні ключі `Themes.axaml` (`Res(...)`/`DynamicResource`); жодних `Brush.Parse`, `Color.Parse`, `"#RRGGBB"` (перевіряє `GuardTests`).
- Успіх `Text.Success`, помилка `Text.Error`, попередження `Text.Warning`.
- Кожен рядок інтерфейсу через `Lang.T("…")`, `Lang.Label("…")`, `ButtonIcons.Tool("…")` або `{local:Tr '…'}` і має переклад у `Locales/uk.json` з тими самими плейсхолдерами (перевіряє `GuardTests`).
- Журнал: останні 5 000 записів на операцію плюс до 1 000 помилок; UI оновлюється не частіше ніж раз на 100 мс.
- Захищені схеми: PostgreSQL `pg_catalog`, `information_schema`, `pg_toast`; MySQL `mysql`, `sys`, `information_schema`, `performance_schema`; SQLite `main`, `temp`.
- Тести: `dotnet test tests/RowPeek.Tests`; live-рушії з `ROWPEEK_ENGINES=1`.
- Коміти на `master`, повідомлення закінчується рядком `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## File Structure

| Файл | Відповідальність |
|---|---|
| `OperationLog.cs` (новий) | `LogKind`, `OperationState`, `LogEntry`, `LogOperation`, `OperationLog` — модель журналу |
| `LogPanel.cs` (новий) | Avalonia-контрол панелі журналу |
| `SchemaOps.cs` (новий) | SQL для створення/видалення схем, видалення/очищення таблиць; захищені схеми; оцінка рядків; виконання з журналом |
| `ObjectDialogs.cs` (новий) | `SchemaDialog` (нова схема / під'єднати файл) і `DropDialog` (видалити/очистити) |
| `Profile.cs` | + `Schemas(db, token)` — список схем, зокрема порожніх |
| `UiSettings.cs` | + `LogHeight`, `LogOpen` |
| `Dialogs.cs` | `Shell` і `Action` стають `internal` для `ObjectDialogs` |
| `DataPage.cs` | `Revert()` стає `internal` |
| `DataViews.cs` | `ConsolePage` пише виконання в журнал |
| `MainWindow.axaml` | рядок під документами: роздільник і хост панелі журналу; `TreeView SelectionMode="Multiple"` |
| `MainWindow.cs` | `log`, `Run`, дерево з порожніми схемами, контекстне меню, Delete на таблицях, закриття вкладок |
| `Locales/uk.json` | нові переклади |
| `tests/RowPeek.Tests/OperationLogTests.cs`, `SchemaOpsTests.cs`, `ObjectDialogTests.cs`, `ObjectExplorerTests.cs` (нові) | тести |
| `tests/RowPeek.Tests/EngineTests.cs`, `ConsolePageTests.cs`, `ScreenshotTests.cs` | доповнення |

---

### Task 1: Модель журналу `OperationLog`

**Files:**
- Create: `OperationLog.cs`
- Test: `tests/RowPeek.Tests/OperationLogTests.cs`

**Interfaces:**
- Produces:
  - `enum LogKind { Statement, Info, Warning, Error, Success }`
  - `enum OperationState { Running, Succeeded, Failed, Cancelled }`
  - `record LogEntry(DateTime Time, LogKind Kind, string Text, TimeSpan? Duration = null, long? Rows = null, long? Line = null)`
  - `class LogOperation`: `Title`, `Connection`, `Started`, `State`, `Progress` (double?), `Summary` (string?), `Trimmed` (long), `Errors` (int), `Statements` (long), `Version` (int), `Stop` (Action?), `Entries()` → `LogEntry[]`, `Add(LogKind, string)`, `Statement(string sql, TimeSpan duration, long? rows, long? line = null)`, `Error(string message, string? sql = null, long? line = null)`, `Finish(OperationState state, string? summary = null)`, `static string OneLine(string sql, int max = 200)`
  - `class OperationLog`: `Operations` (`IReadOnlyList<LogOperation>` snapshot), `Start(string title, string connection)` → `LogOperation`, `event Action<LogOperation>? Started`, `Version` (int), `ClearFinished()`, константи `MaxEntries = 5000`, `MaxErrors = 1000`, `MaxOperations = 200`

- [ ] **Step 1: Write the failing tests**

```csharp
// tests/RowPeek.Tests/OperationLogTests.cs
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class OperationLogTests
{
    [Fact]
    public void Start_adds_a_running_operation_and_raises_Started()
    {
        var log = new OperationLog();
        LogOperation? seen = null;
        log.Started += op => seen = op;
        var op = log.Start("Drop table users", "local");
        Assert.Same(op, seen);
        Assert.Equal(OperationState.Running, op.State);
        Assert.Equal([op], log.Operations);
    }

    [Fact]
    public void Statements_are_one_line_and_counted()
    {
        var op = new OperationLog().Start("t", "c");
        op.Statement("DROP TABLE\n  users", TimeSpan.FromMilliseconds(12), 0);
        var entry = Assert.Single(op.Entries());
        Assert.Equal(LogKind.Statement, entry.Kind);
        Assert.Equal("DROP TABLE users", entry.Text);
        Assert.Equal(1, op.Statements);
    }

    [Fact]
    public void OneLine_cuts_long_sql()
    {
        string text = LogOperation.OneLine(new string('x', 500));
        Assert.Equal(201, text.Length);
        Assert.EndsWith("…", text);
    }

    [Fact]
    public void Old_entries_are_trimmed_but_errors_are_kept()
    {
        var op = new OperationLog().Start("import", "c");
        op.Error("first failure");
        for (int i = 0; i < OperationLog.MaxEntries + 1500; i++) op.Statement($"INSERT {i}", TimeSpan.Zero, 1);
        var entries = op.Entries();
        Assert.True(entries.Length <= OperationLog.MaxEntries + 1);
        Assert.Equal("first failure", entries[0].Text);
        Assert.Equal($"INSERT {OperationLog.MaxEntries + 1499}", entries[^1].Text);
        Assert.Equal(OperationLog.MaxEntries + 1500 - (entries.Length - 1), op.Trimmed);
        Assert.Equal(1, op.Errors);
    }

    [Fact]
    public void Errors_beyond_the_limit_are_counted_but_dropped()
    {
        var op = new OperationLog().Start("import", "c");
        for (int i = 0; i < OperationLog.MaxErrors + 10; i++) op.Error($"e{i}");
        Assert.Equal(OperationLog.MaxErrors + 10, op.Errors);
        Assert.Equal(OperationLog.MaxErrors, op.Entries().Length);
        Assert.Equal(10, op.Trimmed);
    }

    [Fact]
    public void Finish_sets_state_summary_and_bumps_version()
    {
        var op = new OperationLog().Start("t", "c");
        int before = op.Version;
        op.Finish(OperationState.Succeeded, "done");
        Assert.Equal(OperationState.Succeeded, op.State);
        Assert.Equal("done", op.Summary);
        Assert.True(op.Version > before);
        Assert.Null(op.Stop);
    }

    [Fact]
    public void ClearFinished_keeps_running_operations_and_cap_holds()
    {
        var log = new OperationLog();
        var done = log.Start("a", "c"); done.Finish(OperationState.Succeeded);
        var running = log.Start("b", "c");
        log.ClearFinished();
        Assert.Equal([running], log.Operations);
        for (int i = 0; i < OperationLog.MaxOperations + 5; i++) log.Start("x", "c").Finish(OperationState.Succeeded);
        Assert.Equal(OperationLog.MaxOperations, log.Operations.Count);
        Assert.Contains(running, log.Operations);
    }

    [Fact]
    public async Task Concurrent_writes_do_not_lose_counts()
    {
        var op = new OperationLog().Start("t", "c");
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 1000; i++) op.Statement("x", TimeSpan.Zero, 1);
        })));
        Assert.Equal(4000, op.Statements);
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/RowPeek.Tests --filter OperationLogTests`
Expected: build error — `OperationLog` does not exist.

- [ ] **Step 3: Implement**

```csharp
// OperationLog.cs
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
```

Note for the trim test: after `MaxEntries + 1` non-error entries the list drops 1 000 at once, so the list stays between 4 001 and 5 000 non-errors plus errors; the test checks `<= MaxEntries + 1` and that `Trimmed` matches the dropped count.

- [ ] **Step 4: Run tests**

Run: `dotnet test tests/RowPeek.Tests --filter OperationLogTests`
Expected: 8 passed.

- [ ] **Step 5: Commit**

```bash
git add OperationLog.cs tests/RowPeek.Tests/OperationLogTests.cs
git commit -m "feat: operation log model with bounded entries"
```

---

### Task 2: `SchemaOps` — SQL, захищені схеми, оцінка рядків, виконання

**Files:**
- Create: `SchemaOps.cs`
- Test: `tests/RowPeek.Tests/SchemaOpsTests.cs`

**Interfaces:**
- Consumes: `Profile.Quote`, `Engine`, `TableName`, `LogOperation.Statement/Error` (Task 1)
- Produces:
  - `static bool IsProtected(Engine engine, string schema)`
  - `static string[] Charsets` = `["utf8mb4", "utf8mb3", "latin1"]`
  - `static string CreateSchema(Profile p, string name, string charset = "utf8mb4")` — not for SQLite (throws `NotSupportedException`)
  - `static string Attach(Profile p, string file, string alias)` — SQLite only
  - `static string DropSchema(Profile p, string schema, bool cascade)`
  - `static string DropTable(Profile p, TableName t, bool cascade)`
  - `static string Truncate(Profile p, TableName t, bool restartIdentity)`
  - `static string Name(Profile p, TableName t)`
  - `record RowInfo(bool Any, long? Estimate)`; `static Task<RowInfo> Rows(DbConnection db, Profile p, TableName t, CancellationToken token)`
  - `static Task Execute(DbConnection db, IReadOnlyList<string> statements, LogOperation op, CancellationToken token)`

- [ ] **Step 1: Write the failing tests**

```csharp
// tests/RowPeek.Tests/SchemaOpsTests.cs
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class SchemaOpsTests
{
    private static Profile P(Engine e) => new(Guid.NewGuid(), "p", e, "h", 1, "u", e == Engine.MySQL ? "" : "db", false);
    private static readonly TableName Users = new("app", "user \"list\"");

    [Theory]
    [InlineData(Engine.PostgreSQL, "pg_catalog", true)]
    [InlineData(Engine.PostgreSQL, "pg_toast", true)]
    [InlineData(Engine.PostgreSQL, "information_schema", true)]
    [InlineData(Engine.PostgreSQL, "public", false)]
    [InlineData(Engine.MySQL, "MySQL", true)]
    [InlineData(Engine.MySQL, "performance_schema", true)]
    [InlineData(Engine.MySQL, "sys", true)]
    [InlineData(Engine.MySQL, "shop", false)]
    [InlineData(Engine.SQLite, "main", true)]
    [InlineData(Engine.SQLite, "temp", true)]
    [InlineData(Engine.SQLite, "aux", false)]
    public void Protected_schemas(Engine engine, string schema, bool expected) =>
        Assert.Equal(expected, SchemaOps.IsProtected(engine, schema));

    [Fact]
    public void Create_schema_sql()
    {
        Assert.Equal("CREATE SCHEMA \"new one\"", SchemaOps.CreateSchema(P(Engine.PostgreSQL), "new one"));
        Assert.Equal("CREATE DATABASE `sh``op` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci", SchemaOps.CreateSchema(P(Engine.MySQL), "sh`op"));
        Assert.Equal("CREATE DATABASE `old` CHARACTER SET latin1", SchemaOps.CreateSchema(P(Engine.MySQL), "old", "latin1"));
        Assert.Throws<NotSupportedException>(() => SchemaOps.CreateSchema(P(Engine.SQLite), "x"));
    }

    [Fact]
    public void Attach_quotes_path_and_alias() =>
        Assert.Equal("ATTACH DATABASE 'C:\\it''s.db' AS \"aux\"", SchemaOps.Attach(P(Engine.SQLite), "C:\\it's.db", "aux"));

    [Fact]
    public void Drop_schema_sql()
    {
        Assert.Equal("DROP SCHEMA \"app\" CASCADE", SchemaOps.DropSchema(P(Engine.PostgreSQL), "app", true));
        Assert.Equal("DROP SCHEMA \"app\"", SchemaOps.DropSchema(P(Engine.PostgreSQL), "app", false));
        Assert.Equal("DROP DATABASE `app`", SchemaOps.DropSchema(P(Engine.MySQL), "app", true));
        Assert.Equal("DETACH DATABASE \"aux\"", SchemaOps.DropSchema(P(Engine.SQLite), "aux", false));
    }

    [Fact]
    public void Table_sql()
    {
        Assert.Equal("DROP TABLE \"app\".\"user \"\"list\"\"\" CASCADE", SchemaOps.DropTable(P(Engine.PostgreSQL), Users, true));
        Assert.Equal("DROP TABLE `app`.`user \"list\"`", SchemaOps.DropTable(P(Engine.MySQL), Users, true));
        Assert.Equal("TRUNCATE \"app\".\"user \"\"list\"\"\" RESTART IDENTITY", SchemaOps.Truncate(P(Engine.PostgreSQL), Users, true));
        Assert.Equal("TRUNCATE TABLE `app`.`user \"list\"`", SchemaOps.Truncate(P(Engine.MySQL), Users, true));
        Assert.Equal("DELETE FROM \"app\".\"user \"\"list\"\"\"", SchemaOps.Truncate(P(Engine.SQLite), Users, false));
    }

    [Fact]
    public async Task Rows_and_execute_on_sqlite()
    {
        using var f = new Sqlite();
        var stock = new TableName("main", "stock");
        Assert.Equal(new SchemaOps.RowInfo(true, 3), await SchemaOps.Rows(f.Db, f.Profile, stock, default));
        var op = new OperationLog().Start("truncate", "fixture");
        await SchemaOps.Execute(f.Db, [SchemaOps.Truncate(f.Profile, stock, false)], op, default);
        Assert.Equal(new SchemaOps.RowInfo(false, 0), await SchemaOps.Rows(f.Db, f.Profile, stock, default));
        var entry = Assert.Single(op.Entries());
        Assert.Equal(LogKind.Statement, entry.Kind);
        Assert.Equal(3, entry.Rows);
    }

    [Fact]
    public async Task Execute_logs_the_failing_statement_and_stops()
    {
        using var f = new Sqlite();
        var op = new OperationLog().Start("drop", "fixture");
        await Assert.ThrowsAnyAsync<Exception>(() => SchemaOps.Execute(f.Db,
            ["DROP TABLE \"main\".\"missing\"", "DROP TABLE \"main\".\"audit\""], op, default));
        Assert.Equal(1, op.Errors);
        Assert.Equal("1", f.Scalar("SELECT count(*) FROM sqlite_schema WHERE name='audit'"));
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/RowPeek.Tests --filter SchemaOpsTests`
Expected: build error — `SchemaOps` does not exist.

- [ ] **Step 3: Implement**

```csharp
// SchemaOps.cs
using System.Data.Common;
using System.Diagnostics;

namespace RowPeek;

/// Engine-specific SQL for creating and dropping schemas and dropping or emptying tables.
internal static class SchemaOps
{
    public static readonly string[] Charsets = ["utf8mb4", "utf8mb3", "latin1"];

    private static readonly Dictionary<Engine, string[]> Protected = new()
    {
        [Engine.PostgreSQL] = ["pg_catalog", "information_schema", "pg_toast"],
        [Engine.MySQL] = ["mysql", "sys", "information_schema", "performance_schema"],
        [Engine.SQLite] = ["main", "temp"]
    };

    public static bool IsProtected(Engine engine, string schema) =>
        Protected[engine].Contains(schema, StringComparer.OrdinalIgnoreCase);

    public static string Name(Profile p, TableName t) => $"{p.Quote(t.Schema)}.{p.Quote(t.Table)}";

    public static string CreateSchema(Profile p, string name, string charset = "utf8mb4") => p.Engine switch
    {
        Engine.PostgreSQL => $"CREATE SCHEMA {p.Quote(name)}",
        Engine.MySQL => $"CREATE DATABASE {p.Quote(name)} CHARACTER SET {Charset(charset)}"
                        + (charset == "utf8mb4" ? " COLLATE utf8mb4_unicode_ci" : ""),
        _ => throw new NotSupportedException("SQLite has no CREATE SCHEMA; attach a database file instead.")
    };

    private static string Charset(string charset) =>
        Charsets.Contains(charset) ? charset : throw new ArgumentException("Unknown character set", nameof(charset));

    public static string Attach(Profile p, string file, string alias) =>
        $"ATTACH DATABASE '{file.Replace("'", "''")}' AS {p.Quote(alias)}";

    public static string DropSchema(Profile p, string schema, bool cascade) => p.Engine switch
    {
        Engine.PostgreSQL => $"DROP SCHEMA {p.Quote(schema)}" + (cascade ? " CASCADE" : ""),
        Engine.MySQL => $"DROP DATABASE {p.Quote(schema)}",
        _ => $"DETACH DATABASE {p.Quote(schema)}"
    };

    public static string DropTable(Profile p, TableName t, bool cascade) =>
        $"DROP TABLE {Name(p, t)}" + (cascade && p.Engine == Engine.PostgreSQL ? " CASCADE" : "");

    public static string Truncate(Profile p, TableName t, bool restartIdentity) => p.Engine switch
    {
        Engine.PostgreSQL => $"TRUNCATE {Name(p, t)}" + (restartIdentity ? " RESTART IDENTITY" : ""),
        Engine.MySQL => $"TRUNCATE TABLE {Name(p, t)}",
        _ => $"DELETE FROM {Name(p, t)}"
    };

    /// Any: exact (one-row probe). Estimate: cheap statistics on servers, exact count on SQLite; null when unknown.
    public sealed record RowInfo(bool Any, long? Estimate);

    public static async Task<RowInfo> Rows(DbConnection db, Profile p, TableName t, CancellationToken token)
    {
        using var probe = db.CreateCommand();
        probe.CommandText = $"SELECT 1 FROM {Name(p, t)} LIMIT 1";
        bool any = await probe.ExecuteScalarAsync(token) != null;
        using var count = db.CreateCommand();
        count.CommandText = p.Engine switch
        {
            Engine.SQLite => $"SELECT count(*) FROM {Name(p, t)}",
            Engine.MySQL => "SELECT TABLE_ROWS FROM information_schema.TABLES WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t",
            _ => "SELECT c.reltuples::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @t"
        };
        if (p.Engine != Engine.SQLite)
        {
            count.Parameters.Add(TableSql.Parameter(count, "@s", t.Schema));
            count.Parameters.Add(TableSql.Parameter(count, "@t", t.Table));
        }
        long? estimate = await count.ExecuteScalarAsync(token) switch
        {
            null or DBNull => null,
            var v => Convert.ToInt64(v) is var n && n >= 0 ? n : null
        };
        if (!any) estimate = 0;
        return new RowInfo(any, estimate);
    }

    /// Runs statements in order and logs each; the first failure is logged and rethrown.
    public static async Task Execute(DbConnection db, IReadOnlyList<string> statements, LogOperation op, CancellationToken token)
    {
        foreach (var sql in statements)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            var clock = Stopwatch.StartNew();
            try
            {
                int rows = await cmd.ExecuteNonQueryAsync(token);
                op.Statement(sql, clock.Elapsed, rows >= 0 ? rows : null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                op.Error(ex.Message, sql);
                throw;
            }
        }
    }
}
```

Check `TableSql.Parameter` signature before use: `grep -n "static .*Parameter(" TableSql.cs`. If it is `Parameter(DbCommand cmd, string name, object? value)` returning `DbParameter`, the code above is correct; if it adds the parameter itself, drop the outer `Parameters.Add`.

- [ ] **Step 4: Run tests**

Run: `dotnet test tests/RowPeek.Tests --filter SchemaOpsTests`
Expected: all pass (11 theory rows + 6 facts).

- [ ] **Step 5: Commit**

```bash
git add SchemaOps.cs tests/RowPeek.Tests/SchemaOpsTests.cs
git commit -m "feat: SchemaOps - engine SQL for schemas and tables"
```

---

### Task 3: Порожні схеми в Провіднику (`Profile.Schemas`)

Без цього щойно створена порожня схема не з'являється в дереві (дерево зараз будується лише з таблиць).

**Files:**
- Modify: `Profile.cs` (новий метод після `Tables`)
- Modify: `MainWindow.cs` — `FillTree`, `Connect`, `RefreshTree`
- Test: `tests/RowPeek.Tests/ProfileTests.cs`, `tests/RowPeek.Tests/MainWindowTests.cs`

**Interfaces:**
- Produces: `Task<List<string>> Profile.Schemas(DbConnection db, CancellationToken token)` — user schemas in display order, no protected ones except SQLite `main`; `MainWindow.FillTree(Session s, List<string> schemas, List<TableName> tables)`; `internal Task<(List<string>, List<TableName>)> MainWindow.Catalog(Session s, CancellationToken token)`

- [ ] **Step 1: Write the failing tests**

Add to `ProfileTests.cs`:

```csharp
[Fact]
public async Task Sqlite_schemas_include_attached_and_empty_ones()
{
    using var f = new Sqlite();
    f.Exec("ATTACH DATABASE ':memory:' AS empty");
    Assert.Equal(["main", "aux", "empty"], await f.Profile.Schemas(f.Db, default));
}
```

Add to `MainWindowTests.cs`:

```csharp
[AvaloniaFact]
public async Task Empty_attached_schema_is_shown_with_zero_tables()
{
    var (window, s) = await Connected();
    using (var cmd = s.Database!.CreateCommand())
    {
        cmd.CommandText = "ATTACH DATABASE ':memory:' AS spare";
        cmd.ExecuteNonQuery();
    }
    await window.RefreshTree(s);
    var names = s.Node.Items.OfType<TreeViewItem>().Select(i => ((MainWindow.SchemaNode)i.Tag!).Schema).ToList();
    Assert.Equal(["main", "spare"], names);
    window.Close();
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/RowPeek.Tests --filter "Sqlite_schemas_include|Empty_attached_schema"`
Expected: build error — `Schemas` not defined.

- [ ] **Step 3: Implement `Profile.Schemas`**

```csharp
public async Task<List<string>> Schemas(DbConnection db, CancellationToken token)
{
    using var cmd = db.CreateCommand();
    cmd.CommandText = Engine switch
    {
        Engine.SQLite => "SELECT name FROM pragma_database_list WHERE name <> 'temp' ORDER BY seq",
        Engine.MySQL => "SELECT schema_name FROM information_schema.schemata ORDER BY schema_name",
        _ => "SELECT nspname FROM pg_namespace WHERE nspname NOT LIKE 'pg\\_%' AND nspname <> 'information_schema' ORDER BY nspname"
    };
    var result = new List<string>();
    using var reader = await cmd.ExecuteReaderAsync(token);
    while (await reader.ReadAsync(token))
    {
        string name = reader.GetString(0);
        if (Engine == Engine.MySQL && (SchemaOps.IsProtected(Engine, name)
            || Database.Length > 0 && !name.Equals(Database, StringComparison.OrdinalIgnoreCase))) continue;
        result.Add(name);
    }
    return result;
}
```

- [ ] **Step 4: Update `MainWindow`**

Add a catalog helper and change `FillTree` to take the schema list; schemas with no tables are listed with count `0`:

```csharp
internal async Task<(List<string> Schemas, List<TableName> Tables)> Catalog(Session s, CancellationToken token)
{
    var db = s.Database!;
    var tables = await s.Profile.Tables(db, token);
    var schemas = await s.Profile.Schemas(db, token);
    // MySQL schema names from the table list may differ in case from schemata on case-insensitive servers.
    foreach (var t in tables)
        if (!schemas.Contains(t.Schema, StringComparer.OrdinalIgnoreCase)) schemas.Add(t.Schema);
    return (schemas, tables);
}

private void FillTree(Session s, List<string> schemas, List<TableName> tables)
{
    var expanded = s.Node.Items.OfType<TreeViewItem>().Where(i => i.IsExpanded && i.Tag is SchemaNode)
        .Select(i => ((SchemaNode)i.Tag!).Schema).ToHashSet();
    s.Node.Items.Clear();
    foreach (var name in schemas)
    {
        var group = tables.Where(t => t.Schema.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        var schema = new TreeViewItem
        {
            Tag = new SchemaNode(s, group.FirstOrDefault()?.Schema ?? name),
            Header = NodeHeader(ButtonIcons.Schema, "Icon.Schema", name, group.Count.ToString()),
            IsExpanded = expanded.Contains(name)
        };
        foreach (var table in group)
            schema.Items.Add(new TreeViewItem { Tag = new TableNode(s, table), Header = NodeHeader(ButtonIcons.Table, "Icon.Table", table.Table) });
        s.Node.Items.Add(schema);
    }
    if (s.Node.Items.Count == 1 && s.Node.Items[0] is TreeViewItem only) only.IsExpanded = true;
    if (schemas.Count == 0)
        s.Node.Items.Add(new TreeViewItem { IsEnabled = false, Header = new TextBlock { Text = Lang.T("This database has no tables."), Classes = { "muted" } } });
    s.Node.IsExpanded = true;
}
```

In `Connect`, replace `var tables = await p.Tables(db, token); s.Database = db; FillTree(s, tables);` with:

```csharp
s.Database = db;
try { var (schemas, tables) = await Catalog(s, token); FillTree(s, schemas, tables); }
catch { s.Database = null; throw; }
```

(the existing outer `catch { db.Dispose(); throw; }` still disposes). Replace `RefreshTree` body:

```csharp
internal Task RefreshTree(Session s) => s.Database == null ? Task.CompletedTask
    : Work(s, async token => { var (schemas, tables) = await Catalog(s, token); FillTree(s, schemas, tables); });
```

- [ ] **Step 5: Run all tests**

Run: `dotnet test tests/RowPeek.Tests`
Expected: all pass (existing explorer tests still see `main` with `posts`, `users`).

- [ ] **Step 6: Commit**

```bash
git add Profile.cs MainWindow.cs tests/RowPeek.Tests/ProfileTests.cs tests/RowPeek.Tests/MainWindowTests.cs
git commit -m "feat: explorer lists empty schemas"
```

---

### Task 4: Панель журналу та `MainWindow.Run`

**Files:**
- Create: `LogPanel.cs`
- Modify: `UiSettings.cs`, `MainWindow.axaml` (workspace column 2), `MainWindow.cs`, `Locales/uk.json`
- Test: `tests/RowPeek.Tests/LogPanelTests.cs`

**Interfaces:**
- Consumes: `OperationLog`, `LogOperation`, `LogEntry`, `LogKind`, `OperationState` (Task 1)
- Produces:
  - `UiSettings.LogHeight` (double, default 220, clamp 80–2000), `UiSettings.LogOpen` (bool), `UiSettings.SaveLog(bool open, double height)`
  - `LogPanel(OperationLog log)` : `DockPanel`; internal: `operations` (ListBox), `entries` (ListBox), `toggle` (Button), `clear` (Button), `stop` (Button), `bool IsOpen`, `event Action<bool>? OpenChanged`, `void Open(LogOperation? select = null)`, `void Refresh()` (the timer callback; tests call it directly)
  - `MainWindow.log` (`internal readonly OperationLog`), `MainWindow.logPanel` (`internal LogPanel`)
  - `internal Task MainWindow.Run(Session s, string title, Func<LogOperation, CancellationToken, Task> action)`

- [ ] **Step 1: Write the failing tests**

```csharp
// tests/RowPeek.Tests/LogPanelTests.cs
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class LogPanelTests
{
    [AvaloniaFact]
    public void Starting_an_operation_opens_and_selects_it()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        using var ui = new Ui();
        ui.Window.Content = panel;
        if (panel.IsOpen) panel.toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.False(panel.IsOpen);
        var op = log.Start("Drop table users", "local");
        op.Statement("DROP TABLE users", TimeSpan.FromMilliseconds(3), 0);
        Dispatcher.UIThread.RunJobs();
        panel.Refresh();
        Assert.True(panel.IsOpen);
        Assert.Same(op, panel.operations.SelectedItem);
        Assert.Single(panel.entries.ItemsSource!.Cast<object>());
    }

    [AvaloniaFact]
    public void Trimmed_entries_show_a_marker_row()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        var op = log.Start("import", "c");
        for (int i = 0; i < OperationLog.MaxEntries + 10; i++) op.Statement("x", TimeSpan.Zero, 1);
        panel.Refresh();
        var first = Assert.IsType<LogEntry>(panel.entries.ItemsSource!.Cast<object>().First());
        Assert.Equal(LogKind.Info, first.Kind);
        Assert.Contains(op.Trimmed.ToString("N0"), first.Text);
    }

    [AvaloniaFact]
    public void Stop_is_enabled_only_for_a_running_operation_and_calls_it()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        bool stopped = false;
        var op = log.Start("import", "c");
        op.Stop = () => stopped = true;
        panel.Refresh();
        Assert.True(panel.stop.IsEnabled);
        panel.stop.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(stopped);
        op.Finish(OperationState.Cancelled);
        panel.Refresh();
        Assert.False(panel.stop.IsEnabled);
    }

    [AvaloniaFact]
    public async Task Run_logs_success_and_failure_in_the_main_window()
    {
        var window = new MainWindow();
        window.Show();
        var s = window.AddSession(MainWindowTests.FileDatabase());
        await window.Connect(s);
        await window.Run(s, "ok", (op, _) => { op.Add(LogKind.Info, "hello"); return Task.CompletedTask; });
        await window.Run(s, "bad", (_, _) => throw new InvalidOperationException("boom"));
        var ops = window.log.Operations;
        Assert.Equal(OperationState.Succeeded, ops[^2].State);
        Assert.Equal(OperationState.Failed, ops[^1].State);
        Assert.Contains(ops[^1].Entries(), e => e.Kind == LogKind.Error && e.Text.Contains("boom"));
        Assert.True(window.logPanel.IsOpen);
        window.Close();
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/RowPeek.Tests --filter LogPanelTests`
Expected: build error — `LogPanel` does not exist.

- [ ] **Step 3: `UiSettings`**

Add after `Theme`:

```csharp
public static double LogHeight { get; private set; } =
    double.TryParse(Read("log-height.txt", ["220"], any: true), System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out var h) ? Math.Clamp(h, 80, 2000) : 220;
public static bool LogOpen { get; private set; } = Read("log-open.txt", ["true", "false"]) == "true";

public static void SaveLog(bool open, double height)
{
    LogOpen = Write("log-open.txt", open ? "true" : "false") == "true";
    LogHeight = Math.Clamp(height, 80, 2000);
    Write("log-height.txt", LogHeight.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
```

and extend `Read` with an `any` flag (return any non-empty stored value):

```csharp
private static string Read(string file, string[] allowed, bool any = false)
{
    try
    {
        string path = Path.Combine(SettingsDirectory, file);
        string value = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        return allowed.Contains(value) || any && value.Length > 0 ? value : allowed[0];
    }
    catch (IOException) { return allowed[0]; }
    catch (UnauthorizedAccessException) { return allowed[0]; }
}
```

(`SaveLog` does not raise `Changed`: nothing else depends on it.)

- [ ] **Step 4: `LogPanel`**

```csharp
// LogPanel.cs
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace RowPeek;

/// Bottom "Log" tool window: operations on the left, the selected operation's statements on the right.
internal sealed class LogPanel : DockPanel
{
    private readonly OperationLog log;
    internal readonly ListBox operations = new() { Width = 260 };
    internal readonly ListBox entries = new();
    internal readonly Button toggle = ButtonIcons.Tool("Show or hide the log", ButtonIcons.SortAscending);
    internal readonly Button clear = ButtonIcons.Tool("Clear finished operations", ButtonIcons.Delete);
    internal readonly Button stop = ButtonIcons.Tool("Stop the operation", ButtonIcons.Stop);
    private readonly TextBlock headline = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(10, 0),
        TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Grid body = new() { ColumnDefinitions = new ColumnDefinitions("Auto,1,*") };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private int seenLog = -1, seenOp = -1;
    private LogOperation? shownOp;

    public bool IsOpen => body.IsVisible;
    public event Action<bool>? OpenChanged;

    public LogPanel(OperationLog log)
    {
        this.log = log;
        var title = new TextBlock { Classes = { "paneTitle" }, VerticalAlignment = VerticalAlignment.Center };
        title.Bind(TextBlock.TextProperty, Lang.Label("Log"));
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Children = { stop, clear, toggle } };
        DockPanel.SetDock(tools, Dock.Right);
        var header = new Border { Height = 28, Padding = new Thickness(12, 0, 6, 0), BorderThickness = new Thickness(0, 1, 0, 1),
            Child = new DockPanel { Children = { tools, new StackPanel { Orientation = Orientation.Horizontal, Children = { title, headline } } } } }
            .Res(Border.BackgroundProperty, "Bg.Panel").Res(Border.BorderBrushProperty, "Border.Divider");
        DockPanel.SetDock(header, Dock.Top);
        Children.Add(header);

        operations.ItemTemplate = new FuncDataTemplate<LogOperation>((op, _) => OperationRow(op));
        entries.ItemTemplate = new FuncDataTemplate<LogEntry>((e, _) => EntryRow(e));
        foreach (var list in new[] { operations, entries }) list.Res(ListBox.BackgroundProperty, "Bg.Editor");
        body.Children.Add(operations);
        var split = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Width = 1 };
        split.Res(GridSplitter.BackgroundProperty, "Border.Divider");
        Grid.SetColumn(split, 1); body.Children.Add(split);
        Grid.SetColumn(entries, 2); body.Children.Add(entries);
        Children.Add(body);
        body.IsVisible = UiSettings.LogOpen;

        toggle.Click += (_, _) => SetOpen(!IsOpen);
        clear.Click += (_, _) => { log.ClearFinished(); Refresh(); };
        stop.Click += (_, _) => (operations.SelectedItem as LogOperation)?.Stop?.Invoke();
        operations.SelectionChanged += (_, _) => { seenOp = -1; Refresh(); };
        log.Started += op => Dispatcher.UIThread.Post(() => Open(op));
        timer.Tick += (_, _) => Refresh();
        AttachedToVisualTree += (_, _) => timer.Start();
        DetachedFromVisualTree += (_, _) => timer.Stop();
        Refresh();
    }

    public void Open(LogOperation? select)
    {
        SetOpen(true);
        Refresh();
        if (select != null) operations.SelectedItem = select;
        Refresh();
    }

    private void SetOpen(bool open)
    {
        if (open == IsOpen) return;
        body.IsVisible = open;
        OpenChanged?.Invoke(open);
    }

    /// Rebuilds lists only when the model's version changed.
    public void Refresh()
    {
        // Rebuild the operation list when operations are added/removed or any of them changes state (icon colour).
        int stamp = HashCode.Combine(log.Version, log.Operations.Sum(o => (int)o.State));
        if (seenLog != stamp)
        {
            seenLog = stamp;
            var selected = operations.SelectedItem;
            var list = log.Operations.Reverse().ToList();
            operations.ItemsSource = list;
            operations.SelectedItem = selected is LogOperation s && list.Contains(s) ? s : list.FirstOrDefault();
        }
        var op = operations.SelectedItem as LogOperation;
        if (op != shownOp || op != null && op.Version != seenOp)
        {
            shownOp = op;
            seenOp = op?.Version ?? -1;
            var rows = new List<LogEntry>();
            if (op is { Trimmed: > 0 })
                rows.Add(new LogEntry(op.Started, LogKind.Info, Lang.T("… {0:N0} earlier entries are not shown", op.Trimmed)));
            if (op != null) rows.AddRange(op.Entries());
            entries.ItemsSource = rows;
            if (rows.Count > 0 && op?.State == OperationState.Running) entries.ScrollIntoView(rows[^1]);
        }
        stop.IsEnabled = op is { State: OperationState.Running, Stop: not null };
        clear.IsEnabled = log.Operations.Any(o => o.State != OperationState.Running);
        headline.Text = op == null ? "" : $"{op.Title} · {op.Summary ?? StateText(op.State)}";
        headline.Res(TextBlock.ForegroundProperty, Tone(op?.State));
    }

    private static string StateText(OperationState state) => state switch
    {
        OperationState.Running => Lang.T("Running…"),
        OperationState.Succeeded => Lang.T("Done"),
        OperationState.Failed => Lang.T("Failed"),
        _ => Lang.T("Cancelled")
    };

    private static string Tone(OperationState? state) => state switch
    {
        OperationState.Succeeded => "Text.Success",
        OperationState.Failed => "Text.Error",
        OperationState.Cancelled => "Text.Warning",
        _ => "Text.Secondary"
    };

    private static Control OperationRow(LogOperation op)
    {
        string glyph = op.State switch
        {
            OperationState.Running => "●", OperationState.Succeeded => "✓", OperationState.Failed => "✕", _ => "■"
        };
        var mark = new TextBlock { Text = glyph, Width = 14, VerticalAlignment = VerticalAlignment.Center }
            .Res(TextBlock.ForegroundProperty, Tone(op.State));
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines!.Add(new Run(op.Title));
        text.Inlines.Add(new Run($"  {op.Started:HH:mm:ss} · {op.Connection}") { FontSize = 11 }.Res(TextElement.ForegroundProperty, "Text.Muted"));
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { mark, text } };
    }

    private static Control EntryRow(LogEntry e)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        var time = new TextBlock { Text = e.Time.ToString("HH:mm:ss.fff"), FontFamily = DataPage.Mono, FontSize = 12 }
            .Res(TextBlock.ForegroundProperty, "Text.Muted");
        var text = new TextBlock { Text = (e.Line is { } line ? Lang.T("line {0}: ", line) : "") + e.Text, FontFamily = DataPage.Mono, FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis };
        text.Res(TextBlock.ForegroundProperty, e.Kind switch
        {
            LogKind.Error => "Text.Error", LogKind.Warning => "Text.Warning", LogKind.Success => "Text.Success",
            LogKind.Info => "Text.Secondary", _ => "Text.Primary"
        });
        ToolTip.SetTip(text, e.Text);
        var parts = new List<string>();
        if (e.Rows is { } rows) parts.Add(Lang.T("{0:N0} rows", rows));
        if (e.Duration is { } d) parts.Add(d.TotalSeconds >= 1 ? $"{d.TotalSeconds:0.0} s" : $"{d.TotalMilliseconds:0} ms");
        var meta = new TextBlock { Text = string.Join(" · ", parts), FontSize = 12 }.Res(TextBlock.ForegroundProperty, "Text.Muted");
        grid.Children.Add(time);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Grid.SetColumn(meta, 2); grid.Children.Add(meta);
        return grid;
    }
}
```

`Starting_an_operation_opens_and_selects_it` relies on `Started` posting `Open` to the dispatcher, hence `Dispatcher.UIThread.RunJobs()` before `Refresh()`.

- [ ] **Step 5: Layout in `MainWindow.axaml`**

Replace the `<Grid Grid.Column="2">…</Grid>` block of the workspace with:

```xml
   <Grid Grid.Column="2" Name="documentArea" RowDefinitions="*,Auto,Auto">
    <ContentControl Name="documents" HorizontalContentAlignment="Stretch" VerticalContentAlignment="Stretch"/>
    <StackPanel Name="hintPanel" HorizontalAlignment="Center" VerticalAlignment="Center" Spacing="6" IsHitTestVisible="False">
     <TextBlock Name="hint" Text="{local:Tr 'Create or open a connection.'}" Classes="caption" HorizontalAlignment="Center"/>
     <TextBlock Classes="muted" FontSize="12" HorizontalAlignment="Center" Text="{local:Tr 'Double-click a table to open it · Ctrl+Enter runs SQL'}"/>
    </StackPanel>
    <GridSplitter Grid.Row="1" Name="logSplitter" ResizeDirection="Rows" ResizeBehavior="PreviousAndNext" Height="1" Background="{DynamicResource Border.Divider}"/>
    <ContentControl Grid.Row="2" Name="logHost" HorizontalContentAlignment="Stretch" VerticalContentAlignment="Stretch"/>
   </Grid>
```

and set `SelectionMode="Multiple"` on `<TreeView Name="tree" …/>` (used in Task 7; harmless now).

- [ ] **Step 6: Wire it in `MainWindow.cs`**

Fields next to `tabs`:

```csharp
internal readonly OperationLog log = new();
internal readonly LogPanel logPanel;
```

In the constructor, after `documents.Content = tabs;`:

```csharp
logPanel = new LogPanel(log);
logHost.Content = logPanel;
void LayoutLog()
{
    var row = documentArea.RowDefinitions[2];
    row.Height = logPanel.IsOpen ? new GridLength(UiSettings.LogHeight) : GridLength.Auto;
    logSplitter.IsVisible = logPanel.IsOpen;
}
logPanel.OpenChanged += open => { UiSettings.SaveLog(open, UiSettings.LogHeight); LayoutLog(); };
logSplitter.DragCompleted += (_, _) => UiSettings.SaveLog(true, documentArea.RowDefinitions[2].ActualHeight);
LayoutLog();
```

`Run` (below `Work`):

```csharp
/// Work plus a log entry: the operation's statements, its result and a Stop action appear in the Log panel.
internal Task Run(Session s, string title, Func<LogOperation, CancellationToken, Task> action) => Work(s, async token =>
{
    var op = log.Start(title, s.Profile.Name);
    op.Stop = () => s.Operation?.Cancel();
    try
    {
        await action(op, token);
        op.Finish(OperationState.Succeeded, op.Summary ?? Lang.T("Done"));
    }
    catch (Exception ex)
    {
        bool cancelled = token.IsCancellationRequested || ex is OperationCanceledException;
        if (cancelled) op.Add(LogKind.Warning, Lang.T("Cancelled"));
        else if (op.Errors == 0) op.Error(ex.Message);
        op.Finish(cancelled ? OperationState.Cancelled : OperationState.Failed, cancelled ? Lang.T("Cancelled") : ex.Message);
        throw;
    }
});
```

- [ ] **Step 7: Translations** — add to `Locales/uk.json`:

```json
  "Log": "Журнал",
  "Show or hide the log": "Показати або сховати журнал",
  "Clear finished operations": "Очистити завершені операції",
  "Stop the operation": "Зупинити операцію",
  "Done": "Готово",
  "Failed": "Помилка",
  "… {0:N0} earlier entries are not shown": "… {0:N0} попередніх записів не показано",
  "line {0}: ": "рядок {0}: ",
  "{0:N0} rows": "{0:N0} рядків",
```

(`Running…` and `Cancelled` already exist — verify with `grep -n "\"Running…\"\|\"Cancelled\"" Locales/uk.json`; add if missing.)

- [ ] **Step 8: Run all tests**

Run: `dotnet test tests/RowPeek.Tests`
Expected: all pass, including `GuardTests` (no hardcoded colours, translations complete).

- [ ] **Step 9: Commit**

```bash
git add LogPanel.cs UiSettings.cs MainWindow.axaml MainWindow.cs Locales/uk.json tests/RowPeek.Tests/LogPanelTests.cs
git commit -m "feat: log panel with per-operation statements"
```

---

### Task 5: Консоль пише в журнал

У цьому етапі консоль виконує текст однією командою (як і зараз) і пише один запис: SQL, тривалість, рядки. Розбиття на окремі команди з'явиться в етапі 2 разом із `SqlScriptReader`.

**Files:**
- Modify: `DataViews.cs` (`ConsolePage` constructor and `Execute`)
- Modify: `MainWindow.cs` (`NewConsole`)
- Test: `tests/RowPeek.Tests/ConsolePageTests.cs`

**Interfaces:**
- Consumes: `OperationLog.Start`, `LogOperation.Statement/Error/Finish` (Task 1)
- Produces: `ConsolePage(Profile profile, DbConnection db, TableName? table, Func<Func<CancellationToken, Task>, Task> work, OperationLog? log = null)`

- [ ] **Step 1: Write the failing tests** (append to `ConsolePageTests`; reuse the file's existing helper that creates a page and clicks the `run` button — if there is none, use this one):

```csharp
private static async Task<(Ui Ui, OperationLog Log)> RunConsole(Sqlite f, string sql)
{
    var ui = new Ui();
    var log = new OperationLog();
    var page = new ConsolePage(f.Profile, f.Db, null, ui.Work, log);
    ui.Window.Content = page;
    await ui.Idle();
    page.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().Single().Text = sql;
    await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
    return (ui, log);
}

[AvaloniaFact]
public async Task Console_run_is_logged_with_rows()
{
    using var f = new Sqlite();
    var (ui, log) = await RunConsole(f, "UPDATE stock SET title = title");
    using var _ = ui;
    var op = Assert.Single(log.Operations);
    Assert.Equal(OperationState.Succeeded, op.State);
    var entry = Assert.Single(op.Entries());
    Assert.Equal("UPDATE stock SET title = title", entry.Text);
    Assert.Equal(3, entry.Rows);
}

[AvaloniaFact]
public async Task Console_error_is_logged_red()
{
    using var f = new Sqlite();
    var (ui, log) = await RunConsole(f, "SELECT * FROM nope");
    using var _ = ui;
    var op = Assert.Single(log.Operations);
    Assert.Equal(OperationState.Failed, op.State);
    Assert.Contains(op.Entries(), e => e.Kind == LogKind.Error && e.Text.Contains("nope"));
    Assert.NotNull(ui.Failure);
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/RowPeek.Tests --filter "Console_run_is_logged|Console_error_is_logged"`
Expected: build error — constructor has no `log` parameter.

- [ ] **Step 3: Implement** — add the parameter and wrap `Execute`:

```csharp
// signature
public ConsolePage(Profile profile, DbConnection db, TableName? activeTable, Func<Func<CancellationToken, Task>, Task> work, OperationLog? log = null)
```

```csharp
Task Execute() => work(async token =>
{
    string sql = string.IsNullOrEmpty(editor.SelectedText) ? editor.Text : editor.SelectedText;
    var op = log?.Start(Lang.T("SQL console"), profile.Name);
    var clock = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var reader = await cmd.ExecuteReaderAsync(token);
        (int Count, bool More)? shown = null;
        int sets = 0;
        do
        {
            if (reader.FieldCount > 0) { shown = await results.Display(reader, token); sets++; }
        } while (await reader.NextResultAsync(token));
        if (shown == null) results.Clear();
        int changed = Math.Max(0, reader.RecordsAffected);
        op?.Statement(sql, clock.Elapsed, shown?.Count ?? changed);
        op?.Finish(OperationState.Succeeded, shown == null ? Lang.T("Affected rows: {0}", changed) : Lang.T("Rows shown: {0}", shown.Value.Count));
        message.Bind(TextBlock.TextProperty, Lang.Live(() =>
        {
            if (shown is not { } r) return Lang.T("Affected rows: {0}", changed);
            string text = Lang.T("Rows shown: {0}", r.Count) + (r.More ? Lang.T(" · limit 100") : "");
            if (sets > 1) text += Lang.T(" · last of {0} result sets", sets);
            if (changed > 0) text += " · " + Lang.T("Affected rows: {0}", changed);
            return text;
        }));
    }
    catch (Exception ex)
    {
        bool cancelled = token.IsCancellationRequested || ex is OperationCanceledException;
        if (!cancelled) op?.Error(ex.Message, sql);
        op?.Finish(cancelled ? OperationState.Cancelled : OperationState.Failed, cancelled ? Lang.T("Cancelled") : ex.Message);
        throw;
    }
});
```

Store `log` in a field if the constructor body is not where `Execute` is declared (it is — `Execute` is a local function in the constructor, so the parameter is captured directly).

In `MainWindow.NewConsole` pass the log: `new ConsolePage(s.Profile, db, table, job => Work(s, job), log)`.

Translation: `"SQL console": "SQL-консоль",` in `Locales/uk.json` (check it is not already present).

- [ ] **Step 4: Run all tests**

Run: `dotnet test tests/RowPeek.Tests`
Expected: all pass.

- [ ] **Step 5: Commit**

```bash
git add DataViews.cs MainWindow.cs Locales/uk.json tests/RowPeek.Tests/ConsolePageTests.cs
git commit -m "feat: SQL console runs appear in the log"
```

---

### Task 6: Діалоги `SchemaDialog` і `DropDialog`

**Files:**
- Modify: `Dialogs.cs` (`Shell`, `Action` → `internal`)
- Create: `ObjectDialogs.cs`
- Modify: `Locales/uk.json`
- Test: `tests/RowPeek.Tests/ObjectDialogTests.cs`

**Interfaces:**
- Consumes: `SchemaOps.CreateSchema/Attach/DropSchema/DropTable/Truncate/Charsets/RowInfo` (Task 2), `Dialogs.Shell/Action`
- Produces:
  - `sealed class SchemaDialog` with `static SchemaDialog Create(Profile p)`; internal `Window Window`, `TextBox name`, `ComboBox charset` (MySQL only, else null), `TextBox file` + `Button browse` (SQLite only, else null), `TextBlock preview`, `Button ok`; `string? Sql` (null while invalid); `Task<string?> Show(Window owner)` returns SQL or null
  - `enum DropKind { DropTables, TruncateTables, DropSchema }`
  - `record DropTarget(string Label, SchemaOps.RowInfo Rows)` (for a schema: `Rows = new(tableCount > 0, tableCount)`)
  - `sealed class DropDialog` with ctor `DropDialog(Profile p, DropKind kind, string schemaOrNull, IReadOnlyList<TableName> tables, IReadOnlyList<DropTarget> targets, IReadOnlyList<string> unsaved)`; internal `Window Window`, `TextBox confirm` (null when nothing would be lost), `CheckBox option` (`CASCADE`/`RESTART IDENTITY`, null where not applicable), `TextBlock preview`, `Button ok`; `IReadOnlyList<string> Statements`; `string Expected` (text to type); `Task<IReadOnlyList<string>?> Show(Window owner)`

- [ ] **Step 1: Write the failing tests**

```csharp
// tests/RowPeek.Tests/ObjectDialogTests.cs
using Avalonia.Headless.XUnit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ObjectDialogTests
{
    private static Profile P(Engine e) => new(Guid.NewGuid(), "p", e, "h", 1, "u", "db", false);

    [AvaloniaFact]
    public void Schema_dialog_previews_sql_and_needs_a_name()
    {
        var d = SchemaDialog.Create(P(Engine.MySQL));
        Assert.False(d.ok.IsEnabled);
        d.name.Text = "shop";
        Assert.True(d.ok.IsEnabled);
        Assert.Equal("CREATE DATABASE `shop` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci", d.preview.Text);
        d.charset!.SelectedItem = "latin1";
        Assert.Equal("CREATE DATABASE `shop` CHARACTER SET latin1", d.Sql);
    }

    [AvaloniaFact]
    public void Sqlite_schema_dialog_attaches_a_file()
    {
        var d = SchemaDialog.Create(P(Engine.SQLite));
        Assert.Null(d.charset);
        d.name.Text = "aux";
        Assert.False(d.ok.IsEnabled);
        d.file!.Text = "C:\\data\\aux.db";
        Assert.Equal("ATTACH DATABASE 'C:\\data\\aux.db' AS \"aux\"", d.Sql);
    }

    [AvaloniaFact]
    public void Dropping_a_non_empty_table_requires_typing_its_name()
    {
        var t = new TableName("public", "users");
        var d = new DropDialog(P(Engine.PostgreSQL), DropKind.DropTables, null, [t], [new DropTarget("users", new(true, 120))], []);
        Assert.Equal("users", d.Expected);
        Assert.False(d.ok.IsEnabled);
        d.confirm!.Text = "user";
        Assert.False(d.ok.IsEnabled);
        d.confirm.Text = "users";
        Assert.True(d.ok.IsEnabled);
        Assert.Equal(["DROP TABLE \"public\".\"users\""], d.Statements);
        d.option!.IsChecked = true;
        Assert.Equal(["DROP TABLE \"public\".\"users\" CASCADE"], d.Statements);
    }

    [AvaloniaFact]
    public void Empty_tables_need_no_typing_and_many_tables_use_the_count()
    {
        var a = new TableName("main", "a"); var b = new TableName("main", "b");
        var empty = new DropDialog(P(Engine.SQLite), DropKind.DropTables, null, [a], [new DropTarget("a", new(false, 0))], []);
        Assert.Null(empty.confirm);
        Assert.True(empty.ok.IsEnabled);
        var many = new DropDialog(P(Engine.SQLite), DropKind.TruncateTables, null, [a, b],
            [new DropTarget("a", new(true, 5)), new DropTarget("b", new(false, 0))], ["a"]);
        Assert.Equal("2", many.Expected);
        Assert.Null(many.option);
        Assert.Equal(["DELETE FROM \"main\".\"a\"", "DELETE FROM \"main\".\"b\""], many.Statements);
    }

    [AvaloniaFact]
    public void Dropping_a_schema_uses_its_name()
    {
        var d = new DropDialog(P(Engine.PostgreSQL), DropKind.DropSchema, "sales", [], [new DropTarget("sales", new(true, 4))], []);
        Assert.Equal("sales", d.Expected);
        d.option!.IsChecked = true;
        Assert.Equal(["DROP SCHEMA \"sales\" CASCADE"], d.Statements);
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/RowPeek.Tests --filter ObjectDialogTests`
Expected: build error.

- [ ] **Step 3: Make `Dialogs.Shell` and `Dialogs.Action` internal** (change `private static` to `internal static` on both).

- [ ] **Step 4: Implement `ObjectDialogs.cs`**

```csharp
// ObjectDialogs.cs
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace RowPeek;

/// "New schema" (PostgreSQL), "New database" (MySQL) or "Attach database file" (SQLite), with a live SQL preview.
internal sealed class SchemaDialog
{
    private readonly Profile profile;
    internal readonly Window Window;
    internal readonly TextBox name = new();
    internal readonly ComboBox? charset;
    internal readonly TextBox? file;
    internal readonly Button? browse;
    internal readonly TextBlock preview = new() { FontFamily = DataPage.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    internal readonly Button ok;

    public static SchemaDialog Create(Profile p) => new(p);

    private SchemaDialog(Profile p)
    {
        profile = p;
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = Lang.T(p.Engine == Engine.SQLite ? "Schema alias" : p.Engine == Engine.MySQL ? "Database name" : "Schema name") });
        body.Children.Add(name);
        if (p.Engine == Engine.MySQL)
        {
            charset = new ComboBox { ItemsSource = SchemaOps.Charsets, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            body.Children.Add(new TextBlock { Text = Lang.T("Character set") });
            body.Children.Add(charset);
            charset.SelectionChanged += (_, _) => Update();
        }
        if (p.Engine == Engine.SQLite)
        {
            file = new TextBox();
            browse = new Button { Content = Lang.T("Browse…") };
            var row = new DockPanel();
            DockPanel.SetDock(browse, Dock.Right);
            browse.Margin = new Thickness(6, 0, 0, 0);
            row.Children.Add(browse); row.Children.Add(file);
            body.Children.Add(new TextBlock { Text = Lang.T("Database file") });
            body.Children.Add(row);
            file.TextChanged += (_, _) => Update();
            browse.Click += async (_, _) =>
            {
                var picked = await Window!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false });
                if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) file.Text = path;
            };
        }
        body.Children.Add(new TextBlock { Text = Lang.T("SQL preview"), Margin = new Thickness(0, 6, 0, 0), Classes = { "caption" } });
        body.Children.Add(new Border { Padding = new Thickness(8), Child = preview }.Res(Border.BackgroundProperty, "Bg.Editor"));
        ok = Dialogs.Action(p.Engine == Engine.SQLite ? "Attach" : "Create", true);
        var cancel = Dialogs.Action("Cancel", false);
        string title = p.Engine == Engine.SQLite ? "Attach database file" : p.Engine == Engine.MySQL ? "New database" : "New schema";
        Window = Dialogs.Shell(Lang.T(title), body, cancel, ok);
        ok.Click += (_, _) => Window.Close(Sql);
        cancel.Click += (_, _) => Window.Close(null);
        name.TextChanged += (_, _) => Update();
        Window.Opened += (_, _) => name.Focus();
        Update();
    }

    public string? Sql
    {
        get
        {
            string n = name.Text?.Trim() ?? "";
            if (n.Length == 0) return null;
            if (profile.Engine == Engine.SQLite)
                return (file!.Text?.Trim() ?? "") is { Length: > 0 } f ? SchemaOps.Attach(profile, f, n) : null;
            return SchemaOps.CreateSchema(profile, n, charset?.SelectedItem as string ?? "utf8mb4");
        }
    }

    private void Update()
    {
        preview.Text = Sql ?? "";
        ok.IsEnabled = Sql != null;
    }

    public Task<string?> Show(Window owner) => Window.ShowDialog<string?>(owner);
}

internal enum DropKind { DropTables, TruncateTables, DropSchema }

internal sealed record DropTarget(string Label, SchemaOps.RowInfo Rows);

/// Confirms dropping or emptying tables or a schema. When data would be lost the action is enabled only after
/// the user types the object name (or the number of tables), like GitHub's repository deletion.
internal sealed class DropDialog
{
    private readonly Profile profile;
    private readonly DropKind kind;
    private readonly string? schema;
    private readonly IReadOnlyList<TableName> tables;
    internal readonly Window Window;
    internal readonly TextBox? confirm;
    internal readonly CheckBox? option;
    internal readonly TextBlock preview = new() { FontFamily = DataPage.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    internal readonly Button ok;
    public string Expected { get; }

    public DropDialog(Profile p, DropKind kind, string? schema, IReadOnlyList<TableName> tables, IReadOnlyList<DropTarget> targets, IReadOnlyList<string> unsaved)
    {
        profile = p; this.kind = kind; this.schema = schema; this.tables = tables;
        Expected = kind == DropKind.DropSchema ? schema! : tables.Count == 1 ? tables[0].Table : tables.Count.ToString();
        var body = new StackPanel { Spacing = 8 };
        string question = kind switch
        {
            DropKind.DropSchema => Lang.T("Drop schema {0} and everything in it?", schema!),
            DropKind.TruncateTables => Lang.T("Delete all rows from {0} table(s)?", tables.Count),
            _ => Lang.T("Drop {0} table(s)?", tables.Count)
        };
        body.Children.Add(new TextBlock { Text = question, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        var list = new StackPanel { Spacing = 2 };
        foreach (var t in targets)
        {
            string loss = kind == DropKind.DropSchema
                ? Lang.T("{0:N0} tables", t.Rows.Estimate ?? 0)
                : !t.Rows.Any ? Lang.T("empty") : t.Rows.Estimate is { } n ? Lang.T("≈ {0:N0} rows", n) : Lang.T("has rows");
            var line = new TextBlock { Text = $"{t.Label} — {loss}", FontFamily = DataPage.Mono, FontSize = 12 };
            line.Res(TextBlock.ForegroundProperty, t.Rows.Any ? "Text.Warning" : "Text.Secondary");
            list.Children.Add(line);
        }
        body.Children.Add(new ScrollViewer { MaxHeight = 160, Content = list });
        foreach (var label in unsaved)
            body.Children.Add(new TextBlock { Text = Lang.T("Unsaved changes in {0} will be lost.", label), TextWrapping = TextWrapping.Wrap }
                .Res(TextBlock.ForegroundProperty, "Text.Error"));
        if (p.Engine == Engine.PostgreSQL && kind != DropKind.TruncateTables)
            option = new CheckBox { Content = Lang.T("CASCADE: also drop dependent objects") };
        else if (p.Engine == Engine.PostgreSQL)
            option = new CheckBox { Content = Lang.T("RESTART IDENTITY: reset sequences") };
        if (option != null) { body.Children.Add(option); option.IsCheckedChanged += (_, _) => Update(); }
        if (targets.Any(t => t.Rows.Any))
        {
            confirm = new TextBox();
            body.Children.Add(new TextBlock { Text = Lang.T("Type {0} to confirm", Expected), Margin = new Thickness(0, 6, 0, 0) });
            body.Children.Add(confirm);
            confirm.TextChanged += (_, _) => Update();
        }
        body.Children.Add(new Border { Padding = new Thickness(8), Child = preview }.Res(Border.BackgroundProperty, "Bg.Editor"));
        ok = Dialogs.Action(kind == DropKind.TruncateTables ? "Delete rows" : "Drop", true, danger: true);
        var cancel = Dialogs.Action("Cancel", false);
        Window = Dialogs.Shell(Lang.T(kind == DropKind.TruncateTables ? "Empty tables" : kind == DropKind.DropSchema ? "Drop schema" : "Drop tables"), body, cancel, ok);
        Window.Width = 480;
        ok.Click += (_, _) => Window.Close(Statements);
        cancel.Click += (_, _) => Window.Close(null);
        Window.Opened += (_, _) => (confirm as Control ?? cancel).Focus();
        Update();
    }

    public IReadOnlyList<string> Statements
    {
        get
        {
            bool flag = option?.IsChecked == true;
            return kind switch
            {
                DropKind.DropSchema => [SchemaOps.DropSchema(profile, schema!, flag)],
                DropKind.TruncateTables => tables.Select(t => SchemaOps.Truncate(profile, t, flag)).ToList(),
                _ => tables.Select(t => SchemaOps.DropTable(profile, t, flag)).ToList()
            };
        }
    }

    private void Update()
    {
        preview.Text = string.Join(";\n", Statements) + ";";
        ok.IsEnabled = confirm == null || confirm.Text?.Trim() == Expected;
    }

    public Task<IReadOnlyList<string>?> Show(Window owner) => Window.ShowDialog<IReadOnlyList<string>?>(owner);
}
```

- [ ] **Step 5: Translations** — add to `Locales/uk.json`:

```json
  "Schema name": "Назва схеми",
  "Database name": "Назва бази даних",
  "Schema alias": "Псевдонім схеми",
  "Character set": "Кодування",
  "Database file": "Файл бази даних",
  "Browse…": "Огляд…",
  "SQL preview": "Попередній перегляд SQL",
  "Attach": "Під'єднати",
  "Create": "Створити",
  "Attach database file": "Під'єднати файл бази",
  "New database": "Нова база даних",
  "New schema": "Нова схема",
  "Drop schema {0} and everything in it?": "Видалити схему {0} разом з усім вмістом?",
  "Delete all rows from {0} table(s)?": "Видалити всі рядки з таблиць: {0}?",
  "Drop {0} table(s)?": "Видалити таблиці: {0}?",
  "{0:N0} tables": "таблиць: {0:N0}",
  "empty": "порожня",
  "≈ {0:N0} rows": "≈ {0:N0} рядків",
  "has rows": "містить рядки",
  "Unsaved changes in {0} will be lost.": "Незбережені зміни в {0} буде втрачено.",
  "CASCADE: also drop dependent objects": "CASCADE: видалити й залежні об'єкти",
  "RESTART IDENTITY: reset sequences": "RESTART IDENTITY: скинути лічильники",
  "Type {0} to confirm": "Введіть {0} для підтвердження",
  "Delete rows": "Видалити рядки",
  "Drop": "Видалити",
  "Empty tables": "Очищення таблиць",
  "Drop schema": "Видалення схеми",
  "Drop tables": "Видалення таблиць",
```

Before adding, run `grep -n "\"Create\"\|\"Browse…\"\|\"Drop\"" Locales/uk.json` and skip keys that already exist (duplicate JSON keys break deserialization).

- [ ] **Step 6: Run all tests**

Run: `dotnet test tests/RowPeek.Tests`
Expected: all pass.

- [ ] **Step 7: Commit**

```bash
git add Dialogs.cs ObjectDialogs.cs Locales/uk.json tests/RowPeek.Tests/ObjectDialogTests.cs
git commit -m "feat: create-schema and drop/empty confirmation dialogs"
```

---

### Task 7: Провідник — меню, мультивибір, вкладки, журнал

**Files:**
- Modify: `MainWindow.cs`, `DataPage.cs` (`Revert` → `internal`), `Locales/uk.json`
- Test: `tests/RowPeek.Tests/ObjectExplorerTests.cs`

**Interfaces:**
- Consumes: everything above; `MainWindow.Catalog`, `FillTree`, `Run`, `SchemaDialog`, `DropDialog`, `SchemaOps.Rows/Execute/IsProtected`
- Produces (internal, for tests):
  - `Task MainWindow.CreateSchema(Session s, Func<SchemaDialog, Task<string?>>? ask = null)`
  - `Task MainWindow.DropTables(Session s, IReadOnlyList<TableName> tables, bool truncate, Func<DropDialog, Task<IReadOnlyList<string>?>>? ask = null)`
  - `Task MainWindow.DropSchema(Session s, string schema, Func<DropDialog, Task<IReadOnlyList<string>?>>? ask = null)`
  - `List<TableName> MainWindow.SelectedTables(Session s)`
  - `ask` defaults to showing the dialog modally; tests pass a lambda that fills the dialog and returns its result.

- [ ] **Step 1: Write the failing tests**

```csharp
// tests/RowPeek.Tests/ObjectExplorerTests.cs
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ObjectExplorerTests
{
    private static async Task<(MainWindow W, MainWindow.Session S)> Connected()
    {
        var w = new MainWindow();
        w.Show();
        var s = w.AddSession(MainWindowTests.FileDatabase());
        await w.Connect(s);
        Dispatcher.UIThread.RunJobs();
        return (w, s);
    }

    private static List<string> Tables(MainWindow.Session s) => s.Node.Items.OfType<TreeViewItem>()
        .SelectMany(i => i.Items.OfType<TreeViewItem>()).Select(i => ((MainWindow.TableNode)i.Tag!).Table.Table).ToList();

    [AvaloniaFact]
    public async Task Attach_creates_a_schema_and_logs_it()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        await w.CreateSchema(s, d => { d.name.Text = "spare"; d.file!.Text = file; return Task.FromResult(d.Sql); });
        Assert.Contains(s.Node.Items.OfType<TreeViewItem>(), i => i.Tag is MainWindow.SchemaNode { Schema: "spare" });
        Assert.Equal(OperationState.Succeeded, w.log.Operations[^1].State);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Dropping_a_table_closes_its_tab_and_refreshes_the_tree()
    {
        var (w, s) = await Connected();
        await w.OpenTable(s, new TableName("main", "users"));
        DropDialog? seen = null;
        await w.DropTables(s, [new TableName("main", "users")], false, d =>
        {
            seen = d;
            d.confirm!.Text = "users";
            return Task.FromResult<IReadOnlyList<string>?>(d.Statements);
        });
        Assert.NotNull(seen);
        Assert.Equal(["posts"], Tables(s));
        Assert.Empty(w.tabs.Items);
        Assert.Contains(w.log.Operations[^1].Entries(), e => e.Text == "DROP TABLE \"main\".\"users\"");
        w.Close();
    }

    [AvaloniaFact]
    public async Task Truncate_reloads_the_open_table_and_warns_about_unsaved_changes()
    {
        var (w, s) = await Connected();
        await w.OpenTable(s, new TableName("main", "users"));
        var page = (DataPage)w.tabs.SelectedContent!;
        page.Rows()[0][1].Set("Grace");
        await w.DropTables(s, [new TableName("main", "users")], true, d =>
        {
            Assert.Contains(d.Window.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == Lang.T("Unsaved changes in {0} will be lost.", "users"));
            d.confirm!.Text = "users";
            return Task.FromResult<IReadOnlyList<string>?>(d.Statements);
        });
        Assert.Single(w.tabs.Items);
        Assert.Empty(page.Rows());
        Assert.False(page.HasChanges);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Cancelled_dialog_changes_nothing()
    {
        var (w, s) = await Connected();
        await w.DropTables(s, [new TableName("main", "users"), new TableName("main", "posts")], false,
            _ => Task.FromResult<IReadOnlyList<string>?>(null));
        Assert.Equal(["posts", "users"], Tables(s));
        Assert.Empty(w.log.Operations);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Protected_schema_has_disabled_menu_items_and_detach_works_for_others()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        await w.CreateSchema(s, d => { d.name.Text = "spare"; d.file!.Text = file; return Task.FromResult(d.Sql); });
        var main = s.Node.Items.OfType<TreeViewItem>().Single(i => i.Tag is MainWindow.SchemaNode { Schema: "main" });
        var drop = w.ContextMenuFor(main).Items.OfType<MenuItem>().Single(m => (string?)m.Header == Lang.T("Drop schema…"));
        Assert.False(drop.IsEnabled);
        await w.DropSchema(s, "spare", d => Task.FromResult<IReadOnlyList<string>?>(d.Statements));
        Assert.DoesNotContain(s.Node.Items.OfType<TreeViewItem>(), i => i.Tag is MainWindow.SchemaNode { Schema: "spare" });
        w.Close();
    }

    [AvaloniaFact]
    public async Task Multi_selection_offers_bulk_actions()
    {
        var (w, s) = await Connected();
        var tree = w.FindControl<TreeView>("tree")!;
        var items = s.Node.Items.OfType<TreeViewItem>().Single().Items.OfType<TreeViewItem>().ToList();
        foreach (var i in items) tree.SelectedItems.Add(i);
        Assert.Equal(2, w.SelectedTables(s).Count);
        var headers = w.ContextMenuFor(items[0]).Items.OfType<MenuItem>().Select(m => (string?)m.Header).ToList();
        Assert.Contains(Lang.T("Drop tables ({0})…", 2), headers);
        Assert.Contains(Lang.T("Empty tables ({0})…", 2), headers);
        w.Close();
    }
}
```

- [ ] **Step 2: Run to verify failure**

Run: `dotnet test tests/RowPeek.Tests --filter ObjectExplorerTests`
Expected: build error — methods do not exist.

- [ ] **Step 3: `DataPage.Revert` → `internal`** (`private void Revert()` → `internal void Revert()`).

- [ ] **Step 4: Implement in `MainWindow.cs`**

Make `ContextMenuFor` `internal`. Add helpers and operations (place in the `// ---------- explorer ----------` section):

```csharp
internal List<TableName> SelectedTables(Session s) => tree.SelectedItems.OfType<TreeViewItem>()
    .Select(i => i.Tag).OfType<TableNode>().Where(t => t.Session == s).Select(t => t.Table).ToList();

private IEnumerable<TabItem> TabsOf(Session s, Func<TableName, bool> match) => tabs.Items.OfType<TabItem>()
    .Where(t => t.Tag is Document { Table: { } table } d && d.Session == s && match(table)).ToList();

internal async Task CreateSchema(Session s, Func<SchemaDialog, Task<string?>>? ask = null)
{
    if (s.Database is not { } db || s.Busy) return;
    var dialog = SchemaDialog.Create(s.Profile);
    string? sql = await (ask ?? (d => d.Show(this)))(dialog);
    if (sql == null) return;
    string title = Lang.T(s.Profile.Engine == Engine.SQLite ? "Attach database file" : s.Profile.Engine == Engine.MySQL ? "New database" : "New schema");
    await Run(s, $"{title} @{s.Profile.Name}", async (op, token) =>
    {
        await SchemaOps.Execute(db, [sql], op, token);
        var (schemas, tables) = await Catalog(s, token);
        FillTree(s, schemas, tables);
        string created = dialog.name.Text!.Trim();
        if (s.Profile.Engine == Engine.MySQL && !schemas.Contains(created, StringComparer.OrdinalIgnoreCase))
            op.Add(LogKind.Warning, Lang.T("Created. This profile is bound to database {0}; open {1} with another profile or change the profile's database.", s.Profile.Database, created));
        else op.Add(LogKind.Success, Lang.T("Created {0}", created));
    });
}

internal async Task DropTables(Session s, IReadOnlyList<TableName> tables, bool truncate,
    Func<DropDialog, Task<IReadOnlyList<string>?>>? ask = null)
{
    if (s.Database is not { } db || s.Busy || tables.Count == 0) return;
    var targets = new List<DropTarget>();
    await Work(s, async token =>
    {
        foreach (var t in tables) targets.Add(new DropTarget(t.Table, await SchemaOps.Rows(db, s.Profile, t, token)));
    });
    if (targets.Count != tables.Count) return; // counting failed; Work already reported it
    var open = TabsOf(s, tables.Contains).ToList();
    var unsaved = open.Where(t => t.Content is DataPage { HasChanges: true }).Select(t => ((Document)t.Tag!).Table!.Table).ToList();
    var dialog = new DropDialog(s.Profile, truncate ? DropKind.TruncateTables : DropKind.DropTables, null, tables, targets, unsaved);
    var statements = await (ask ?? (d => d.Show(this)))(dialog);
    if (statements == null) return;
    foreach (var tab in open) if (tab.Content is DataPage page) page.Revert();
    string title = truncate ? Lang.T("Empty tables") : Lang.T("Drop tables");
    await Run(s, $"{title}: {string.Join(", ", tables.Select(t => t.Table))}", async (op, token) =>
    {
        await SchemaOps.Execute(db, statements, op, token);
        if (truncate)
            foreach (var tab in open) { if (tab.Content is DataPage page) await page.Load(0, token); }
        else
            foreach (var tab in open) tabs.Items.Remove(tab);
        var (schemas, all) = await Catalog(s, token);
        FillTree(s, schemas, all);
        op.Add(LogKind.Success, Lang.T("Done"));
    });
    UpdateChrome();
}

internal async Task DropSchema(Session s, string schema, Func<DropDialog, Task<IReadOnlyList<string>?>>? ask = null)
{
    if (s.Database is not { } db || s.Busy || SchemaOps.IsProtected(s.Profile.Engine, schema)) return;
    int count = 0;
    await Work(s, async token => count = (await s.Profile.Tables(db, token)).Count(t => t.Schema == schema));
    var open = TabsOf(s, t => t.Schema == schema).ToList();
    var unsaved = open.Where(t => t.Content is DataPage { HasChanges: true }).Select(t => ((Document)t.Tag!).Table!.Table).ToList();
    var dialog = new DropDialog(s.Profile, DropKind.DropSchema, schema, [], [new DropTarget(schema, new SchemaOps.RowInfo(count > 0, count))], unsaved);
    var statements = await (ask ?? (d => d.Show(this)))(dialog);
    if (statements == null) return;
    foreach (var tab in open) { if (tab.Content is DataPage page) page.Revert(); tabs.Items.Remove(tab); }
    await Run(s, $"{Lang.T("Drop schema")}: {schema}", async (op, token) =>
    {
        await SchemaOps.Execute(db, statements, op, token);
        var (schemas, all) = await Catalog(s, token);
        FillTree(s, schemas, all);
        op.Add(LogKind.Success, Lang.T("Done"));
    });
    UpdateChrome();
}
```

Note: `DataPage.Load` throws if the page has changes — `Revert()` before the operation guarantees it does not. If `Revert` needs the grid to be attached, it still works detached (it only touches `rows`).

Replace `ContextMenuFor` body's table and schema branches:

```csharp
var s = SessionOf(item)!;
bool open = s.Database != null, idle = !s.Busy;
if (item.Tag is TableNode t)
{
    var selected = SelectedTables(s);
    if (!selected.Contains(t.Table)) selected = [t.Table];
    if (selected.Count == 1)
    {
        Add("Open table", () => OpenTable(s, t.Table), idle);
        Add("Open SQL console", () => { NewConsole(s, t.Table); return Task.CompletedTask; }, idle);
        menu.Items.Add(new Separator());
        Add("Empty table…", () => DropTables(s, selected, true), idle);
        Add("Drop table…", () => DropTables(s, selected, false), idle);
    }
    else
    {
        AddText(Lang.T("Empty tables ({0})…", selected.Count), () => DropTables(s, selected, true), idle);
        AddText(Lang.T("Drop tables ({0})…", selected.Count), () => DropTables(s, selected, false), idle);
    }
    return menu;
}
if (item.Tag is SchemaNode n)
{
    Add(NewSchemaKey(s), () => CreateSchema(s), open && idle);
    Add("Drop schema…", () => DropSchema(s, n.Schema), open && idle && !SchemaOps.IsProtected(s.Profile.Engine, n.Schema));
    menu.Items.Add(new Separator());
    Add("Refresh", () => RefreshTree(s), open && idle);
    return menu;
}
Add(open ? "Disconnect" : "Connect", () => Toggle(s), idle);
Add("Refresh", () => RefreshTree(s), open && idle);
Add("Open SQL console", () => { NewConsole(s, null); return Task.CompletedTask; }, open && idle);
Add(NewSchemaKey(s), () => CreateSchema(s), open && idle);
menu.Items.Add(new Separator());
Add("Edit profile", () => Edit(s), idle);
Add("Delete profile", () => Delete(s), idle);
return menu;
```

with these local helpers inside `ContextMenuFor` (next to `Add`), and a static helper:

```csharp
MenuItem AddText(string header, Func<Task> action, bool enabled)
{
    var entry = new MenuItem { Header = header, IsEnabled = enabled };
    entry.Click += async (_, _) => await action();
    menu.Items.Add(entry);
    return entry;
}
```

```csharp
private static string NewSchemaKey(Session s) => s.Profile.Engine switch
{
    Engine.SQLite => "Attach database file…", Engine.MySQL => "New database…", _ => "New schema…"
};
```

Context-request selection: keep the multi-selection when the clicked item is already selected:

```csharp
tree.ContextRequested += (_, e) =>
{
    if (e.Source is Visual v && v.FindAncestorOfType<TreeViewItem>(true) is { } item)
    {
        if (!tree.SelectedItems.Contains(item)) { tree.SelectedItems.Clear(); tree.SelectedItem = item; }
        tree.ContextMenu = ContextMenuFor(item);
    }
    else tree.ContextMenu = null;
};
```

`Delete` key on tables (inside `tree.KeyDown`, before the session branches):

```csharp
else if (item.Tag is TableNode tn && e.Key == Key.Delete)
{
    e.Handled = true;
    var selected = SelectedTables(tn.Session);
    await DropTables(tn.Session, selected.Count > 0 ? selected : [tn.Table], false);
}
```

`SessionOf(tree.SelectedItem)` in `SelectionChanged` still works with multiple selection (it reads the anchor item).

- [ ] **Step 5: Translations** — add to `Locales/uk.json` (skip any that already exist):

```json
  "Empty table…": "Очистити таблицю…",
  "Drop table…": "Видалити таблицю…",
  "Empty tables ({0})…": "Очистити таблиці ({0})…",
  "Drop tables ({0})…": "Видалити таблиці ({0})…",
  "Drop schema…": "Видалити схему…",
  "New schema…": "Нова схема…",
  "New database…": "Нова база даних…",
  "Attach database file…": "Під'єднати файл бази…",
  "Created {0}": "Створено {0}",
  "Created. This profile is bound to database {0}; open {1} with another profile or change the profile's database.": "Створено. Цей профіль прив'язаний до бази {0}; відкрийте {1} окремим профілем або змініть базу в профілі.",
```

- [ ] **Step 6: Run all tests**

Run: `dotnet test tests/RowPeek.Tests`
Expected: all pass. If `Truncate_reloads_the_open_table…` fails because `GetLogicalDescendants` needs `using Avalonia.LogicalTree;`, add it to the test file.

- [ ] **Step 7: Commit**

```bash
git add MainWindow.cs DataPage.cs Locales/uk.json tests/RowPeek.Tests/ObjectExplorerTests.cs
git commit -m "feat: create/drop schemas and drop/empty tables from the explorer"
```

---

### Task 8: Live-тести MySQL і PostgreSQL

**Files:**
- Modify: `tests/RowPeek.Tests/EngineTests.cs`

**Interfaces:**
- Consumes: `EngineTests.Server` (`Admin`, `Profile`, `Db`, `MySql`, `Exec`, `Scalar`, `Table`), `SchemaOps`, `Profile.Schemas`

- [ ] **Step 1: Add tests** (inside `EngineTests`; data rows `"mysql"`, `"postgresql"` like the existing theories):

```csharp
[EngineTheory]
[InlineData("mysql")]
[InlineData("postgresql")]
public async Task Schema_create_drop_and_listing(string engine)
{
    using var server = new Server(engine);
    var admin = Admin(engine);
    const string extra = "rowpeek_check_extra";
    server.Exec(server.MySql ? $"DROP DATABASE IF EXISTS {extra}" : $"DROP SCHEMA IF EXISTS {extra} CASCADE");
    var op = new OperationLog().Start("create", engine);
    await SchemaOps.Execute(server.Admin, [SchemaOps.CreateSchema(admin, extra)], op, default);
    Assert.Contains(extra, await admin.Schemas(server.Admin, default));
    Assert.DoesNotContain(await admin.Schemas(server.Admin, default), n => SchemaOps.IsProtected(admin.Engine, n));
    if (server.MySql) Assert.Equal([Scratch.ToUpperInvariant()], (await server.Profile.Schemas(server.Db, default)).Select(n => n.ToUpperInvariant()));
    server.Exec($"CREATE TABLE {admin.Quote(extra)}.{admin.Quote("t")}(id INT PRIMARY KEY)");
    await SchemaOps.Execute(server.Admin, [SchemaOps.DropSchema(admin, extra, cascade: true)], op, default);
    Assert.DoesNotContain(extra, await admin.Schemas(server.Admin, default));
    Assert.Equal(2, op.Statements);
}

[EngineTheory]
[InlineData("mysql")]
[InlineData("postgresql")]
public async Task Truncate_resets_identity_and_cascade_drops_dependants(string engine)
{
    using var server = new Server(engine);
    var p = server.Profile;
    string serial = server.MySql ? "INT AUTO_INCREMENT PRIMARY KEY" : "SERIAL PRIMARY KEY";
    server.Exec($"CREATE TABLE {server.Table("items")}(id {serial}, name VARCHAR(20))");
    server.Exec($"INSERT INTO {server.Table("items")}(name) VALUES ('a'),('b')");
    var items = new TableName(Scratch, "items");
    Assert.True((await SchemaOps.Rows(server.Db, p, items, default)).Any);
    var op = new OperationLog().Start("truncate", engine);
    await SchemaOps.Execute(server.Db, [SchemaOps.Truncate(p, items, restartIdentity: true)], op, default);
    Assert.False((await SchemaOps.Rows(server.Db, p, items, default)).Any);
    server.Exec($"INSERT INTO {server.Table("items")}(name) VALUES ('c')");
    Assert.Equal("1", server.Scalar($"SELECT MAX(id) FROM {server.Table("items")}"));
    if (!server.MySql)
    {
        server.Exec($"CREATE VIEW {server.Table("v")} AS SELECT * FROM {server.Table("items")}");
        await Assert.ThrowsAnyAsync<Exception>(() => SchemaOps.Execute(server.Db, [SchemaOps.DropTable(p, items, false)], op, default));
        await SchemaOps.Execute(server.Db, [SchemaOps.DropTable(p, items, true)], op, default);
    }
    else await SchemaOps.Execute(server.Db, [SchemaOps.DropTable(p, items, false)], op, default);
    Assert.DoesNotContain(items, await p.Tables(server.Db, default));
}
```

Note: MySQL `TRUNCATE` always resets `AUTO_INCREMENT`, so `MAX(id) = 1` holds for both engines. In MySQL the scratch table schema may be reported upper-case (`lower_case_table_names`); `Tables` compares with OrdinalIgnoreCase, and `TableName` equality is ordinal — if `DoesNotContain` passes trivially because of case, compare with `t.Table == "items"` instead.

- [ ] **Step 2: Run**

Run: `ROWPEEK_ENGINES=1 dotnet test tests/RowPeek.Tests --filter EngineTests`
Expected: all engine tests pass (13 existing + 4 new). If a local server is not running, start it first (MySQL 8 at 127.0.0.1:3306 root, PostgreSQL 16 at 127.0.0.1:5432 postgres — the same servers used for the existing engine tests).

- [ ] **Step 3: Commit**

```bash
git add tests/RowPeek.Tests/EngineTests.cs
git commit -m "test: live MySQL/PostgreSQL schema and table operations"
```

---

### Task 9: Скриншоти, документація, збірка

**Files:**
- Modify: `tests/RowPeek.Tests/ScreenshotTests.cs`, `README.md`, `SPEC.md`

- [ ] **Step 1: Screenshot with the log open** — in `Render_main_window`, before the theme loop, add a logged operation so the panel is visible:

```csharp
await window.Run(s, "Drop tables: archive", (op, _) =>
{
    op.Statement("DROP TABLE \"main\".\"archive\"", TimeSpan.FromMilliseconds(4), 0);
    op.Add(LogKind.Success, Lang.T("Done"));
    return Task.CompletedTask;
});
await window.Run(s, "SQL console", (op, _) => throw new InvalidOperationException("no such table: nope"));
window.logPanel.Open(null);
Dispatcher.UIThread.RunJobs();
window.logPanel.Refresh();
```

- [ ] **Step 2: Run and look at the images**

Run: `dotnet test tests/RowPeek.Tests --filter ScreenshotTests`
Then open `TestResults/screens/main-dark.png` and `main-light.png` with the Read tool and check: panel under the documents, header «Журнал», operations list on the left with ✓ green and ✕ red, statements in monospace, no clipped text, colours follow the theme. Fix layout issues before continuing.

- [ ] **Step 3: Docs**

`README.md` — in the features list add: «Log panel: every statement of explorer operations and SQL console runs, with timing, rows and errors», «Create/attach and drop schemas, drop and empty tables (Ctrl/Shift multi-select) with typed-name confirmation»; in the code map add `OperationLog.cs`, `LogPanel.cs`, `SchemaOps.cs`, `ObjectDialogs.cs`; in limitations remove nothing (dumps still pending).

`SPEC.md` — add a «Журнал і керування об'єктами» section summarizing spec 1.1–1.4 as implemented, and extend the testing list with: журнал (межі, стани), SQL об'єктів для кожного рушія, діалоги підтвердження, операції в Провіднику, live-операції зі схемами.

- [ ] **Step 4: Full verification**

```bash
dotnet test tests/RowPeek.Tests
ROWPEEK_ENGINES=1 dotnet test tests/RowPeek.Tests
dotnet publish RowPeek.csproj -c Release -r win-x64 --self-contained true -o bin/Release/RowPeek
```

Expected: both test runs report `Failed: 0`; publish ends with `RowPeek -> …\bin\Release\RowPeek\`.

- [ ] **Step 5: Commit**

```bash
git add tests/RowPeek.Tests/ScreenshotTests.cs README.md SPEC.md
git commit -m "docs: log panel and object management; screenshots with the log"
```
