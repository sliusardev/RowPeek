# Етап 2: імпорт і експорт SQL-дампів — план реалізації

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** «Виконати SQL-файл…» (повний дамп або лише дані в наявну таблицю) і «Експортувати дамп…» (таблиця, вибрані таблиці, схема, уся база) для PostgreSQL, MySQL/форків і SQLite, з файлами 6 ГБ+ і без блокування інтерфейсу.

**Architecture:** Потоковий розбір `SqlScriptReader` (у пам'яті лише поточна команда) → класифікація команд `DumpSql` → виконавець `DumpImporter` на окремому з'єднанні у `Task.Run`, з записом у `LogOperation`. Експорт: `SqlLiteral`/`InsertBatch` (значення й пакети `INSERT`), `DumpStructure` (DDL з каталогу кожного рушія), `DumpExporter` (оркестрація, файли, `.gz`). Діалоги `ImportDialog`/`ExportDialog` і `MainWindow.RunJob` — фонові операції, що не роблять сесію `Busy`. Панель журналу стає інкрементальною, щоб тисячі команд не перебудовували список.

**Tech Stack:** .NET 10, Avalonia 11.3.7, Npgsql 9.0.4 (`BeginTextImportAsync`), MySqlConnector 3.0.0, Microsoft.Data.Sqlite 9, `System.IO.Compression.GZipStream`, xUnit + Avalonia.Headless.XUnit.

**Spec:** `docs/superpowers/specs/2026-12-06-objects-dumps-connections-design.md`, розділ «Етап 2», плюс борги з `.superpowers/sdd/progress.md` (інкрементальна панель журналу, обмеження Title/Summary).

## Global Constraints

- Усе працює для PostgreSQL, MySQL і форків (MariaDB, Percona), SQLite; відмінності рушіїв живуть у класах дампів (`SqlScriptReader`, `DumpSql`, `SqlLiteral`, `DumpStructure`), а не в UI.
- Кольори тільки через семантичні ключі `Themes.axaml` (`Res(...)`); жодних `Brush.Parse`, `Color.Parse`, `"#RRGGBB"` (перевіряє `GuardTests`).
- Успіх `Text.Success`, помилка `Text.Error`, попередження `Text.Warning`.
- Кожен рядок інтерфейсу через `Lang.T("…")`, `Lang.Label("…")`, `ButtonIcons.Tool("…")` і має переклад у `Locales/uk.json` з тими самими плейсхолдерами (перевіряє `GuardTests`). Рядки, що йдуть у файл дампу (коментарі-заголовки), не перекладаються.
- Розмір файлу не обмежений: у пам'яті лише поточна команда (окрема команда може мати десятки МБ), читання буфером 1 МБ.
- Імпорт і експорт ідуть на **окремому** з'єднанні (`Profile.CreateConnection(bulk: true)`), код рушія — у `Task.Run`; сесія не стає `Busy`, вкладки лишаються доступними. Класи `DumpImporter`/`DumpExporter`/`SqlScriptReader` не торкаються Avalonia.
- Таймаут команд імпорту й експорту 0 (без обмеження). Транзакції не нав'язуються.
- Журнал: `LogOperation` (останні 5 000 записів + до 1 000 помилок); прогрес через `LogOperation.Report` не частіше ніж раз на 250 мс.
- Реальний дамп `C:\Users\slusa\Downloads\waiz\waizwais_newfood.sql` — лише для ручної перевірки контролером; **ніколи** не копіювати в репозиторій, не посилатися на нього в тестах.
- Тести: `dotnet test tests/RowPeek.Tests`; live-рушії з `ROWPEEK_ENGINES=1` (локально root@127.0.0.1:3306 і postgres@127.0.0.1:5432, порожні паролі).
- Коміти на `master`, повідомлення закінчується рядком `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## File Structure

| Файл | Відповідальність |
|---|---|
| `OperationLog.cs` | + `LogEntry.Seq`, `LogOperation.LastSeq`, `Resets`, `EntriesAfter`; обмеження `Title`/`Summary` |
| `LogPanel.cs` | інкрементальне дописування (`ObservableCollection`), хвіст лише коли список прокручено донизу |
| `SqlScriptReader.cs` (новий) | `SqlStatementKind`, `SqlStatement`, `SqlScriptReader` (потоковий розбір), `CountingStream` |
| `DumpSql.cs` (новий) | `DumpTarget`, `DumpTableStats`, `DumpSql` — `USE`/`\connect`, цільова таблиця `INSERT`/`COPY`, підміна назви, сканування файлу |
| `Profile.cs` | `CreateConnection(bool bulk = false)` |
| `DumpImporter.cs` (новий) | `ImportMode`, `ImportOptions`, `ImportResult`, `DumpImporter` |
| `SqlLiteral.cs` (новий) | `SqlLiteral` (значення → SQL), `InsertStyle`, `InsertBatch` |
| `DumpStructure.cs` (новий) | `DumpColumn`, `DumpTable`, `DumpExtras`, `DumpStructure` (MySQL, SQLite, PostgreSQL) |
| `DumpExporter.cs` (новий) | `ExportContent`, `ExportOptions`, `DumpExporter` |
| `DumpDialogs.cs` (новий) | `ImportRequest`, `ImportDialog`, `ExportRequest`, `ExportDialog` |
| `MainWindow.cs` | `Session.Jobs`, `RunJob`, `OpenJobConnection`, `ImportFile`, `ExportTables`, пункти меню, вихід під час фонових операцій |
| `Locales/uk.json` | нові переклади |
| `tests/RowPeek.Tests/SqlScriptReaderTests.cs`, `DumpSqlTests.cs`, `DumpImporterTests.cs`, `SqlLiteralTests.cs`, `DumpStructureTests.cs`, `DumpExporterTests.cs`, `DumpDialogTests.cs`, `DumpExplorerTests.cs` (нові) | тести |
| `tests/RowPeek.Tests/OperationLogTests.cs`, `LogPanelTests.cs`, `EngineTests.cs`, `ScreenshotTests.cs` | доповнення |
| `README.md`, `SPEC.md` | опис імпорту/експорту |

---

### Task 1: Інкрементальний журнал

**Files:**
- Modify: `OperationLog.cs`
- Modify: `LogPanel.cs`
- Test: `tests/RowPeek.Tests/OperationLogTests.cs`, `tests/RowPeek.Tests/LogPanelTests.cs`

**Interfaces:**
- Consumes: наявні `LogEntry`, `LogOperation`, `OperationLog`, `LogPanel` (див. код).
- Produces:
  - `LogEntry` отримує `public long Seq { get; init; }` (позиційні параметри не змінюються; 0 для службових рядків).
  - `LogOperation.LastSeq` (long) — номер останнього збереженого запису; `LogOperation.Resets` (int) — скільки разів спрацювало обрізання; `LogEntry[] EntriesAfter(long seq)` — записи з `Seq > seq` у порядку додавання.
  - `LogOperation.Title` обрізається до 200 символів (`OneLine(title, 200)`), `Summary` у `Report`/`Finish` — до 500 (`OneLine(summary, 500)`).
  - `LogPanel`: `entries.ItemsSource` — `ObservableCollection<LogEntry>`; той самий екземпляр, поки не змінилась вибрана операція чи `Resets`; `internal bool AtBottom()`.

- [ ] **Step 1: Write the failing tests**

Додати в `tests/RowPeek.Tests/OperationLogTests.cs`:

```csharp
    [Fact]
    public void Entries_get_increasing_sequence_numbers_and_can_be_read_incrementally()
    {
        var op = new OperationLog().Start("import", "c");
        op.Statement("A", TimeSpan.Zero, 1);
        op.Add(LogKind.Info, "B");
        long seen = op.LastSeq;
        op.Error("C");
        op.Statement("D", TimeSpan.Zero, null);
        var all = op.Entries();
        Assert.Equal(all.Select(e => e.Seq).Order(), all.Select(e => e.Seq));
        Assert.Equal(["C", "D"], op.EntriesAfter(seen).Select(e => e.Text));
        Assert.Empty(op.EntriesAfter(op.LastSeq));
        Assert.Equal(4, op.EntriesAfter(0).Length);
    }

    [Fact]
    public void Trimming_counts_resets()
    {
        var op = new OperationLog().Start("import", "c");
        for (int i = 0; i < OperationLog.MaxEntries; i++) op.Statement("x", TimeSpan.Zero, 1);
        Assert.Equal(0, op.Resets);
        op.Statement("x", TimeSpan.Zero, 1);
        Assert.Equal(1, op.Resets);
        Assert.True(op.EntriesAfter(0).Length <= OperationLog.MaxEntries);
    }

    [Fact]
    public void Title_and_summary_are_capped()
    {
        var op = new OperationLog().Start(new string('t', 1000), "c");
        Assert.True(op.Title.Length <= 201);
        op.Report(0.5, new string('s', 5000));
        Assert.True(op.Summary!.Length <= 501);
        op.Finish(OperationState.Failed, "line one\nline two " + new string('f', 5000));
        Assert.DoesNotContain('\n', op.Summary);
        Assert.True(op.Summary.Length <= 501);
    }
```

Додати в `tests/RowPeek.Tests/LogPanelTests.cs`:

```csharp
    [AvaloniaFact]
    public void New_entries_are_appended_to_the_same_list()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        var op = log.Start("import", "c");
        op.Statement("A", TimeSpan.Zero, 1);
        panel.Refresh();
        var source = panel.entries.ItemsSource;
        op.Statement("B", TimeSpan.Zero, 1);
        op.Report(0.5, "half");
        panel.Refresh();
        Assert.Same(source, panel.entries.ItemsSource);
        Assert.Equal(["A", "B"], panel.entries.ItemsSource!.Cast<LogEntry>().Select(e => e.Text));
    }

    [AvaloniaFact]
    public void Trimming_or_another_operation_rebuilds_the_list()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        var op = log.Start("import", "c");
        op.Statement("A", TimeSpan.Zero, 1);
        panel.Refresh();
        var source = panel.entries.ItemsSource;
        for (int i = 0; i < OperationLog.MaxEntries; i++) op.Statement("x", TimeSpan.Zero, 1);
        panel.Refresh();
        Assert.NotSame(source, panel.entries.ItemsSource);
        Assert.Equal(LogKind.Info, panel.entries.ItemsSource!.Cast<LogEntry>().First().Kind);

        var other = log.Start("export", "c");
        other.Add(LogKind.Info, "only");
        panel.Refresh();
        Assert.Equal(["only"], panel.entries.ItemsSource!.Cast<LogEntry>().Select(e => e.Text));
    }

    [AvaloniaFact]
    public void The_list_follows_the_tail_only_when_scrolled_to_the_bottom()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        using var ui = new Ui();
        ui.Window.Content = panel;
        panel.Open(null);
        var op = log.Start("import", "c");
        for (int i = 0; i < 200; i++) op.Statement($"S{i}", TimeSpan.Zero, 1);
        panel.Refresh();
        ui.Window.UpdateLayout();
        Assert.True(panel.AtBottom());

        var viewer = panel.entries.GetVisualDescendants().OfType<ScrollViewer>().First();
        viewer.Offset = new Avalonia.Vector(0, 0);
        ui.Window.UpdateLayout();
        Assert.False(panel.AtBottom());
        op.Statement("late", TimeSpan.Zero, 1);
        panel.Refresh();
        ui.Window.UpdateLayout();
        Assert.Equal(0, viewer.Offset.Y);
    }
```

(У `LogPanelTests.cs` додати `using Avalonia.VisualTree;`.)

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~OperationLogTests|FullyQualifiedName~LogPanelTests"`
Expected: помилки компіляції (`LastSeq`, `EntriesAfter`, `Resets`, `AtBottom` не існують).

- [ ] **Step 3: Implement the model changes**

У `OperationLog.cs`:

```csharp
internal sealed record LogEntry(DateTime Time, LogKind Kind, string Text, TimeSpan? Duration = null, long? Rows = null, long? Line = null)
{
    /// Order of the entry inside its operation (1, 2, …); 0 for rows the panel makes itself.
    public long Seq { get; init; }
}
```

У `LogOperation`:

```csharp
    private long seq;
    public string Title { get; } = OneLine(title, 200);
    /// Sequence number of the newest stored entry.
    public long LastSeq { get; private set; }
    /// Grows each time old entries are dropped, so a reader that appends incrementally knows to start over.
    public int Resets { get; private set; }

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
```

У `Report` і `Finish` замінити присвоєння підсумку:

```csharp
            Summary = summary == null ? null : OneLine(summary, 500);   // Report
            if (summary != null) Summary = OneLine(summary, 500);       // Finish
```

У `AppendLocked` на початку і в гілці обрізання:

```csharp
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
        // … наявний цикл обрізання без змін …
        kept -= removed;
        Trimmed += removed;
        Resets++;
    }
```

- [ ] **Step 4: Implement the incremental panel**

У `LogPanel.cs` (додати `using System.Collections.ObjectModel;`) замінити поля `seenOp`/`shownOp` і гілку оновлення записів у `Refresh`:

```csharp
    private ObservableCollection<LogEntry> rows = [];
    private LogOperation? shownOp;
    private long shownSeq;
    private int shownResets = -1;
```

У конструкторі після створення списків: `entries.ItemsSource = rows;`. Обробник `operations.SelectionChanged` стає `(_, _) => Refresh()`.

```csharp
    public void Refresh()
    {
        // … наявний блок оновлення списку операцій без змін …
        var op = operations.SelectedItem as LogOperation;
        if (op != shownOp || op != null && op.Resets != shownResets) Rebuild(op);
        else if (op != null && op.LastSeq > shownSeq) Append(op.EntriesAfter(shownSeq));
        stop.IsEnabled = op is { State: OperationState.Running, Stop: not null };
        clear.IsEnabled = log.Operations.Any(o => o.State != OperationState.Running);
        headline.Text = op == null ? "" : $"{op.Title} · {op.Summary ?? StateText(op.State)}";
        headline.Res(TextBlock.ForegroundProperty, Tone(op?.State));
    }

    /// One collection reset (not thousands of Add events) when the operation changes or old entries were dropped.
    private void Rebuild(LogOperation? op)
    {
        shownOp = op;
        shownResets = op?.Resets ?? -1;
        var list = new List<LogEntry>();
        if (op is { Trimmed: > 0 })
            list.Add(new LogEntry(op.Started, LogKind.Info, Lang.T("… {0:N0} earlier entries are not shown", op.Trimmed)));
        var stored = op?.Entries() ?? [];
        list.AddRange(stored);
        shownSeq = stored.Length > 0 ? stored[^1].Seq : 0;
        rows = new ObservableCollection<LogEntry>(list);
        entries.ItemsSource = rows;
        if (rows.Count > 0 && op?.State == OperationState.Running) entries.ScrollIntoView(rows[^1]);
    }

    private void Append(LogEntry[] fresh)
    {
        if (fresh.Length == 0) return;
        bool follow = AtBottom();
        foreach (var e in fresh) rows.Add(e);
        shownSeq = fresh[^1].Seq;
        if (follow) entries.ScrollIntoView(rows[^1]);
    }

    /// True when the entry list shows its last row (or cannot scroll at all).
    internal bool AtBottom()
    {
        var viewer = entries.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        return viewer == null || viewer.Offset.Y + viewer.Viewport.Height >= viewer.Extent.Height - 4;
    }
```

(Додати `using Avalonia.VisualTree;`. Метод `Open` лишається: `Refresh()` після вибору операції перебудує список, бо `op != shownOp`.)

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~OperationLogTests|FullyQualifiedName~LogPanelTests|FullyQualifiedName~ConsolePageTests|FullyQualifiedName~MainWindowTests"`
Expected: PASS (наявні тести журналу й консолі теж зелені).

- [ ] **Step 6: Commit**

```bash
git add OperationLog.cs LogPanel.cs tests/RowPeek.Tests/OperationLogTests.cs tests/RowPeek.Tests/LogPanelTests.cs
git commit -m "feat: log panel appends entries incrementally; cap operation title and summary"
```

---

### Task 2: Потоковий розбір `SqlScriptReader`

**Files:**
- Create: `SqlScriptReader.cs`
- Test: `tests/RowPeek.Tests/SqlScriptReaderTests.cs`

**Interfaces:**
- Consumes: `Engine` (`Profile.cs`).
- Produces:
  - `enum SqlStatementKind { Sql, Copy, Meta }` — `Copy`: PostgreSQL `COPY … FROM stdin`, після якого йдуть рядки даних; `Meta`: рядок psql-команди (`\connect db`, `\restrict key`).
  - `record SqlStatement(string Text, long Line, SqlStatementKind Kind = SqlStatementKind.Sql)` — текст без роздільника, без коментарів (крім виконуваних MySQL `/*! … */`, `/*M! … */`, `/*+ … */`), обрізаний; `Line` — рядок файлу, де починається перший значущий символ (з 1).
  - `sealed class SqlScriptReader(Stream stream, Engine engine, bool leaveOpen = false) : IDisposable`:
    - `Task<SqlStatement?> NextAsync(CancellationToken token)` — наступна команда або `null` в кінці. Непрочитані рядки `COPY` пропускає сам.
    - `Task<string?> NextCopyLineAsync(CancellationToken token)` — після `Copy`: наступний рядок даних (без `\n`/`\r\n`) або `null` на `\.`/кінці файлу.
    - `long Line` — поточний рядок.
    - `static Stream OpenFile(string path, out CountingStream raw)` — відкриває файл (`.gz` розпаковує потоком); `raw.Count` — прочитані байти файлу (для `.gz` — стиснуті).
  - `sealed class CountingStream(Stream inner) : Stream` — лише читання, `long Count`, `Length` = `inner.Length`.

Правила розбору за рушієм:

| Конструкція | MySQL | PostgreSQL | SQLite |
|---|---|---|---|
| `'…'` | `\x` — екранування, `''` | `''`; `E'…'` — ще й `\x` | `''` |
| `"…"` | рядок, `\x`, `""` | ідентифікатор, `""` | ідентифікатор, `""` |
| `` `…` `` | ідентифікатор, ` `` ` | — | — |
| `[…]` | — | — | ідентифікатор |
| `-- ` | коментар, якщо після `--` пробіл/таб/кінець рядка | завжди коментар | завжди коментар |
| `#` | коментар до кінця рядка | — | — |
| `/* */` | коментар; `/*!`, `/*M!`, `/*+` — код | коментар, вкладений | коментар |
| `$$`, `$tag$` | — | рядок | — |
| `DELIMITER x` на початку рядка між командами | змінює роздільник | — | — |
| `\cmd` на початку рядка між командами | — | `Meta` | — |
| `CREATE TRIGGER … BEGIN …; END;` | (через `DELIMITER`) | — | `;` усередині тіла не завершує команду |

- [ ] **Step 1: Write the failing tests**

Створити `tests/RowPeek.Tests/SqlScriptReaderTests.cs`:

```csharp
using System.IO.Compression;
using System.Text;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class SqlScriptReaderTests
{
    internal static async Task<List<SqlStatement>> Parse(string sql, Engine engine)
    {
        using var reader = new SqlScriptReader(new MemoryStream(Encoding.UTF8.GetBytes(sql)), engine);
        var result = new List<SqlStatement>();
        while (await reader.NextAsync(default) is { } s) result.Add(s);
        return result;
    }

    private static async Task<List<string>> Texts(string sql, Engine engine) => (await Parse(sql, engine)).Select(s => s.Text).ToList();

    [Fact]
    public async Task Splits_statements_and_records_their_first_line()
    {
        var list = await Parse("-- header\n\nSELECT 1;\n\n  INSERT INTO t\n  VALUES (2);;\n;\n", Engine.MySQL);
        Assert.Equal(["SELECT 1", "INSERT INTO t\n  VALUES (2)"], list.Select(s => s.Text));
        Assert.Equal([3L, 5L], list.Select(s => s.Line));
    }

    [Fact]
    public async Task Last_statement_without_delimiter_is_returned()
    {
        Assert.Equal(["SELECT 1", "SELECT 2"], await Texts("SELECT 1; SELECT 2", Engine.PostgreSQL));
    }

    [Fact]
    public async Task MySql_strings_use_backslash_escapes()
    {
        Assert.Equal(["INSERT INTO t VALUES ('it\\'s; ok', \"a\\\"b;\", 'x''y;')", "SELECT `a;b`, `c``;d`"],
            await Texts("INSERT INTO t VALUES ('it\\'s; ok', \"a\\\"b;\", 'x''y;'); SELECT `a;b`, `c``;d`;", Engine.MySQL));
    }

    [Fact]
    public async Task PostgreSql_backslash_is_literal_except_in_E_strings()
    {
        Assert.Equal(["SELECT 'C:\\'", "SELECT E'a\\'b;'", "SELECT \"we;ird\"\"name\""],
            await Texts("SELECT 'C:\\'; SELECT E'a\\'b;'; SELECT \"we;ird\"\"name\";", Engine.PostgreSQL));
    }

    [Fact]
    public async Task Comments_are_dropped_per_engine()
    {
        Assert.Equal(["SELECT 1", "SELECT 1--1", "SELECT  2"],
            await Texts("SELECT 1; -- c;\n# c;\nSELECT 1--1; SELECT /* ; */ 2;", Engine.MySQL));
        Assert.Equal(["SELECT 5 # 3", "SELECT  4"],
            await Texts("SELECT 5 # 3; SELECT /* a /* nested ; */ b; */ 4;", Engine.PostgreSQL));
    }

    [Fact]
    public async Task MySql_executable_comments_are_kept_as_code()
    {
        Assert.Equal(["/*!40101 SET NAMES utf8mb4 */", "/*M!100616 SET NOTE_VERBOSITY=1 */", "SELECT /*+ NO_INDEX(t) */ 1"],
            await Texts("/*!40101 SET NAMES utf8mb4 */;\n/*M!100616 SET NOTE_VERBOSITY=1 */;\nSELECT /*+ NO_INDEX(t) */ 1;", Engine.MySQL));
    }

    [Fact]
    public async Task Delimiter_command_changes_the_delimiter()
    {
        string sql = "DELIMITER ;;\nCREATE TRIGGER tr BEFORE INSERT ON t FOR EACH ROW BEGIN SET NEW.a = 1; SET NEW.b = 2; END ;;\nDELIMITER ;\nSELECT 1;\n";
        var list = await Parse(sql, Engine.MySQL);
        Assert.Equal(2, list.Count);
        Assert.Equal("CREATE TRIGGER tr BEFORE INSERT ON t FOR EACH ROW BEGIN SET NEW.a = 1; SET NEW.b = 2; END", list[0].Text);
        Assert.Equal(2, list[0].Line);
        Assert.Equal(("SELECT 1", 4L), (list[1].Text, list[1].Line));
    }

    [Fact]
    public async Task Dollar_quotes_hide_delimiters_but_parameters_do_not()
    {
        string fn = "CREATE FUNCTION f() RETURNS int AS $body$ BEGIN RETURN $$;$$::int; END; $body$ LANGUAGE plpgsql";
        Assert.Equal([fn, "SELECT $1", "SELECT a$b$c"], await Texts(fn + "; SELECT $1; SELECT a$b$c;", Engine.PostgreSQL));
    }

    [Fact]
    public async Task Copy_data_is_streamed_line_by_line()
    {
        string sql = "SET x = 1;\nCOPY public.t (a, b) FROM stdin;\n1\tone\n2\t\\N\n\\.\nSELECT 2;\n";
        using var reader = new SqlScriptReader(new MemoryStream(Encoding.UTF8.GetBytes(sql)), Engine.PostgreSQL);
        Assert.Equal("SET x = 1", (await reader.NextAsync(default))!.Text);
        var copy = (await reader.NextAsync(default))!;
        Assert.Equal((SqlStatementKind.Copy, "COPY public.t (a, b) FROM stdin", 2L), (copy.Kind, copy.Text, copy.Line));
        Assert.Equal("1\tone", await reader.NextCopyLineAsync(default));
        Assert.Equal("2\t\\N", await reader.NextCopyLineAsync(default));
        Assert.Null(await reader.NextCopyLineAsync(default));
        var next = (await reader.NextAsync(default))!;
        Assert.Equal(("SELECT 2", 6L), (next.Text, next.Line));
    }

    [Fact]
    public async Task Unread_copy_data_is_skipped()
    {
        var list = await Parse("COPY t FROM stdin;\n1;x\n2\n\\.\nSELECT 3;", Engine.PostgreSQL);
        Assert.Equal(["COPY t FROM stdin", "SELECT 3"], list.Select(s => s.Text));
    }

    [Fact]
    public async Task Psql_meta_commands_are_their_own_statements()
    {
        var list = await Parse("\\restrict abc\nSELECT 1;\n\\connect other\nSELECT 2;\n", Engine.PostgreSQL);
        Assert.Equal([SqlStatementKind.Meta, SqlStatementKind.Sql, SqlStatementKind.Meta, SqlStatementKind.Sql], list.Select(s => s.Kind));
        Assert.Equal(["\\restrict abc", "SELECT 1", "\\connect other", "SELECT 2"], list.Select(s => s.Text));
    }

    [Fact]
    public async Task Sqlite_trigger_bodies_and_bracket_names_stay_whole()
    {
        string trigger = "CREATE TRIGGER tr AFTER INSERT ON [my;table] BEGIN UPDATE t SET a = 1; DELETE FROM u; END";
        Assert.Equal([trigger, "SELECT [a;b]"], await Texts(trigger + ";\nSELECT [a;b];", Engine.SQLite));
    }

    [Fact]
    public async Task Byte_order_mark_is_skipped()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("SELECT 'ї';")).ToArray();
        using var reader = new SqlScriptReader(new MemoryStream(bytes), Engine.MySQL);
        Assert.Equal("SELECT 'ї'", (await reader.NextAsync(default))!.Text);
    }

    [Fact]
    public async Task Statements_larger_than_the_buffer_are_whole()
    {
        string big = new string('a', 3_000_000) + ";" + new string('b', 1000);
        var list = await Parse($"INSERT INTO t VALUES ('{big}');\nSELECT 1;", Engine.MySQL);
        Assert.Equal(2, list.Count);
        Assert.Equal(big.Length + 25, list[0].Text.Length);
        Assert.Equal(2, list[1].Line);
    }

    [Fact]
    public async Task Unterminated_string_ends_with_the_file()
    {
        Assert.Equal(["SELECT 'open; still"], await Texts("SELECT 'open; still", Engine.MySQL));
    }

    [Fact]
    public async Task Gzip_files_are_read_and_compressed_bytes_counted()
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql.gz");
        try
        {
            using (var gz = new GZipStream(File.Create(file), CompressionLevel.Optimal))
                gz.Write(Encoding.UTF8.GetBytes("SELECT 1;\nSELECT 2;\n"));
            using var stream = SqlScriptReader.OpenFile(file, out var raw);
            using var reader = new SqlScriptReader(stream, Engine.SQLite);
            Assert.Equal("SELECT 1", (await reader.NextAsync(default))!.Text);
            Assert.Equal("SELECT 2", (await reader.NextAsync(default))!.Text);
            Assert.Null(await reader.NextAsync(default));
            Assert.Equal(new FileInfo(file).Length, raw.Count);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Cancellation_stops_reading()
    {
        using var reader = new SqlScriptReader(new SyntheticDump(64L << 20), Engine.MySQL);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { while (await reader.NextAsync(cts.Token) != null) { } });
    }

    /// Memory stays flat however large the input: only the current statement is kept.
    [Fact]
    public async Task Memory_does_not_grow_with_the_input()
    {
        long size = Environment.GetEnvironmentVariable("ROWPEEK_LONG") == "1" ? 2L << 30 : 256L << 20;
        using var reader = new SqlScriptReader(new SyntheticDump(size), Engine.MySQL);
        long baseline = GC.GetTotalMemory(true), peak = 0, count = 0;
        while (await reader.NextAsync(default) is { } s)
            if (++count % 200_000 == 0) peak = Math.Max(peak, GC.GetTotalMemory(true) - baseline);
        Assert.True(count > 1_000_000, $"only {count} statements");
        Assert.True(peak < 32L << 20, $"retained {peak >> 20} MB");
    }

    /// Endless "INSERT …;" lines generated on the fly, so the test needs no disk space.
    internal sealed class SyntheticDump(long size) : Stream
    {
        private static readonly byte[] Chunk = Encoding.UTF8.GetBytes("INSERT INTO `t` VALUES (1,'abc;def'),(2,'x\\'y -- z');\n");
        private long produced;
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, size - produced);
            for (int i = 0; i < n; i++) buffer[offset + i] = Chunk[(produced + i) % Chunk.Length];
            produced += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => size;
        public override long Position { get => produced; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~SqlScriptReaderTests`
Expected: помилка компіляції (`SqlScriptReader` не існує).

- [ ] **Step 3: Implement `SqlScriptReader.cs`**

```csharp
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

internal enum SqlStatementKind { Sql, Copy, Meta }

/// One statement of a script: text without the delimiter and comments, the line it starts on, and its kind.
internal sealed record SqlStatement(string Text, long Line, SqlStatementKind Kind = SqlStatementKind.Sql);

/// Splits an SQL script into statements while streaming it; only the current statement is held in memory.
internal sealed partial class SqlScriptReader(Stream stream, Engine engine, bool leaveOpen = false) : IDisposable
{
    private const int BufferSize = 1 << 20, Lookahead = 128;
    private readonly TextReader reader = new StreamReader(stream, new UTF8Encoding(false), true, BufferSize, leaveOpen);
    private readonly char[] buf = new char[BufferSize];
    private int pos, len;
    private bool eof, copying, lineStart = true;
    private string delimiter = ";";

    public long Line { get; private set; } = 1;

    public void Dispose() => reader.Dispose();

    public static Stream OpenFile(string path, out CountingStream raw)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        raw = new CountingStream(file);
        return path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(raw, CompressionMode.Decompress) : raw;
    }

    [GeneratedRegex(@"^COPY\s.*\sFROM\s+STDIN\b", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CopyFromStdin();
    [GeneratedRegex(@"^CREATE\s+(?:TEMP\s+|TEMPORARY\s+)?TRIGGER\b", RegexOptions.IgnoreCase)]
    private static partial Regex TriggerStart();
    [GeneratedRegex(@"\bEND\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TriggerEnd();

    public async Task<SqlStatement?> NextAsync(CancellationToken token)
    {
        while (copying) await NextCopyLineAsync(token);
        var sb = new StringBuilder();
        bool code = false;
        long start = Line;
        void Mark() { if (!code) { code = true; start = Line; } }

        while (await Fill(token))
        {
            char c = buf[pos];
            if (lineStart && !code)
            {
                if (engine == Engine.MySQL && MatchesWord("DELIMITER"))
                {
                    string line = (await ReadLine(token))!.Trim();
                    string arg = line.Length > 9 ? line[9..].Trim() : "";
                    if (arg.Length > 0) delimiter = arg;
                    sb.Clear();
                    continue;
                }
                if (engine == Engine.PostgreSQL && c == '\\')
                {
                    long at = Line;
                    return new SqlStatement((await ReadLine(token))!.Trim(), at, SqlStatementKind.Meta);
                }
            }
            if (Matches(delimiter) && !(engine == Engine.SQLite && code && InsideTrigger(sb)))
            {
                pos += delimiter.Length;
                lineStart = false;
                if (!code) { sb.Clear(); continue; }
                string text = sb.ToString().Trim();
                if (engine == Engine.PostgreSQL && CopyFromStdin().IsMatch(text))
                {
                    await ReadLine(token); // the rest of the COPY line; data starts on the next one
                    copying = true;
                    return new SqlStatement(text, start, SqlStatementKind.Copy);
                }
                return new SqlStatement(text, start);
            }
            switch (c)
            {
                case '\'':
                    Mark();
                    await Quoted(sb, '\'', engine == Engine.MySQL || IsEString(sb), token);
                    continue;
                case '"':
                    Mark();
                    await Quoted(sb, '"', engine == Engine.MySQL, token);
                    continue;
                case '`' when engine == Engine.MySQL:
                    Mark();
                    await Quoted(sb, '`', false, token);
                    continue;
                case '[' when engine == Engine.SQLite:
                    Mark();
                    await Until(sb, "]", token);
                    continue;
                case '-' when At(1) == '-' && (engine != Engine.MySQL || At(2) is '\0' or ' ' or '\t' or '\r' or '\n'):
                case '#' when engine == Engine.MySQL:
                    while (await Fill(token) && buf[pos] != '\n') Take(null);
                    continue;
                case '/' when At(1) == '*':
                    if (engine == Engine.MySQL && (At(2) is '!' or '+' || At(2) == 'M' && At(3) == '!'))
                    {
                        Mark();
                        await Until(sb, "*/", token);
                        continue;
                    }
                    await SkipBlockComment(token);
                    if (sb.Length > 0 && !char.IsWhiteSpace(sb[^1])) sb.Append(' ');
                    continue;
                case '$' when engine == Engine.PostgreSQL && DollarTag(sb) is { } tag:
                    Mark();
                    for (int i = 0; i < tag.Length; i++) Take(sb);
                    await Until(sb, tag, token, openTaken: true);
                    continue;
            }
            if (!char.IsWhiteSpace(c)) Mark();
            Take(sb);
        }
        return code ? new SqlStatement(sb.ToString().Trim(), start) : null;
    }

    public async Task<string?> NextCopyLineAsync(CancellationToken token)
    {
        if (!copying) return null;
        string? line = await ReadLine(token);
        if (line == null || line == "\\.") { copying = false; return null; }
        return line;
    }

    /// Keeps at least Lookahead chars buffered unless the input ends; false when nothing is left.
    private async ValueTask<bool> Fill(CancellationToken token)
    {
        if (len - pos >= Lookahead || eof) return pos < len;
        token.ThrowIfCancellationRequested();
        if (pos > 0)
        {
            Array.Copy(buf, pos, buf, 0, len - pos);
            len -= pos;
            pos = 0;
        }
        while (!eof && len < Lookahead)
        {
            int n = await reader.ReadAsync(buf.AsMemory(len), token);
            if (n == 0) eof = true; else len += n;
        }
        return pos < len;
    }

    private char At(int k) => pos + k < len ? buf[pos + k] : '\0';

    private bool Matches(string s)
    {
        if (pos + s.Length > len) return false;
        for (int i = 0; i < s.Length; i++) if (buf[pos + i] != s[i]) return false;
        return true;
    }

    private bool MatchesWord(string upper)
    {
        if (pos + upper.Length > len) return false;
        for (int i = 0; i < upper.Length; i++) if (char.ToUpperInvariant(buf[pos + i]) != upper[i]) return false;
        char next = At(upper.Length);
        return next == '\0' || char.IsWhiteSpace(next);
    }

    /// Moves past one char, appending it to <paramref name="sb"/> unless null; tracks lines and line starts.
    private void Take(StringBuilder? sb)
    {
        char c = buf[pos++];
        if (c == '\n') { Line++; lineStart = true; }
        else if (c is not (' ' or '\t' or '\r')) lineStart = false;
        sb?.Append(c);
    }

    private async Task<string?> ReadLine(CancellationToken token)
    {
        if (!await Fill(token)) return null;
        var sb = new StringBuilder();
        while (await Fill(token))
        {
            char c = buf[pos++];
            if (c == '\n') { Line++; lineStart = true; break; }
            sb.Append(c);
        }
        if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
        return sb.ToString();
    }

    private async Task Quoted(StringBuilder sb, char quote, bool backslash, CancellationToken token)
    {
        Take(sb);
        while (await Fill(token))
        {
            char c = buf[pos];
            if (backslash && c == '\\')
            {
                Take(sb);
                if (await Fill(token)) Take(sb);
                continue;
            }
            Take(sb);
            if (c != quote) continue;
            if (At(0) == quote) { Take(sb); continue; }
            return;
        }
    }

    /// Copies up to and including <paramref name="end"/>; the opening char is taken first unless already taken.
    private async Task Until(StringBuilder sb, string end, CancellationToken token, bool openTaken = false)
    {
        if (!openTaken) Take(sb);
        while (await Fill(token))
        {
            if (Matches(end))
            {
                for (int i = 0; i < end.Length; i++) Take(sb);
                return;
            }
            Take(sb);
        }
    }

    /// Drops a block comment; PostgreSQL comments nest.
    private async Task SkipBlockComment(CancellationToken token)
    {
        int depth = 0;
        while (await Fill(token))
        {
            if (At(0) == '/' && At(1) == '*') { depth++; Take(null); Take(null); continue; }
            if (At(0) == '*' && At(1) == '/')
            {
                Take(null); Take(null);
                if (--depth == 0 || engine != Engine.PostgreSQL) return;
                continue;
            }
            Take(null);
        }
    }

    /// "$$" or "$tag$" opening a PostgreSQL dollar-quoted string; null for "$1" or a "$" inside an identifier.
    private string? DollarTag(StringBuilder sb)
    {
        if (sb.Length > 0 && (char.IsLetterOrDigit(sb[^1]) || sb[^1] is '_' or '$')) return null;
        int i = 1;
        while (i < Lookahead && pos + i < len && (char.IsLetterOrDigit(buf[pos + i]) || buf[pos + i] == '_')) i++;
        if (pos + i >= len || buf[pos + i] != '$') return null;
        if (i > 1 && char.IsDigit(buf[pos + 1])) return null;
        return new string(buf, pos, i + 1);
    }

    private static bool IsEString(StringBuilder sb) =>
        sb.Length > 0 && sb[^1] is 'E' or 'e' && (sb.Length == 1 || !(char.IsLetterOrDigit(sb[^2]) || sb[^2] == '_'));

    /// SQLite: inside "CREATE TRIGGER … BEGIN … END" a ';' does not end the statement until END.
    private static bool InsideTrigger(StringBuilder sb)
    {
        int i = 0;
        while (i < sb.Length && char.IsWhiteSpace(sb[i])) i++;
        if (i >= sb.Length || char.ToUpperInvariant(sb[i]) != 'C') return false;
        string text = sb.ToString();
        return TriggerStart().IsMatch(text.TrimStart()) && !TriggerEnd().IsMatch(text);
    }
}

/// Read-only stream wrapper that counts the bytes read from the underlying stream (progress of a file import).
internal sealed class CountingStream(Stream inner) : Stream
{
    private long count;
    public long Count => Interlocked.Read(ref count);

    public override int Read(byte[] buffer, int offset, int length)
    {
        int n = inner.Read(buffer, offset, length);
        Interlocked.Add(ref count, n);
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        int n = await inner.ReadAsync(buffer, token);
        Interlocked.Add(ref count, n);
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int length, CancellationToken token) =>
        ReadAsync(buffer.AsMemory(offset, length), token).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => Count; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int length) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
```

Нюанси, які треба зберегти:
- `MatchesWord("DELIMITER")` і `\` перевіряються лише на початку рядка і лише коли поточна команда ще не має коду.
- Коментар `--`/`#` видаляється до `\n`, сам `\n` лишається (лічильник рядків і `lineStart`).
- У `Fill` скасування перевіряється лише при дозаповненні буфера (раз на ~1 МБ), щоб швидкий шлях лишався синхронним.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~SqlScriptReaderTests`
Expected: PASS. Тест пам'яті на 256 МБ має триває кілька секунд; якщо понад 30 с — профілювати `Fill`/`Take`, а не зменшувати розмір.

- [ ] **Step 5: Commit**

```bash
git add SqlScriptReader.cs tests/RowPeek.Tests/SqlScriptReaderTests.cs
git commit -m "feat: streaming SQL script reader for MySQL, PostgreSQL and SQLite dumps"
```

---

### Task 3: Класифікація команд дампу (`DumpSql`) і з'єднання для масових операцій

**Files:**
- Create: `DumpSql.cs`
- Modify: `Profile.cs` (`CreateConnection`)
- Test: `tests/RowPeek.Tests/DumpSqlTests.cs`, `tests/RowPeek.Tests/ProfileTests.cs`

**Interfaces:**
- Consumes: `SqlStatement`, `SqlStatementKind`, `SqlScriptReader.OpenFile`, `SqlScriptReader` (Task 2); `SchemaOps.SchemaComparer(Engine)`.
- Produces:
  - `record DumpTarget(string? Schema, string Table, int Start, int Length)` з `string Display` (`schema.table` або `table`); `Start`/`Length` — місце назви в `SqlStatement.Text`.
  - `record DumpTableStats(string Table, long Statements, long Rows)` — `Table` = `DumpTarget.Display`; `Rows` — рядки `COPY` (для `INSERT` 0).
  - `static class DumpSql`:
    - `bool IsUse(SqlStatement s)` — MySQL `USE …`.
    - `bool IsConnect(SqlStatement s)` — psql `\c`/`\connect`.
    - `DumpTarget? Target(SqlStatement s, Engine engine)` — таблиця, у яку пише `INSERT`/`REPLACE`/`INSERT OR …`/`COPY … FROM stdin`; незакавичені назви PostgreSQL зводяться до нижнього регістру.
    - `string Retarget(SqlStatement s, DumpTarget t, string qualifiedName)` — той самий текст з іншою назвою таблиці.
    - `Task<List<DumpTableStats>> Scan(string path, Engine engine, Action<double>? progress, CancellationToken token)` — таблиці з даними в порядку першої появи; `progress` отримує частку 0–1 прочитаних байтів.
  - `Profile.CreateConnection(bool bulk = false)`; при `bulk`: MySQL `AllowUserVariables = true`, `DefaultCommandTimeout = 0`; PostgreSQL `CommandTimeout = 0`; SQLite `Pooling = false`, `DefaultTimeout = 0`.

- [ ] **Step 1: Write the failing tests**

Створити `tests/RowPeek.Tests/DumpSqlTests.cs`:

```csharp
using System.Text;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpSqlTests
{
    private static SqlStatement S(string text, SqlStatementKind kind = SqlStatementKind.Sql) => new(text, 1, kind);

    [Theory]
    [InlineData("INSERT INTO `rqw_users` (`id`) VALUES (1)", null, "rqw_users")]
    [InlineData("INSERT IGNORE INTO `db`.`t` VALUES (1)", "db", "t")]
    [InlineData("insert low_priority ignore into t values (1)", null, "t")]
    [InlineData("REPLACE INTO `a``b` VALUES (1)", null, "a`b")]
    [InlineData("INSERT t VALUES (1)", null, "t")]
    public void MySql_insert_targets(string sql, string? schema, string table)
    {
        var t = DumpSql.Target(S(sql), Engine.MySQL)!;
        Assert.Equal((schema, table), (t.Schema, t.Table));
    }

    [Fact]
    public void PostgreSql_targets_fold_unquoted_names()
    {
        var copy = DumpSql.Target(S("COPY Public.\"Order Items\" (a, b) FROM stdin", SqlStatementKind.Copy), Engine.PostgreSQL)!;
        Assert.Equal(("public", "Order Items"), (copy.Schema, copy.Table));
        Assert.Equal("public.Order Items", copy.Display);
        Assert.Equal("users", DumpSql.Target(S("INSERT INTO Users VALUES (1)"), Engine.PostgreSQL)!.Table);
    }

    [Fact]
    public void Sqlite_insert_or_and_brackets()
    {
        Assert.Equal("my t", DumpSql.Target(S("INSERT OR REPLACE INTO [my t] VALUES (1)"), Engine.SQLite)!.Table);
        Assert.Equal("x", DumpSql.Target(S("INSERT OR IGNORE INTO \"x\" VALUES (1)"), Engine.SQLite)!.Table);
    }

    [Theory]
    [InlineData("CREATE TABLE t (a int)")]
    [InlineData("SELECT * FROM t")]
    [InlineData("COPY t TO '/tmp/x'")]
    [InlineData("DELETE FROM t")]
    public void Other_statements_have_no_target(string sql) => Assert.Null(DumpSql.Target(S(sql), Engine.PostgreSQL));

    [Fact]
    public void Retarget_replaces_only_the_table_name()
    {
        var s = S("INSERT INTO `old`.`src` (`a`) VALUES ('src')");
        var t = DumpSql.Target(s, Engine.MySQL)!;
        Assert.Equal("INSERT INTO `db`.`dst` (`a`) VALUES ('src')", DumpSql.Retarget(s, t, "`db`.`dst`"));
    }

    [Fact]
    public void Use_and_connect_are_recognised()
    {
        Assert.True(DumpSql.IsUse(S("USE `shop`")));
        Assert.True(DumpSql.IsUse(S("use\nshop")));
        Assert.False(DumpSql.IsUse(S("USER_DEFINED()")));
        Assert.True(DumpSql.IsConnect(S("\\connect shop", SqlStatementKind.Meta)));
        Assert.True(DumpSql.IsConnect(S("\\c shop", SqlStatementKind.Meta)));
        Assert.False(DumpSql.IsConnect(S("\\restrict key", SqlStatementKind.Meta)));
    }

    [Fact]
    public async Task Scan_lists_tables_with_data_in_order()
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        try
        {
            File.WriteAllText(file, string.Join("\n",
                "CREATE TABLE b (x int);",
                "INSERT INTO b VALUES (1);",
                "INSERT INTO a VALUES (1);",
                "INSERT INTO B VALUES (2),(3);",
                "COPY a FROM stdin;",
                "1",
                "2",
                "\\.",
                ""), new UTF8Encoding(false));
            var progress = new List<double>();
            var mysql = await DumpSql.Scan(file, Engine.MySQL, progress.Add, default);
            Assert.Equal([("b", 2L, 0L), ("a", 1L, 0L)], mysql.Select(t => (t.Table, t.Statements, t.Rows)));
            Assert.Equal(1.0, progress[^1]);
            var pg = await DumpSql.Scan(file, Engine.PostgreSQL, null, default);
            Assert.Equal([("b", 2L, 0L), ("a", 2L, 2L)], pg.Select(t => (t.Table, t.Statements, t.Rows)));
        }
        finally { File.Delete(file); }
    }
}
```

У тесті `Scan` MySQL-розбір бачить `COPY a FROM stdin` як звичайну команду (`Kind = Sql`), тож `Target` повертає `null`, а рядки даних стають ще однією командою без цілі; PostgreSQL бачить `Copy` і рахує 2 рядки.

Додати в `tests/RowPeek.Tests/ProfileTests.cs` (з `using MySqlConnector; using Npgsql; using Microsoft.Data.Sqlite;`, якщо їх ще немає):

```csharp
    [Fact]
    public void Bulk_connections_allow_user_variables_and_no_timeouts()
    {
        var my = new Profile(Guid.NewGuid(), "m", Engine.MySQL, "h", 3306, "u", "d", false);
        var normal = new MySqlConnectionStringBuilder(my.CreateConnection().ConnectionString);
        var bulk = new MySqlConnectionStringBuilder(my.CreateConnection(bulk: true).ConnectionString);
        Assert.False(normal.AllowUserVariables);
        Assert.True(bulk.AllowUserVariables);
        Assert.Equal(0u, bulk.DefaultCommandTimeout);

        var pg = new Profile(Guid.NewGuid(), "p", Engine.PostgreSQL, "h", 5432, "u", "d", false);
        Assert.Equal(0, new NpgsqlConnectionStringBuilder(pg.CreateConnection(bulk: true).ConnectionString).CommandTimeout);

        var lite = new Profile(Guid.NewGuid(), "s", Engine.SQLite, "", 0, "", "x.db", false);
        var sqlite = new SqliteConnectionStringBuilder(lite.CreateConnection(bulk: true).ConnectionString);
        Assert.False(sqlite.Pooling);
        Assert.Equal(0, sqlite.DefaultTimeout);
    }
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~DumpSqlTests|FullyQualifiedName~ProfileTests"`
Expected: помилка компіляції.

- [ ] **Step 3: Implement `DumpSql.cs`**

```csharp
using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

/// The table an INSERT/COPY statement writes into; Start/Length locate the name inside the statement text.
internal sealed record DumpTarget(string? Schema, string Table, int Start, int Length)
{
    public string Display => Schema == null ? Table : $"{Schema}.{Table}";
}

/// A table that has data in a dump: statements writing into it and, for COPY, data rows.
internal sealed record DumpTableStats(string Table, long Statements, long Rows);

internal static partial class DumpSql
{
    [GeneratedRegex(@"^USE\s", RegexOptions.IgnoreCase)]
    private static partial Regex Use();
    [GeneratedRegex(@"^\\c(?:onnect)?(?:\s|$)")]
    private static partial Regex Connect();
    [GeneratedRegex(@"^(?:(?:INSERT|REPLACE)(?:\s+(?:LOW_PRIORITY|DELAYED|HIGH_PRIORITY|IGNORE|OR\s+(?:ROLLBACK|ABORT|REPLACE|FAIL|IGNORE)))*\s+(?:INTO\s+)?|COPY\s+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex Head();

    public static bool IsUse(SqlStatement s) => s.Kind == SqlStatementKind.Sql && Use().IsMatch(s.Text);

    public static bool IsConnect(SqlStatement s) => s.Kind == SqlStatementKind.Meta && Connect().IsMatch(s.Text);

    public static DumpTarget? Target(SqlStatement s, Engine engine)
    {
        if (s.Kind == SqlStatementKind.Meta) return null;
        bool copy = s.Text.StartsWith("COPY", StringComparison.OrdinalIgnoreCase);
        if (copy && s.Kind != SqlStatementKind.Copy) return null; // COPY … TO, or FROM a server file: no data in the dump
        var head = Head().Match(s.Text);
        if (!head.Success) return null;
        int i = head.Length, start = i;
        if (Identifier(s.Text, ref i, engine) is not { } first) return null;
        string? schema = null;
        string table = first;
        if (i < s.Text.Length && s.Text[i] == '.')
        {
            i++;
            if (Identifier(s.Text, ref i, engine) is not { } second) return null;
            schema = first;
            table = second;
        }
        return new DumpTarget(schema, table, start, i - start);
    }

    public static string Retarget(SqlStatement s, DumpTarget t, string qualifiedName) =>
        string.Concat(s.Text.AsSpan(0, t.Start), qualifiedName, s.Text.AsSpan(t.Start + t.Length));

    private static string? Identifier(string text, ref int i, Engine engine)
    {
        if (i >= text.Length) return null;
        char close = text[i] switch { '`' => '`', '"' => '"', '[' => ']', _ => '\0' };
        if (close != '\0')
        {
            var sb = new StringBuilder();
            for (int j = i + 1; j < text.Length; j++)
            {
                if (text[j] != close) { sb.Append(text[j]); continue; }
                if (close != ']' && j + 1 < text.Length && text[j + 1] == close) { sb.Append(close); j++; continue; }
                i = j + 1;
                return sb.ToString();
            }
            return null;
        }
        int k = i;
        while (k < text.Length && (char.IsLetterOrDigit(text[k]) || text[k] is '_' or '$')) k++;
        if (k == i) return null;
        string word = text[i..k];
        i = k;
        return engine == Engine.PostgreSQL ? word.ToLowerInvariant() : word;
    }

    public static async Task<List<DumpTableStats>> Scan(string path, Engine engine, Action<double>? progress, CancellationToken token)
    {
        long total = Math.Max(1, new FileInfo(path).Length);
        using var stream = SqlScriptReader.OpenFile(path, out var raw);
        using var reader = new SqlScriptReader(stream, engine);
        var stats = new Dictionary<string, (long Statements, long Rows)>(SchemaOps.SchemaComparer(engine));
        var order = new List<string>();
        long seen = 0;
        while (await reader.NextAsync(token) is { } s)
        {
            token.ThrowIfCancellationRequested();
            if (++seen % 256 == 0) progress?.Invoke(Math.Min(1, (double)raw.Count / total));
            if (Target(s, engine) is not { } t) continue;
            long rows = 0;
            if (s.Kind == SqlStatementKind.Copy)
                while (await reader.NextCopyLineAsync(token) != null) rows++;
            if (!stats.TryGetValue(t.Display, out var v)) order.Add(t.Display);
            stats[t.Display] = (v.Statements + 1, v.Rows + rows);
        }
        progress?.Invoke(1);
        return order.Select(k => new DumpTableStats(k, stats[k].Statements, stats[k].Rows)).ToList();
    }
}
```

- [ ] **Step 4: Implement `Profile.CreateConnection(bool bulk = false)`**

Змінити сигнатуру й додати гілки `bulk`, решту залишити як є:

```csharp
    /// <paramref name="bulk"/>: a connection for dump import/export — no command timeout, MySQL user variables allowed.
    public DbConnection CreateConnection(bool bulk = false)
    {
        if (Engine == Engine.SQLite)
            return new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Database, Mode = SqliteOpenMode.ReadWrite,
                Pooling = !bulk, DefaultTimeout = bulk ? 0 : 30
            }.ToString());

        if (Engine == Engine.MySQL)
        {
            var options = new MySqlConnectionStringBuilder { /* наявні поля без змін */ };
            if (bulk)
            {
                options.AllowUserVariables = true; // dumps use SET @OLD_…=@@…
                options.DefaultCommandTimeout = 0;
            }
            if (Remote) options.SslMode = VerifyServer ? MySqlSslMode.VerifyFull : MySqlSslMode.Required;
            return new MySqlConnection(options.ConnectionString);
        }

        var pg = new NpgsqlConnectionStringBuilder { /* наявні поля без змін */ };
        if (bulk) pg.CommandTimeout = 0;
        // … решта без змін …
    }
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~DumpSqlTests|FullyQualifiedName~ProfileTests"`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add DumpSql.cs Profile.cs tests/RowPeek.Tests/DumpSqlTests.cs tests/RowPeek.Tests/ProfileTests.cs
git commit -m "feat: classify dump statements, scan tables with data, bulk connections"
```

---

### Task 4: Виконавець імпорту `DumpImporter`

**Files:**
- Create: `DumpImporter.cs`
- Modify: `Locales/uk.json`
- Test: `tests/RowPeek.Tests/DumpImporterTests.cs`, `tests/RowPeek.Tests/EngineTests.cs`

**Interfaces:**
- Consumes: `SqlScriptReader`, `SqlStatement`, `DumpSql`, `DumpTarget`, `Profile.CreateConnection(bulk)` (Tasks 2–3); `LogOperation` (`Statement`, `Error`, `Add`, `Report`, `Summary`); `SchemaOps.Name`, `SchemaOps.SameSchema`; `Profile.Quote`; `TableName`.
- Produces:
  - `enum ImportMode { Full, DataOnly }`
  - `record ImportOptions(ImportMode Mode = ImportMode.Full, string? Schema = null, bool IgnoreUse = true, bool ContinueOnError = false, bool DisableForeignKeys = true, bool WriteLogFile = false, string? SourceTable = null, TableName? TargetTable = null)` — `SourceTable` = `DumpTableStats.Table`.
  - `record ImportResult(long Executed, long Skipped, long Failed)`
  - `sealed class DumpImporter(Profile profile, DbConnection db, LogOperation op)`:
    - `Task<ImportResult> Run(string path, ImportOptions options, CancellationToken token)` — кидає першу помилку при `ContinueOnError = false`, `OperationCanceledException` при «Стоп»; перевірка ключів повертається завжди.
    - `static string LogFileFor(string dump)` → `dump + ".log"`.
    - `internal Action<long>? AfterStatement { get; init; }` — хук тестів: викликається після кожної команди з кількістю виконаних.
    - `internal static string? Hint(Exception ex)` — підказка для `max_allowed_packet` і нульових дат.
    - `internal static string Duration(TimeSpan t)` — `m:ss` або `h:mm:ss`.

Поведінка:
1. Режим `Full` і `Schema != null`: MySQL `USE <schema>`, PostgreSQL `SET search_path TO <schema>`; SQLite нічого (повний дамп іде в основну базу з'єднання).
2. `DisableForeignKeys`: MySQL `SET FOREIGN_KEY_CHECKS=0` → наприкінці `=1`; PostgreSQL `SET session_replication_role = replica` (якщо сервер відмовив — попередження, імпорт іде далі) → `SET session_replication_role = DEFAULT`; SQLite читає `PRAGMA foreign_keys`, ставить `OFF` і наприкінці повертає попереднє значення. Повернення — у `finally` з `CancellationToken.None`; помилка повернення — попередження, не виняток.
3. Команди: `Meta` пропускаються (лічильник «пропущено»; для `\connect` при вимкненому `IgnoreUse` — попередження з номером рядка); `USE` при `IgnoreUse` пропускається; у режимі `DataOnly` виконуються лише `INSERT`/`COPY` у `SourceTable` (порівняння через `SchemaOps.SameSchema`) з назвою, заміненою на `SchemaOps.Name(profile, TargetTable)`; решта — «пропущено».
4. `COPY … FROM stdin` (лише PostgreSQL): `NpgsqlConnection.BeginTextImportAsync(sql)`, рядки з `NextCopyLineAsync` пишуться з `\n`; кількість рядків — `Rows` у журналі.
5. Кожна виконана команда — `op.Statement(sql, duration, rows, line)`; помилка — `op.Error(message + hint, sql, line)`.
6. Прогрес раз на 250 мс через `op.Report(fraction, …)`; наприкінці (і після помилки/«Стоп») — підсумок `op.Report(1, "{0:N0} executed · {1:N0} skipped · {2:N0} errors in {3}")`.
7. `WriteLogFile`: `<дамп>.log` (UTF-8 без BOM), рядок на кожну виконану команду й помилку.

- [ ] **Step 1: Write the failing tests**

Створити `tests/RowPeek.Tests/DumpImporterTests.cs`:

```csharp
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpImporterTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("rowpeek-import-").FullName;
    private readonly Profile profile;
    private readonly SqliteConnection db;

    public DumpImporterTests()
    {
        string file = Path.Combine(dir, "target.db");
        using (var create = new SqliteConnection($"Data Source={file};Pooling=False")) create.Open();
        profile = new Profile(Guid.NewGuid(), "t", Engine.SQLite, "", 0, "", file, false);
        db = (SqliteConnection)profile.CreateConnection(bulk: true);
        db.Open();
    }

    public void Dispose()
    {
        db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(dir, true);
    }

    private string Dump(string sql, string name = "dump.sql")
    {
        string file = Path.Combine(dir, name);
        File.WriteAllText(file, sql, new UTF8Encoding(false));
        return file;
    }

    private string Scalar(string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "<null>";
    }

    private static LogOperation Op() => new OperationLog().Start("import", "t");

    [Fact]
    public async Task Full_import_runs_every_statement_and_logs_lines()
    {
        var op = Op();
        var result = await new DumpImporter(profile, db, op).Run(Dump(
            "-- comment\nCREATE TABLE a (id INTEGER PRIMARY KEY, name TEXT);\nINSERT INTO a VALUES (1, 'x;y'), (2, 'it''s');\n"),
            new ImportOptions(), default);
        Assert.Equal(new ImportResult(2, 0, 0), result);
        Assert.Equal("2", Scalar("SELECT count(*) FROM a"));
        Assert.Equal([2L, 3L], op.Entries().Where(e => e.Kind == LogKind.Statement && e.Line != null).Select(e => e.Line!.Value));
        Assert.Contains("2", op.Summary);
    }

    [Fact]
    public async Task Stop_on_error_reports_the_line_and_stops()
    {
        var op = Op();
        string file = Dump("CREATE TABLE a (id INTEGER);\nINSERT INTO missing VALUES (1);\nINSERT INTO a VALUES (1);\n");
        await Assert.ThrowsAsync<SqliteException>(() => new DumpImporter(profile, db, op).Run(file, new ImportOptions(), default));
        Assert.Equal("0", Scalar("SELECT count(*) FROM a"));
        var error = Assert.Single(op.Entries(), e => e.Kind == LogKind.Error);
        Assert.Equal(2, error.Line);
        Assert.Contains("missing", error.Text);
    }

    [Fact]
    public async Task Continue_on_error_runs_the_rest()
    {
        var result = await new DumpImporter(profile, db, Op()).Run(
            Dump("CREATE TABLE a (id INTEGER);\nINSERT INTO missing VALUES (1);\nINSERT INTO a VALUES (1);\n"),
            new ImportOptions(ContinueOnError: true), default);
        Assert.Equal(new ImportResult(2, 0, 1), result);
        Assert.Equal("1", Scalar("SELECT count(*) FROM a"));
    }

    [Fact]
    public async Task Data_only_moves_one_table_into_an_existing_table()
    {
        Scalar("CREATE TABLE target (id INTEGER, name TEXT)");
        var result = await new DumpImporter(profile, db, Op()).Run(Dump(
            "CREATE TABLE src (id INTEGER, name TEXT);\nINSERT INTO src VALUES (1, 'one');\nINSERT INTO other VALUES (9, 'nine');\nINSERT INTO \"SRC\" VALUES (2, 'two');\n"),
            new ImportOptions(ImportMode.DataOnly, SourceTable: "src", TargetTable: new TableName("main", "target")), default);
        Assert.Equal(new ImportResult(2, 2, 0), result);
        Assert.Equal("one,two", Scalar("SELECT group_concat(name, ',') FROM (SELECT name FROM target ORDER BY id)"));
        Assert.Equal("0", Scalar("SELECT count(*) FROM sqlite_schema WHERE name = 'src'"));
    }

    [Fact]
    public async Task Foreign_key_checks_are_restored_after_import()
    {
        Scalar("PRAGMA foreign_keys=ON");
        await new DumpImporter(profile, db, Op()).Run(Dump(
            "CREATE TABLE parent (id INTEGER PRIMARY KEY);\nCREATE TABLE child (pid INTEGER REFERENCES parent(id));\nINSERT INTO child VALUES (7);\n"),
            new ImportOptions(DisableForeignKeys: true), default);
        Assert.Equal("1", Scalar("PRAGMA foreign_keys"));
        Assert.Equal("1", Scalar("SELECT count(*) FROM child"));
    }

    [Fact]
    public async Task Stop_cancels_and_still_restores_foreign_keys()
    {
        Scalar("PRAGMA foreign_keys=ON");
        var sql = new StringBuilder("CREATE TABLE a (id INTEGER);\n");
        for (int i = 0; i < 100; i++) sql.Append($"INSERT INTO a VALUES ({i});\n");
        using var cts = new CancellationTokenSource();
        var importer = new DumpImporter(profile, db, Op()) { AfterStatement = n => { if (n == 3) cts.Cancel(); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importer.Run(Dump(sql.ToString()), new ImportOptions(), cts.Token));
        Assert.Equal("2", Scalar("SELECT count(*) FROM a"));
        Assert.Equal("1", Scalar("PRAGMA foreign_keys"));
    }

    [Fact]
    public async Task Log_file_is_written_next_to_the_dump()
    {
        string file = Dump("CREATE TABLE a (id INTEGER);\nINSERT INTO nope VALUES (1);\n");
        await new DumpImporter(profile, db, Op()).Run(file, new ImportOptions(ContinueOnError: true, WriteLogFile: true), default);
        string[] lines = File.ReadAllLines(DumpImporter.LogFileFor(file));
        Assert.Contains(lines, l => l.Contains("line 1") && l.Contains("CREATE TABLE a"));
        Assert.Contains(lines, l => l.Contains("line 2") && l.Contains("ERROR") && l.Contains("nope"));
    }

    [Fact]
    public async Task Gzip_dumps_are_imported()
    {
        string file = Path.Combine(dir, "dump.sql.gz");
        using (var gz = new GZipStream(File.Create(file), CompressionLevel.Fastest))
            gz.Write(Encoding.UTF8.GetBytes("CREATE TABLE z (v TEXT);\nINSERT INTO z VALUES ('ok');\n"));
        await new DumpImporter(profile, db, Op()).Run(file, new ImportOptions(), default);
        Assert.Equal("ok", Scalar("SELECT v FROM z"));
    }

    [Fact]
    public void Hints_explain_common_mysql_failures()
    {
        Assert.Contains("max_allowed_packet", DumpImporter.Hint(new Exception("Got a packet bigger than 'max_allowed_packet' bytes")));
        Assert.Null(DumpImporter.Hint(new Exception("syntax error")));
    }
}
```

Додати в `tests/RowPeek.Tests/EngineTests.cs` (наявні `Server`, `Scratch`, `EngineTheory`). Якщо в `Server` немає `Scalar` — додати поруч з `Exec`:

```csharp
        public object? Scalar(string sql)
        {
            using var cmd = Admin.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }
```

```csharp
    [EngineTheory]
    [InlineData("mysql")]
    [InlineData("pg")]
    public async Task Dump_import_handles_engine_syntax(string engine)
    {
        using var server = new Server(engine);
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        string[] lines = server.MySql
            ? [
                "/*!40101 SET @OLD_CHARACTER_SET_CLIENT=@@CHARACTER_SET_CLIENT */;",
                "/*!40101 SET NAMES utf8mb4 */;",
                "USE `somewhere_else`;",
                "CREATE TABLE `parent` (`id` int PRIMARY KEY);",
                "CREATE TABLE `child` (`pid` int, `note` text, FOREIGN KEY (`pid`) REFERENCES `parent` (`id`));",
                "INSERT INTO `child` VALUES (1, 'it\\'s; fine');",
                "DELIMITER ;;",
                "CREATE TRIGGER `child_note` BEFORE INSERT ON `child` FOR EACH ROW BEGIN SET NEW.note = UPPER(NEW.note); SET NEW.pid = NEW.pid; END ;;",
                "DELIMITER ;",
                "INSERT INTO `parent` VALUES (1);"
            ]
            : [
                "\\restrict abc",
                "SELECT pg_catalog.set_config('search_path', 'rowpeek_check', false);",
                "CREATE TABLE parent (id int PRIMARY KEY);",
                "CREATE TABLE child (pid int REFERENCES parent (id), note text);",
                "CREATE FUNCTION shout(t text) RETURNS text AS $$ BEGIN RETURN upper(t); END; $$ LANGUAGE plpgsql;",
                "COPY child (pid, note) FROM stdin;",
                "1\tit's; fine",
                "1\t\\N",
                "\\.",
                "INSERT INTO parent VALUES (1);",
                "\\unrestrict abc"
            ];
        File.WriteAllText(file, string.Join("\n", lines) + "\n");
        try
        {
            var op = new OperationLog().Start("import", "t");
            using var bulk = server.Profile.CreateConnection(bulk: true);
            await bulk.OpenAsync();
            var result = await new DumpImporter(server.Profile, bulk, op)
                .Run(file, new ImportOptions(Schema: Scratch, DisableForeignKeys: true), default);
            Assert.Equal(0, result.Failed);
            Assert.Equal(server.MySql ? 1L : 2L, Convert.ToInt64(server.Scalar($"SELECT count(*) FROM {server.Table("child")}")));
            Assert.Contains(op.Entries(), e => e.Text.StartsWith(server.MySql ? "CREATE TRIGGER" : "CREATE FUNCTION"));
        }
        finally { File.Delete(file); }
    }
```

(З'єднання `bulk` потрібне: дамп MySQL містить `@OLD_…`, і звичайне з'єднання MySqlConnector відмовить.)

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~DumpImporterTests`
Expected: помилка компіляції (`DumpImporter` не існує).

- [ ] **Step 3: Implement `DumpImporter.cs`**

```csharp
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using MySqlConnector;
using Npgsql;

namespace RowPeek;

internal enum ImportMode { Full, DataOnly }

internal sealed record ImportOptions(ImportMode Mode = ImportMode.Full, string? Schema = null, bool IgnoreUse = true,
    bool ContinueOnError = false, bool DisableForeignKeys = true, bool WriteLogFile = false,
    string? SourceTable = null, TableName? TargetTable = null);

internal sealed record ImportResult(long Executed, long Skipped, long Failed);

/// Runs an SQL dump on its own connection, statement by statement, logging each one. No Avalonia here: it runs in Task.Run.
internal sealed class DumpImporter(Profile profile, DbConnection db, LogOperation op)
{
    internal Action<long>? AfterStatement { get; init; }
    private long executed, skipped, failed;
    private TextWriter? file;

    public static string LogFileFor(string dump) => dump + ".log";

    public async Task<ImportResult> Run(string path, ImportOptions o, CancellationToken token)
    {
        if (o.Mode == ImportMode.DataOnly && (o.SourceTable == null || o.TargetTable == null))
            throw new ArgumentException("Data-only import needs a source and a target table.", nameof(o));
        long total = Math.Max(1, new FileInfo(path).Length);
        string target = o.TargetTable is { } tt ? SchemaOps.Name(profile, tt) : "";
        var clock = Stopwatch.StartNew();
        var reported = TimeSpan.Zero;
        bool? keys = null;
        using var stream = SqlScriptReader.OpenFile(path, out var raw);
        using var reader = new SqlScriptReader(stream, profile.Engine);
        file = o.WriteLogFile ? new StreamWriter(LogFileFor(path), false, new UTF8Encoding(false)) : null;
        try
        {
            if (o.Mode == ImportMode.Full && o.Schema != null && profile.Engine != Engine.SQLite)
                await Exec(profile.Engine == Engine.MySQL ? $"USE {profile.Quote(o.Schema)}" : $"SET search_path TO {profile.Quote(o.Schema)}", null, token);
            if (o.DisableForeignKeys) keys = await KeysOff(token);
            while (await reader.NextAsync(token) is { } s)
            {
                token.ThrowIfCancellationRequested();
                if (clock.Elapsed - reported > TimeSpan.FromMilliseconds(250))
                {
                    reported = clock.Elapsed;
                    Progress(Math.Min(1, (double)raw.Count / total), clock.Elapsed);
                }
                if (s.Kind == SqlStatementKind.Meta)
                {
                    skipped++;
                    if (DumpSql.IsConnect(s) && !o.IgnoreUse)
                        op.Add(LogKind.Warning, Lang.T("Line {0}: psql command skipped: {1}", s.Line, s.Text));
                    continue;
                }
                if (o.IgnoreUse && DumpSql.IsUse(s)) { skipped++; continue; }
                string sql = s.Text;
                if (o.Mode == ImportMode.DataOnly)
                {
                    if (DumpSql.Target(s, profile.Engine) is not { } t || !SchemaOps.SameSchema(profile.Engine, t.Display, o.SourceTable!))
                    {
                        skipped++;
                        continue;
                    }
                    sql = DumpSql.Retarget(s, t, target);
                }
                try
                {
                    if (s.Kind == SqlStatementKind.Copy) await Copy(sql, reader, s.Line, token);
                    else await Exec(sql, s.Line, token);
                    executed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested)
                {
                    failed++;
                    string message = Hint(ex) is { } hint ? $"{ex.Message} {hint}" : ex.Message;
                    op.Error(message, sql, s.Line);
                    file?.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\tline {s.Line}\tERROR\t{LogOperation.OneLine(message, 1000)}\t{LogOperation.OneLine(sql, 1000)}");
                    if (!o.ContinueOnError) throw;
                }
                AfterStatement?.Invoke(executed);
            }
        }
        finally
        {
            if (keys is { } restore) await KeysOn(restore);
            op.Report(1, Lang.T("{0:N0} executed · {1:N0} skipped · {2:N0} errors in {3}", executed, skipped, failed, Duration(clock.Elapsed)));
            if (file != null) await file.DisposeAsync();
            file = null;
        }
        return new ImportResult(executed, skipped, failed);
    }

    private void Progress(double fraction, TimeSpan elapsed)
    {
        double rate = executed / Math.Max(0.001, elapsed.TotalSeconds);
        string left = fraction > 0.001 ? Duration(TimeSpan.FromSeconds(elapsed.TotalSeconds * (1 - fraction) / fraction)) : "…";
        op.Report(fraction, Lang.T("{0:P0} · {1:N0} executed · {2:N0} skipped · {3:N0} errors · {4:N0}/s · {5} left",
            fraction, executed, skipped, failed, rate, left));
    }

    internal static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    private async Task Exec(string sql, long? line, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        var clock = Stopwatch.StartNew();
        int rows = await cmd.ExecuteNonQueryAsync(token);
        op.Statement(sql, clock.Elapsed, rows >= 0 ? rows : null, line);
        file?.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\tline {line}\t{clock.ElapsedMilliseconds} ms\t{LogOperation.OneLine(sql, 1000)}");
    }

    private async Task Copy(string sql, SqlScriptReader reader, long line, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        long rows = 0;
        await using (var writer = await ((NpgsqlConnection)db).BeginTextImportAsync(sql, token))
        {
            while (await reader.NextCopyLineAsync(token) is { } data)
            {
                await writer.WriteAsync(data);
                await writer.WriteAsync('\n');
                rows++;
            }
        }
        op.Statement(sql, clock.Elapsed, rows, line);
        file?.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\tline {line}\t{clock.ElapsedMilliseconds} ms\t{LogOperation.OneLine(sql, 1000)} ({rows} rows)");
    }

    /// Turns foreign key checks off; returns what KeysOn needs, or null when nothing was changed.
    private async Task<bool?> KeysOff(CancellationToken token)
    {
        switch (profile.Engine)
        {
            case Engine.MySQL:
                await Exec("SET FOREIGN_KEY_CHECKS=0", null, token);
                return true;
            case Engine.SQLite:
                bool on;
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA foreign_keys";
                    on = Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) == 1;
                }
                await Exec("PRAGMA foreign_keys=OFF", null, token);
                return on;
            default:
                try
                {
                    await Exec("SET session_replication_role = replica", null, token);
                    return true;
                }
                catch (DbException ex)
                {
                    op.Add(LogKind.Warning, Lang.T("Foreign key checks stay on: {0}", ex.Message));
                    return null;
                }
        }
    }

    private async Task KeysOn(bool restore)
    {
        string sql = profile.Engine switch
        {
            Engine.MySQL => "SET FOREIGN_KEY_CHECKS=1",
            Engine.SQLite => restore ? "PRAGMA foreign_keys=ON" : "",
            _ => "SET session_replication_role = DEFAULT"
        };
        if (sql.Length == 0) return;
        try { await Exec(sql, null, CancellationToken.None); }
        catch (Exception ex) { op.Add(LogKind.Warning, Lang.T("Could not restore foreign key checks: {0}", ex.Message)); }
    }

    internal static string? Hint(Exception ex)
    {
        if (ex.Message.Contains("max_allowed_packet", StringComparison.OrdinalIgnoreCase) || ex is MySqlException { Number: 1153 })
            return Lang.T("Hint: raise max_allowed_packet on the server, for example SET GLOBAL max_allowed_packet = 1073741824, and run the import again.");
        if (ex is MySqlException && ex.Message.Contains("0000-00-00", StringComparison.Ordinal))
            return Lang.T("Hint: strict SQL mode rejects zero dates; add SET SQL_MODE = '' at the top of the file or relax the server's SQL mode.");
        return null;
    }
}
```

Якщо в MySqlConnector 3.0 код помилки сервера в `MySqlException` зветься не `Number`, використати відповідну властивість (код 1153 — `ER_NET_PACKET_TOO_LARGE`); перевірка за текстом лишається в будь-якому разі.

- [ ] **Step 4: Add translations**

У `Locales/uk.json`:

```json
  "Line {0}: psql command skipped: {1}": "Рядок {0}: команду psql пропущено: {1}",
  "{0:N0} executed · {1:N0} skipped · {2:N0} errors in {3}": "{0:N0} виконано · {1:N0} пропущено · {2:N0} помилок за {3}",
  "{0:P0} · {1:N0} executed · {2:N0} skipped · {3:N0} errors · {4:N0}/s · {5} left": "{0:P0} · {1:N0} виконано · {2:N0} пропущено · {3:N0} помилок · {4:N0}/с · лишилось {5}",
  "Foreign key checks stay on: {0}": "Перевірка зовнішніх ключів лишається увімкненою: {0}",
  "Could not restore foreign key checks: {0}": "Не вдалося повернути перевірку зовнішніх ключів: {0}",
  "Hint: raise max_allowed_packet on the server, for example SET GLOBAL max_allowed_packet = 1073741824, and run the import again.": "Підказка: збільште max_allowed_packet на сервері, наприклад SET GLOBAL max_allowed_packet = 1073741824, і запустіть імпорт знову.",
  "Hint: strict SQL mode rejects zero dates; add SET SQL_MODE = '' at the top of the file or relax the server's SQL mode.": "Підказка: суворий режим SQL не приймає нульові дати; додайте SET SQL_MODE = '' на початок файлу або послабте режим SQL сервера."
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~DumpImporterTests|FullyQualifiedName~GuardTests"`
Expected: PASS.
Run (live, PowerShell): `$env:ROWPEEK_ENGINES='1'; dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~Dump_import_handles_engine_syntax`
Expected: PASS для mysql і pg.

- [ ] **Step 6: Commit**

```bash
git add DumpImporter.cs Locales/uk.json tests/RowPeek.Tests/DumpImporterTests.cs tests/RowPeek.Tests/EngineTests.cs
git commit -m "feat: dump importer with data-only mode, error policy, foreign key toggling and COPY"
```

---

### Task 5: Діалог «Виконати SQL-файл»

**Files:**
- Create: `DumpDialogs.cs` (поки лише `ImportRequest` і `ImportDialog`; `ExportDialog` додасть Task 11)
- Modify: `Locales/uk.json`
- Test: `tests/RowPeek.Tests/DumpDialogTests.cs`

**Interfaces:**
- Consumes: `ImportOptions`, `ImportMode` (Task 4); `DumpSql.Scan`, `DumpTableStats` (Task 3); `Dialogs.Shell`, `Dialogs.Action`; `SchemaOps.SchemaComparer`; `TableName`.
- Produces:
  - `record ImportRequest(string Path, ImportOptions Options)`
  - `sealed class ImportDialog(Profile p, IReadOnlyList<string> schemas, string? schema, IReadOnlyList<TableName> tables)` з internal-полями для тестів: `Window`, `file` (TextBox), `browse`, `full`, `dataOnly` (RadioButton), `schema` (ComboBox рядків), `ignoreUse`, `continueOnError`, `disableKeys`, `writeLog` (CheckBox), `scan` (Button), `scanStatus` (TextBlock), `source` (ComboBox `DumpTableStats`), `target` (ComboBox `TableName`), `ok`; `Task? ScanTask`; `ImportRequest? Request`; `Task<ImportRequest?> Show(Window owner)`.

Поведінка:
- Файл: поле + «Огляд…» (`OpenFilePickerAsync`, фільтри «SQL dumps» `*.sql;*.sql.gz;*.gz` і «All files» `*`). Зміна шляху скасовує сканування й очищає список таблиць.
- «Повний дамп» (типово): схема/база (`schema`, для SQLite одна позиція «main» і вимкнена), «Ігнорувати USE і \connect у файлі» (увімкнено).
- «Лише дані в наявну таблицю»: кнопка «Сканувати файл» → `DumpSql.Scan` у `Task.Run`, прогрес у `scanStatus` («Scanning… {0:P0}»), далі «{0:N0} tables with data» або «No table data found in this file.»; `source` — знайдені таблиці (текст «назва — N statements» або «назва — N rows» для `COPY`); `target` — таблиці підключення (`schema.table`), при виборі `source` автоматично обирається ціль з тією ж назвою таблиці (порівняння `SchemaComparer`).
- Спільні опції: «Продовжувати після помилок» (вимкнено), «Вимкнути перевірку зовнішніх ключів на час імпорту» (увімкнено), «Писати повний журнал у {file}.log» (вимкнено).
- `ok` («Виконати») увімкнений, коли `Request != null`. Закриття вікна скасовує сканування.

- [ ] **Step 1: Write the failing tests**

Створити `tests/RowPeek.Tests/DumpDialogTests.cs`:

```csharp
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Controls;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpDialogTests
{
    private static readonly Profile Pg = new(Guid.NewGuid(), "pg", Engine.PostgreSQL, "h", 5432, "u", "d", false);
    private static readonly Profile Lite = new(Guid.NewGuid(), "lite", Engine.SQLite, "", 0, "", "x.db", false);

    private static string TempDump(string sql)
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        File.WriteAllText(file, sql);
        return file;
    }

    [AvaloniaFact]
    public void Full_import_needs_a_file_and_carries_the_options()
    {
        var d = new ImportDialog(Pg, ["public", "sales"], "sales", []);
        Assert.False(d.ok.IsEnabled);
        Assert.Equal("sales", d.schema.SelectedItem);
        d.file.Text = "C:/dumps/shop.sql";
        d.continueOnError.IsChecked = true;
        d.writeLog.IsChecked = true;
        Assert.True(d.ok.IsEnabled);
        var r = d.Request!;
        Assert.Equal("C:/dumps/shop.sql", r.Path);
        Assert.Equal(new ImportOptions(ImportMode.Full, "sales", IgnoreUse: true, ContinueOnError: true, DisableForeignKeys: true, WriteLogFile: true), r.Options);
    }

    [AvaloniaFact]
    public void Sqlite_imports_into_main_only()
    {
        var d = new ImportDialog(Lite, ["main", "aux"], "aux", []);
        Assert.False(d.schema.IsEnabled);
        d.file.Text = "a.sql";
        Assert.Null(d.Request!.Options.Schema);
    }

    [AvaloniaFact]
    public async Task Data_only_needs_a_scanned_source_and_a_target()
    {
        string file = TempDump("INSERT INTO `orders` VALUES (1);\nINSERT INTO `items` VALUES (2);\n");
        try
        {
            var mysql = Pg with { Engine = Engine.MySQL };
            var d = new ImportDialog(mysql, ["shop"], "shop", [new TableName("shop", "Items"), new TableName("shop", "users")]);
            d.file.Text = file;
            d.dataOnly.IsChecked = true;
            Assert.False(d.ok.IsEnabled);
            d.scan.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await d.ScanTask!;
            Dispatcher.UIThread.RunJobs();
            var found = d.source.ItemsSource!.Cast<DumpTableStats>().Select(t => t.Table).ToList();
            Assert.Equal(["orders", "items"], found);
            d.source.SelectedIndex = 1;
            Assert.Equal(new TableName("shop", "Items"), d.target.SelectedItem);
            Assert.True(d.ok.IsEnabled);
            Assert.Equal(new ImportOptions(ImportMode.DataOnly, null, true, false, true, false, "items", new TableName("shop", "Items")), d.Request!.Options);

            d.file.Text = file + ".other";
            Assert.Empty(d.source.ItemsSource!.Cast<object>());
            Assert.False(d.ok.IsEnabled);
        }
        finally { File.Delete(file); }
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~DumpDialogTests`
Expected: помилка компіляції (`ImportDialog` не існує).

- [ ] **Step 3: Implement `DumpDialogs.cs`**

```csharp
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace RowPeek;

internal sealed record ImportRequest(string Path, ImportOptions Options);

/// "Run SQL file": a full dump into a schema, or the rows of one dumped table into an existing table.
internal sealed class ImportDialog
{
    private readonly Profile profile;
    private readonly IReadOnlyList<TableName> tables;
    private CancellationTokenSource? scanning;
    private bool scanBusy;
    internal readonly Window Window;
    internal readonly TextBox file = new();
    internal readonly Button browse = new() { Content = Lang.T("Browse…") };
    internal readonly RadioButton full = new() { GroupName = "mode", IsChecked = true, Content = Lang.T("Full dump") };
    internal readonly RadioButton dataOnly = new() { GroupName = "mode", Content = Lang.T("Only data, into an existing table") };
    internal readonly ComboBox schema = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly CheckBox ignoreUse = new() { IsChecked = true, Content = Lang.T("Ignore USE and \\connect in the file") };
    internal readonly CheckBox continueOnError = new() { Content = Lang.T("Continue after errors") };
    internal readonly CheckBox disableKeys = new() { IsChecked = true, Content = Lang.T("Turn off foreign key checks during the import") };
    internal readonly CheckBox writeLog = new();
    internal readonly Button scan = new() { Content = Lang.T("Scan file") };
    internal readonly TextBlock scanStatus = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };
    internal readonly ComboBox source = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    internal readonly ComboBox target = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel fullPanel = new() { Spacing = 8 }, dataPanel = new() { Spacing = 8 };
    internal readonly Button ok;
    internal Task? ScanTask { get; private set; }

    public ImportDialog(Profile p, IReadOnlyList<string> schemas, string? selected, IReadOnlyList<TableName> tables)
    {
        profile = p;
        this.tables = tables;
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = Lang.T("SQL file") });
        var row = new DockPanel();
        browse.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(file);
        body.Children.Add(row);
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { full, dataOnly } });

        bool sqlite = p.Engine == Engine.SQLite;
        schema.ItemsSource = sqlite ? new[] { "main" } : schemas;
        schema.SelectedIndex = sqlite ? 0 : Math.Max(0, schemas.ToList().FindIndex(s => selected != null && SchemaOps.SameSchema(p.Engine, s, selected)));
        schema.IsEnabled = !sqlite;
        fullPanel.Children.Add(new TextBlock { Text = Lang.T(p.Engine == Engine.MySQL ? "Database" : "Schema") });
        fullPanel.Children.Add(schema);
        fullPanel.Children.Add(ignoreUse);
        body.Children.Add(fullPanel);

        source.ItemTemplate = new FuncDataTemplate<DumpTableStats>((t, _) => new TextBlock
        {
            Text = t == null ? "" : t.Rows > 0 ? Lang.T("{0} — {1:N0} rows", t.Table, t.Rows) : Lang.T("{0} — {1:N0} statements", t.Table, t.Statements)
        });
        target.ItemsSource = tables;
        target.ItemTemplate = new FuncDataTemplate<TableName>((t, _) => new TextBlock { Text = t == null ? "" : $"{t.Schema}.{t.Table}" });
        dataPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { scan, scanStatus } });
        dataPanel.Children.Add(new TextBlock { Text = Lang.T("Table in the file") });
        dataPanel.Children.Add(source);
        dataPanel.Children.Add(new TextBlock { Text = Lang.T("Existing table to fill") });
        dataPanel.Children.Add(target);
        dataPanel.IsVisible = false;
        body.Children.Add(dataPanel);

        body.Children.Add(continueOnError);
        body.Children.Add(disableKeys);
        body.Children.Add(writeLog);

        ok = Dialogs.Action("Run", true);
        var cancel = Dialogs.Action("Cancel", false);
        Window = Dialogs.Shell(Lang.T("Run SQL file"), body, cancel, ok);
        Window.Width = 520;
        ok.Click += (_, _) => Window.Close(Request);
        cancel.Click += (_, _) => Window.Close(null);
        Window.Closed += (_, _) => scanning?.Cancel();
        browse.Click += async (_, _) =>
        {
            var picked = await Window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(Lang.T("SQL dumps")) { Patterns = ["*.sql", "*.sql.gz", "*.gz"] }, FilePickerFileTypes.All]
            });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) file.Text = path;
        };
        file.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            scanning?.Cancel();
            source.ItemsSource = Array.Empty<DumpTableStats>();
            scanStatus.Text = "";
            Update();
        };
        foreach (var mode in new[] { full, dataOnly }) mode.IsCheckedChanged += (_, _) => Update();
        foreach (var box in new[] { ignoreUse, continueOnError, disableKeys, writeLog }) box.IsCheckedChanged += (_, _) => Update();
        schema.SelectionChanged += (_, _) => Update();
        target.SelectionChanged += (_, _) => Update();
        source.SelectionChanged += (_, _) =>
        {
            if (source.SelectedItem is DumpTableStats s)
            {
                string name = s.Table.Contains('.') ? s.Table[(s.Table.LastIndexOf('.') + 1)..] : s.Table;
                target.SelectedItem = tables.FirstOrDefault(t => SchemaOps.SameSchema(p.Engine, t.Table, name)) ?? target.SelectedItem;
            }
            Update();
        };
        scan.Click += (_, _) => ScanTask = Scan();
        Update();
    }

    private string Path => file.Text?.Trim() ?? "";

    private async Task Scan()
    {
        scanning?.Cancel();
        var cts = scanning = new CancellationTokenSource();
        string path = Path;
        scanBusy = true;
        Update();
        scanStatus.Text = Lang.T("Scanning… {0:P0}", 0.0);
        scanStatus.Res(TextBlock.ForegroundProperty, "Text.Secondary");
        try
        {
            var found = await Task.Run(() => DumpSql.Scan(path, profile.Engine,
                f => Dispatcher.UIThread.Post(() => { if (!cts.IsCancellationRequested) scanStatus.Text = Lang.T("Scanning… {0:P0}", f); }),
                cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            source.ItemsSource = found;
            source.SelectedIndex = found.Count > 0 ? 0 : -1;
            scanStatus.Text = found.Count > 0 ? Lang.T("{0:N0} tables with data", found.Count) : Lang.T("No table data found in this file.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            scanStatus.Text = ex.Message;
            scanStatus.Res(TextBlock.ForegroundProperty, "Text.Error");
        }
        finally
        {
            scanBusy = false;
            Update();
        }
    }

    public ImportRequest? Request
    {
        get
        {
            if (Path.Length == 0) return null;
            bool keys = disableKeys.IsChecked == true, cont = continueOnError.IsChecked == true, log = writeLog.IsChecked == true;
            if (full.IsChecked == true)
                return new ImportRequest(Path, new ImportOptions(ImportMode.Full, profile.Engine == Engine.SQLite ? null : schema.SelectedItem as string,
                    ignoreUse.IsChecked == true, cont, keys, log));
            if (source.SelectedItem is not DumpTableStats s || target.SelectedItem is not TableName t) return null;
            return new ImportRequest(Path, new ImportOptions(ImportMode.DataOnly, null, true, cont, keys, log, s.Table, t));
        }
    }

    private void Update()
    {
        fullPanel.IsVisible = full.IsChecked == true;
        dataPanel.IsVisible = dataOnly.IsChecked == true;
        scan.IsEnabled = Path.Length > 0 && !scanBusy;
        writeLog.Content = Lang.T("Write the full log to {0}", System.IO.Path.GetFileName(DumpImporter.LogFileFor(Path.Length > 0 ? Path : "dump.sql")));
        ok.IsEnabled = Request != null;
    }

    public Task<ImportRequest?> Show(Window owner) => Window.ShowDialog<ImportRequest?>(owner);
}
```

Примітка: у тесті сканування `ScanTask` очікується без діалогового вікна — `Window` не показується, і цього досить, бо `Scan` не залежить від показу.

- [ ] **Step 4: Add translations**

У `Locales/uk.json`:

```json
  "Run SQL file": "Виконати SQL-файл",
  "SQL file": "SQL-файл",
  "SQL dumps": "SQL-дампи",
  "Full dump": "Повний дамп",
  "Only data, into an existing table": "Лише дані, у наявну таблицю",
  "Database": "База даних",
  "Schema": "Схема",
  "Ignore USE and \\connect in the file": "Ігнорувати USE і \\connect у файлі",
  "Continue after errors": "Продовжувати після помилок",
  "Turn off foreign key checks during the import": "Вимкнути перевірку зовнішніх ключів на час імпорту",
  "Write the full log to {0}": "Писати повний журнал у {0}",
  "Scan file": "Сканувати файл",
  "Scanning… {0:P0}": "Сканування… {0:P0}",
  "{0:N0} tables with data": "Таблиць з даними: {0:N0}",
  "No table data found in this file.": "У цьому файлі немає даних таблиць.",
  "Table in the file": "Таблиця у файлі",
  "Existing table to fill": "Наявна таблиця, яку заповнити",
  "{0} — {1:N0} rows": "{0} — {1:N0} рядків",
  "{0} — {1:N0} statements": "{0} — {1:N0} команд",
  "Run": "Виконати"
```

Перед додаванням перевірити, чи ключі `"Database"`, `"Schema"`, `"Run"`, `"Browse…"` уже є в `uk.json` (тоді не дублювати — JSON з повторним ключем ламає `GuardTests`).

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~DumpDialogTests|FullyQualifiedName~GuardTests"`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add DumpDialogs.cs Locales/uk.json tests/RowPeek.Tests/DumpDialogTests.cs
git commit -m "feat: run SQL file dialog with full and data-only modes and file scan"
```

---

### Task 6: Фонові операції та «Виконати SQL-файл…» у Провіднику

**Files:**
- Modify: `MainWindow.cs`
- Modify: `Locales/uk.json`
- Test: `tests/RowPeek.Tests/DumpExplorerTests.cs`

**Interfaces:**
- Consumes: `ImportDialog`, `ImportRequest` (Task 5); `DumpImporter` (Task 4); `Profile.CreateConnection(bulk)` (Task 3); наявні `Work`, `Catalog`, `RefreshTree`, `log`, `ContextMenuFor`, `UpdateChrome`, `SchemaOps.Attach`.
- Produces:
  - `Session.Jobs` — `List<CancellationTokenSource>` фонових операцій сесії (не впливає на `Busy`).
  - `internal async Task RunJob(Session s, string title, Func<LogOperation, DbConnection, CancellationToken, Task> action)` — запис у журналі, «Стоп» через `op.Stop`, окреме з'єднання (`OpenJobConnection`), `action` у `Task.Run`; стани `Succeeded`/`Failed`/`Cancelled` як у `Run`; винятків назовні не кидає (помилка — у журналі й рядку стану).
  - `internal async Task<DbConnection> OpenJobConnection(Session s, CancellationToken token)` — відкрите bulk-з'єднання; для SQLite ще й `ATTACH` усіх під'єднаних до сесії файлів під тими ж псевдонімами.
  - `internal async Task ImportFile(Session s, string? schema, Func<ImportDialog, Task<ImportRequest?>>? ask = null)` — завершується, коли імпорт закінчився; після нього оновлює дерево, якщо сесія відкрита й не зайнята.
  - `internal Func<Task<bool>>? confirmQuit` — хук тестів для питання при виході під час фонових операцій.
  - Пункт меню «Виконати SQL-файл…» на підключенні й на схемі (`open && idle`).

- [ ] **Step 1: Write the failing tests**

Створити `tests/RowPeek.Tests/DumpExplorerTests.cs`:

```csharp
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpExplorerTests
{
    internal static async Task<(MainWindow W, MainWindow.Session S)> Connected()
    {
        var w = new MainWindow();
        w.Show();
        var s = w.AddSession(MainWindowTests.FileDatabase());
        await w.Connect(s);
        Dispatcher.UIThread.RunJobs();
        return (w, s);
    }

    internal static List<string> Tables(MainWindow.Session s) => s.Node.Items.OfType<TreeViewItem>()
        .SelectMany(i => i.Items.OfType<TreeViewItem>()).Select(i => ((MainWindow.TableNode)i.Tag!).Table.Table).ToList();

    private static List<string> Menu(ContextMenu menu) => menu.Items.OfType<MenuItem>().Select(m => (string)m.Header!).ToList();

    [AvaloniaFact]
    public async Task Import_runs_in_the_background_and_refreshes_the_tree()
    {
        var (w, s) = await Connected();
        string dump = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql");
        File.WriteAllText(dump, "CREATE TABLE imported (id INTEGER);\nINSERT INTO imported VALUES (1), (2);\n");
        try
        {
            await w.ImportFile(s, "main", d => { d.file.Text = dump; return Task.FromResult(d.Request); });
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("imported", Tables(s));
            var op = w.log.Operations[^1];
            Assert.Equal(OperationState.Succeeded, op.State);
            Assert.Contains(Path.GetFileName(dump), op.Title);
            Assert.Empty(s.Jobs);
        }
        finally { w.Close(); File.Delete(dump); }
    }

    [AvaloniaFact]
    public async Task Jobs_leave_the_session_usable_and_can_be_stopped()
    {
        var (w, s) = await Connected();
        var started = new TaskCompletionSource();
        var job = w.RunJob(s, "slow", async (op, db, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        await started.Task;
        Assert.False(s.Busy);
        Assert.Single(s.Jobs);
        var op = w.log.Operations[^1];
        Assert.NotNull(op.Stop);
        op.Stop!();
        await job;
        Assert.Equal(OperationState.Cancelled, op.State);
        Assert.Empty(s.Jobs);
        w.Close();
    }

    [AvaloniaFact]
    public async Task Failed_jobs_are_logged_not_thrown()
    {
        var (w, s) = await Connected();
        await w.RunJob(s, "broken", (op, db, token) => throw new InvalidOperationException("boom"));
        var op = w.log.Operations[^1];
        Assert.Equal(OperationState.Failed, op.State);
        Assert.Contains(op.Entries(), e => e.Kind == LogKind.Error && e.Text.Contains("boom"));
        w.Close();
    }

    [AvaloniaFact]
    public async Task Sqlite_job_connections_see_attached_schemas()
    {
        var (w, s) = await Connected();
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        try
        {
            await w.CreateSchema(s, d => { d.name.Text = "spare"; d.file!.Text = file; return Task.FromResult(d.Sql); });
            using var db = await w.OpenJobConnection(s, default);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM pragma_database_list WHERE name = 'spare'";
            Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
        }
        finally
        {
            w.Close();
            SqliteConnection.ClearAllPools();
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Connection_and_schema_menus_offer_run_sql_file()
    {
        var (w, s) = await Connected();
        Assert.Contains(Lang.T("Run SQL file…"), Menu(w.ContextMenuFor(s.Node)));
        var schemaNode = s.Node.Items.OfType<TreeViewItem>().First(i => i.Tag is MainWindow.SchemaNode);
        Assert.Contains(Lang.T("Run SQL file…"), Menu(w.ContextMenuFor(schemaNode)));
        w.Close();
    }

    [AvaloniaFact]
    public async Task Closing_during_a_job_asks_and_then_stops_it()
    {
        var (w, s) = await Connected();
        var started = new TaskCompletionSource();
        var job = w.RunJob(s, "slow", async (op, db, token) => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); });
        await started.Task;
        w.confirmQuit = () => Task.FromResult(false);
        w.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.True(w.IsVisible);
        Assert.Single(s.Jobs);
        w.confirmQuit = () => Task.FromResult(true);
        w.Close();
        await job;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(OperationState.Cancelled, w.log.Operations[^1].State);
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~DumpExplorerTests`
Expected: помилка компіляції (`Jobs`, `RunJob`, `ImportFile`, `OpenJobConnection`, `confirmQuit` не існують).

- [ ] **Step 3: Implement in `MainWindow.cs`**

У `Session`:

```csharp
        /// Background imports/exports on their own connections; they do not make the session busy.
        public List<CancellationTokenSource> Jobs { get; } = [];
```

Поле й обробники закриття (замінити наявний `Closing`; додати `using Avalonia.Threading;`, якщо його немає):

```csharp
    internal Func<Task<bool>>? confirmQuit;
    private bool quitting;
```

```csharp
        Closing += async (_, e) =>
        {
            if (sessions.Any(s => Pending(s))) { e.Cancel = true; return; }
            if (quitting || !sessions.Any(s => s.Jobs.Count > 0)) return;
            e.Cancel = true;
            var ask = confirmQuit ?? (() => Dialogs.Confirm(this, Lang.T("Quit"),
                Lang.T("An import or export is still running. Stop it and quit?"), "Stop and quit", true));
            if (!await ask()) return;
            quitting = true;
            foreach (var job in sessions.SelectMany(s => s.Jobs).ToList()) job.Cancel();
            Dispatcher.UIThread.Post(Close); // not re-entrantly from inside Closing
        };
        Closed += (_, _) =>
        {
            foreach (var s in sessions)
            {
                s.Operation?.Cancel();
                foreach (var job in s.Jobs.ToList()) job.Cancel();
                s.Database?.Dispose();
            }
        };
```

Фонові операції (у розділі `// ---------- operations ----------`):

```csharp
    /// A long operation (import, export) on its own connection: logged with Stop, run off the UI thread, session stays usable.
    internal async Task RunJob(Session s, string title, Func<LogOperation, DbConnection, CancellationToken, Task> action)
    {
        var op = log.Start(title, s.Profile.Name);
        using var cts = new CancellationTokenSource();
        s.Jobs.Add(cts);
        op.Stop = cts.Cancel;
        UpdateChrome();
        try
        {
            using var db = await OpenJobConnection(s, cts.Token);
            await Task.Run(() => action(op, db, cts.Token), cts.Token);
            op.Finish(OperationState.Succeeded, op.Summary ?? Lang.T("Done"));
        }
        catch (Exception ex)
        {
            bool cancelled = cts.IsCancellationRequested || ex is OperationCanceledException;
            if (cancelled) op.Add(LogKind.Warning, Lang.T("Cancelled"));
            else if (op.Errors == 0) op.Error(ex.Message);
            op.Finish(cancelled ? OperationState.Cancelled : OperationState.Failed,
                cancelled ? Lang.T("Cancelled") : LogOperation.OneLine(ex.Message, 500));
            string message = ex.Message;
            s.Status = () => $"{s.Profile.Name} · {title} · {(cancelled ? Lang.T("Cancelled") : message)}";
            s.StatusTone = cancelled ? "Text.Warning" : "Text.Error";
        }
        finally
        {
            s.Jobs.Remove(cts);
            UpdateChrome();
        }
    }

    /// A fresh bulk connection with the session's settings; SQLite also gets the session's attached files.
    internal async Task<DbConnection> OpenJobConnection(Session s, CancellationToken token)
    {
        var attached = new List<(string Name, string File)>();
        if (s.Profile.Engine == Engine.SQLite && s.Database is { } main)
        {
            using var list = main.CreateCommand();
            list.CommandText = "SELECT name, file FROM pragma_database_list WHERE name NOT IN ('main', 'temp') AND file <> ''";
            using var reader = await list.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) attached.Add((reader.GetString(0), reader.GetString(1)));
        }
        var db = s.Profile.CreateConnection(bulk: true);
        try
        {
            await db.OpenAsync(token);
            foreach (var (name, file) in attached)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = SchemaOps.Attach(s.Profile, file, name);
                await cmd.ExecuteNonQueryAsync(token);
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }
```

Імпорт:

```csharp
    internal async Task ImportFile(Session s, string? schema, Func<ImportDialog, Task<ImportRequest?>>? ask = null)
    {
        if (s.Database == null || s.Busy) return;
        List<string>? schemas = null;
        List<TableName>? tables = null;
        await Work(s, async token => (schemas, tables) = await Catalog(s, token));
        if (schemas == null || tables == null) return;
        var dialog = new ImportDialog(s.Profile, schemas, schema ?? DefaultSchema(s, schemas), tables);
        var request = await (ask ?? (d => d.Show(this)))(dialog);
        if (request == null) return;
        await RunJob(s, Lang.T("Import {0}", Path.GetFileName(request.Path)), async (op, db, token) =>
        {
            await new DumpImporter(s.Profile, db, op).Run(request.Path, request.Options, token);
            op.Add(LogKind.Success, Lang.T("Done"));
        });
        if (s.Database != null && !s.Busy) await RefreshTree(s);
    }

    private static string? DefaultSchema(Session s, List<string> schemas) => s.Profile.Engine switch
    {
        Engine.SQLite => "main",
        Engine.MySQL when s.Profile.Database.Length > 0 => s.Profile.Database,
        Engine.PostgreSQL when schemas.Contains("public") => "public",
        _ => schemas.FirstOrDefault()
    };
```

Меню в `ContextMenuFor`: у гілці `SchemaNode` після «Нова схема…»:

```csharp
            Add("Run SQL file…", () => ImportFile(s, n.Schema), open && idle);
```

і в гілці підключення після `Add(NewSchemaKey(s), …)`:

```csharp
        Add("Run SQL file…", () => ImportFile(s, null), open && idle);
```

`Edit` і `Delete` профілю на початку, після наявних перевірок:

```csharp
        if (s != null && s.Jobs.Count > 0) { Warn(s, Lang.T("Wait for the import or export to finish.")); return; }
```

(у `Delete` — `if (s.Jobs.Count > 0) …`), де `Warn` — новий маленький помічник:

```csharp
    private void Warn(Session s, string message)
    {
        s.Status = () => $"{s.Profile.Name} · {message}";
        s.StatusTone = "Text.Warning";
        UpdateChrome();
    }
```

- [ ] **Step 4: Add translations**

```json
  "Run SQL file…": "Виконати SQL-файл…",
  "Import {0}": "Імпорт {0}",
  "Quit": "Вихід",
  "An import or export is still running. Stop it and quit?": "Імпорт або експорт ще триває. Зупинити й вийти?",
  "Stop and quit": "Зупинити й вийти",
  "Wait for the import or export to finish.": "Дочекайтеся завершення імпорту або експорту."
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~DumpExplorerTests|FullyQualifiedName~MainWindowTests|FullyQualifiedName~ObjectExplorerTests|FullyQualifiedName~GuardTests"`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add MainWindow.cs Locales/uk.json tests/RowPeek.Tests/DumpExplorerTests.cs
git commit -m "feat: background jobs on their own connection; run SQL file from the explorer"
```

---

### Task 7: Значення і пакети `INSERT` (`SqlLiteral`, `InsertBatch`)

**Files:**
- Create: `SqlLiteral.cs`
- Test: `tests/RowPeek.Tests/SqlLiteralTests.cs`

**Interfaces:**
- Consumes: `Engine`, `Profile.Quote`.
- Produces:
  - `enum InsertStyle { Plain, IgnoreDuplicates }`
  - `static class SqlLiteral`:
    - `string Format(Engine engine, object? value)` — значення з `DbDataReader.GetValue` (MySQL, SQLite) → SQL-літерал.
    - `string Text(Engine engine, string s)` — рядок у лапках з екрануванням рушія.
    - `string Hex(Engine engine, byte[] bytes)` — MySQL `0x…` (порожній — `''`), PostgreSQL `'\x…'::bytea`, SQLite `X'…'`.
    - `string Postgres(string? text, bool numeric)` — значення PostgreSQL, прочитане як `::text`: `NULL`, число як є (коли `numeric` і текст — звичайне число), інакше рядок у лапках (сервер сам приведе його до типу колонки).
  - `sealed class InsertBatch(string head, string tail, int maxRows = 1000, int maxChars = 1 << 20)`:
    - `string? Add(IReadOnlyList<string> values)` — повертає готову команду (`head\n(…),\n(…)tail;\n`), коли пакет заповнився за рядками або розміром; інакше `null`.
    - `string? Flush()` — залишок або `null`.
    - `static string Head(Profile p, string table, IEnumerable<string> columns, InsertStyle style, bool overriding)` — `INSERT [IGNORE|OR IGNORE] INTO table (cols) [OVERRIDING SYSTEM VALUE] VALUES`; `table` уже закавичена.
    - `static string Tail(Profile p, InsertStyle style)` — `" ON CONFLICT DO NOTHING"` для PostgreSQL з `IgnoreDuplicates`, інакше `""`.

Правила значень: `NULL`; цілі й `decimal` — інваріантно; `double`/`float` — `"R"` інваріантно, NaN/±∞ — PostgreSQL `'NaN'`/`'Infinity'`/`'-Infinity'`, інші — `NULL`; `bool` — PostgreSQL `TRUE`/`FALSE`, інші `1`/`0`; рядки — MySQL з екрануванням `\\ \' \0 \n \r \Z`, інші — подвоєна `'`; `DateTime` — `'yyyy-MM-dd HH:mm:ss[.ffffff]'` (дробова частина без хвостових нулів); `DateTimeOffset` — те саме зі зсувом `+hh:mm`; `DateOnly` — `'yyyy-MM-dd'`; `TimeSpan`/`TimeOnly` — `'[-]H:mm:ss[.ffffff]'` (години можуть бути > 24, як у MySQL `TIME`); `Guid` — рядок; `MySqlDateTime` — коректна дата як `DateTime`, нульова — `'0000-00-00 00:00:00'` як є; `MySqlDecimal` — `ToString()`; `MySqlGeometry` — `Hex(Value)`; решта — `Text(Convert.ToString(value, Invariant))`.

- [ ] **Step 1: Write the failing tests**

Створити `tests/RowPeek.Tests/SqlLiteralTests.cs`:

```csharp
using System.Globalization;
using MySqlConnector;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class SqlLiteralTests
{
    private static readonly Profile My = new(Guid.NewGuid(), "m", Engine.MySQL, "h", 3306, "u", "d", false);
    private static readonly Profile Pg = My with { Engine = Engine.PostgreSQL };
    private static readonly Profile Lite = My with { Engine = Engine.SQLite };

    [Fact]
    public void Numbers_are_culture_invariant()
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("uk-UA");
        try
        {
            Assert.Equal("NULL", SqlLiteral.Format(Engine.MySQL, DBNull.Value));
            Assert.Equal("NULL", SqlLiteral.Format(Engine.SQLite, null));
            Assert.Equal("-42", SqlLiteral.Format(Engine.MySQL, -42L));
            Assert.Equal("18446744073709551615", SqlLiteral.Format(Engine.MySQL, ulong.MaxValue));
            Assert.Equal("1234.5", SqlLiteral.Format(Engine.MySQL, 1234.5m));
            Assert.Equal("0.1", SqlLiteral.Format(Engine.SQLite, 0.1));
            Assert.Equal("1.5", SqlLiteral.Format(Engine.MySQL, 1.5f));
            Assert.Equal("NULL", SqlLiteral.Format(Engine.MySQL, double.NaN));
            Assert.Equal("'NaN'", SqlLiteral.Format(Engine.PostgreSQL, double.NaN));
            Assert.Equal("'-Infinity'", SqlLiteral.Format(Engine.PostgreSQL, double.NegativeInfinity));
            Assert.Equal("1", SqlLiteral.Format(Engine.MySQL, true));
            Assert.Equal("FALSE", SqlLiteral.Format(Engine.PostgreSQL, false));
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void Strings_are_escaped_per_engine()
    {
        Assert.Equal("'it\\'s \\\\ \\n\\r\\0\\Z ok'", SqlLiteral.Format(Engine.MySQL, "it's \\ \n\r\0\x1a ok"));
        Assert.Equal("'it''s \\ x'", SqlLiteral.Format(Engine.PostgreSQL, "it's \\ x"));
        Assert.Equal("'Привіт 👋 ''q'''", SqlLiteral.Format(Engine.SQLite, "Привіт 👋 'q'"));
    }

    [Fact]
    public void Binary_values_are_hex()
    {
        byte[] bytes = [0, 1, 255];
        Assert.Equal("0x0001FF", SqlLiteral.Format(Engine.MySQL, bytes));
        Assert.Equal("''", SqlLiteral.Format(Engine.MySQL, Array.Empty<byte>()));
        Assert.Equal("'\\x0001FF'::bytea", SqlLiteral.Format(Engine.PostgreSQL, bytes));
        Assert.Equal("X'0001FF'", SqlLiteral.Format(Engine.SQLite, bytes));
    }

    [Fact]
    public void Dates_and_times_use_iso_text()
    {
        var at = new DateTime(2024, 1, 2, 3, 4, 5);
        Assert.Equal("'2024-01-02 03:04:05'", SqlLiteral.Format(Engine.MySQL, at));
        Assert.Equal("'2024-01-02 03:04:05.123456'", SqlLiteral.Format(Engine.MySQL, at.AddTicks(1_234_560)));
        Assert.Equal("'2024-01-02 03:04:05.5'", SqlLiteral.Format(Engine.SQLite, at.AddMilliseconds(500)));
        Assert.Equal("'2024-01-02 03:04:05+02:00'", SqlLiteral.Format(Engine.PostgreSQL, new DateTimeOffset(at, TimeSpan.FromHours(2))));
        Assert.Equal("'2024-01-02'", SqlLiteral.Format(Engine.MySQL, new DateOnly(2024, 1, 2)));
        Assert.Equal("'-26:30:00'", SqlLiteral.Format(Engine.MySQL, TimeSpan.FromHours(-26.5)));
        Assert.Equal("'838:59:59'", SqlLiteral.Format(Engine.MySQL, new TimeSpan(838, 59, 59)));
        Assert.Equal("'0000-00-00 00:00:00'", SqlLiteral.Format(Engine.MySQL, new MySqlDateTime(0, 0, 0, 0, 0, 0, 0)));
        Assert.Equal("'2024-01-02 03:04:05'", SqlLiteral.Format(Engine.MySQL, new MySqlDateTime(at)));
    }

    [Fact]
    public void Postgres_text_values_keep_numbers_bare()
    {
        Assert.Equal("NULL", SqlLiteral.Postgres(null, true));
        Assert.Equal("42", SqlLiteral.Postgres("42", true));
        Assert.Equal("-1.5e-3", SqlLiteral.Postgres("-1.5e-3", true));
        Assert.Equal("'NaN'", SqlLiteral.Postgres("NaN", true));
        Assert.Equal("'42'", SqlLiteral.Postgres("42", false));
        Assert.Equal("'{1,2}'", SqlLiteral.Postgres("{1,2}", false));
        Assert.Equal("'it''s'", SqlLiteral.Postgres("it's", false));
    }

    [Fact]
    public void Insert_heads_follow_the_engine_and_style()
    {
        Assert.Equal("INSERT IGNORE INTO `t` (`a`, `b c`) VALUES", InsertBatch.Head(My, "`t`", ["a", "b c"], InsertStyle.IgnoreDuplicates, false));
        Assert.Equal("INSERT OR IGNORE INTO \"t\" (\"a\") VALUES", InsertBatch.Head(Lite, "\"t\"", ["a"], InsertStyle.IgnoreDuplicates, false));
        Assert.Equal("INSERT INTO \"t\" (\"id\") OVERRIDING SYSTEM VALUE VALUES", InsertBatch.Head(Pg, "\"t\"", ["id"], InsertStyle.Plain, true));
        Assert.Equal(" ON CONFLICT DO NOTHING", InsertBatch.Tail(Pg, InsertStyle.IgnoreDuplicates));
        Assert.Equal("", InsertBatch.Tail(My, InsertStyle.IgnoreDuplicates));
    }

    [Fact]
    public void Batches_split_by_rows_and_size()
    {
        var batch = new InsertBatch("H", " T", maxRows: 2);
        Assert.Null(batch.Add(["1", "'a'"]));
        Assert.Equal("H\n(1, 'a'),\n(2, 'b') T;\n", batch.Add(["2", "'b'"]));
        Assert.Null(batch.Add(["3", "NULL"]));
        Assert.Equal("H\n(3, NULL) T;\n", batch.Flush());
        Assert.Null(batch.Flush());

        var small = new InsertBatch("H", "", maxRows: 1000, maxChars: 10);
        Assert.Equal("H\n('aaaaaaaaaaaa');\n", small.Add(["'aaaaaaaaaaaa'"]));
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~SqlLiteralTests`
Expected: помилка компіляції.

- [ ] **Step 3: Implement `SqlLiteral.cs`**

```csharp
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace RowPeek;

internal enum InsertStyle { Plain, IgnoreDuplicates }

/// Turns values read from a database into SQL literals that the same engine reads back unchanged.
internal static partial class SqlLiteral
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    [GeneratedRegex(@"^-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?$")]
    private static partial Regex PlainNumber();

    public static string Format(Engine engine, object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => engine == Engine.PostgreSQL ? (b ? "TRUE" : "FALSE") : (b ? "1" : "0"),
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToString(value, Invariant)!,
        decimal d => d.ToString(Invariant),
        double d => Floating(engine, d, d.ToString("R", Invariant)),
        float f => Floating(engine, f, f.ToString("R", Invariant)),
        string s => Text(engine, s),
        byte[] bytes => Hex(engine, bytes),
        DateTime dt => Text(engine, DateText(dt)),
        DateTimeOffset dto => Text(engine, DateText(dto.DateTime) + dto.ToString("zzz", Invariant)),
        DateOnly d => Text(engine, d.ToString("yyyy-MM-dd", Invariant)),
        TimeOnly t => Text(engine, TimeText(t.ToTimeSpan())),
        TimeSpan t => Text(engine, TimeText(t)),
        Guid g => Text(engine, g.ToString()),
        MySqlDateTime m => Text(engine, m.IsValidDateTime ? DateText(m.GetDateTime())
            : $"{m.Year:0000}-{m.Month:00}-{m.Day:00} {m.Hour:00}:{m.Minute:00}:{m.Second:00}"),
        MySqlDecimal m => m.ToString(),
        MySqlGeometry g => Hex(engine, g.Value),
        _ => Text(engine, Convert.ToString(value, Invariant) ?? "")
    };

    private static string Floating(Engine engine, double d, string text)
    {
        if (double.IsFinite(d)) return text;
        if (engine != Engine.PostgreSQL) return "NULL";
        return double.IsNaN(d) ? "'NaN'" : d > 0 ? "'Infinity'" : "'-Infinity'";
    }

    public static string Text(Engine engine, string s)
    {
        if (engine != Engine.MySQL) return "'" + s.Replace("'", "''") + "'";
        var sb = new StringBuilder(s.Length + 8).Append('\'');
        foreach (char c in s)
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("\\'"); break;
                case '\0': sb.Append("\\0"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\x1a': sb.Append("\\Z"); break;
                default: sb.Append(c); break;
            }
        return sb.Append('\'').ToString();
    }

    public static string Hex(Engine engine, byte[] bytes) => engine switch
    {
        Engine.PostgreSQL => $"'\\x{Convert.ToHexString(bytes)}'::bytea",
        Engine.MySQL => bytes.Length == 0 ? "''" : "0x" + Convert.ToHexString(bytes),
        _ => $"X'{Convert.ToHexString(bytes)}'"
    };

    public static string Postgres(string? text, bool numeric) =>
        text == null ? "NULL" : numeric && PlainNumber().IsMatch(text) ? text : Text(Engine.PostgreSQL, text);

    private static string DateText(DateTime dt) =>
        dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", Invariant).TrimEnd('0').TrimEnd('.');

    private static string TimeText(TimeSpan t)
    {
        string sign = t < TimeSpan.Zero ? "-" : "";
        t = t.Duration();
        string text = $"{sign}{(long)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        long fraction = t.Ticks % TimeSpan.TicksPerSecond / 10;
        return fraction > 0 ? text + "." + fraction.ToString("000000", Invariant).TrimEnd('0') : text;
    }
}

/// Collects rows into multi-row INSERT statements of at most maxRows rows and about maxChars characters.
internal sealed class InsertBatch(string head, string tail, int maxRows = 1000, int maxChars = 1 << 20)
{
    private readonly StringBuilder sb = new();
    private int rows;

    public string? Add(IReadOnlyList<string> values)
    {
        sb.Append(rows == 0 ? head + "\n(" : ",\n(");
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(values[i]);
        }
        sb.Append(')');
        rows++;
        return rows >= maxRows || sb.Length >= maxChars ? Flush() : null;
    }

    public string? Flush()
    {
        if (rows == 0) return null;
        sb.Append(tail).Append(";\n");
        string sql = sb.ToString();
        sb.Clear();
        rows = 0;
        return sql;
    }

    public static string Head(Profile p, string table, IEnumerable<string> columns, InsertStyle style, bool overriding)
    {
        string verb = style == InsertStyle.IgnoreDuplicates
            ? p.Engine switch { Engine.MySQL => "INSERT IGNORE INTO", Engine.SQLite => "INSERT OR IGNORE INTO", _ => "INSERT INTO" }
            : "INSERT INTO";
        return $"{verb} {table} ({string.Join(", ", columns.Select(p.Quote))}){(overriding ? " OVERRIDING SYSTEM VALUE" : "")} VALUES";
    }

    public static string Tail(Profile p, InsertStyle style) =>
        style == InsertStyle.IgnoreDuplicates && p.Engine == Engine.PostgreSQL ? " ON CONFLICT DO NOTHING" : "";
}
```

Якщо конструктор `MySqlDateTime(int year, …, int microsecond)` у MySqlConnector 3.0 має іншу кількість параметрів — підігнати тест під наявний конструктор (сенс: нульова дата й звичайна дата).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~SqlLiteralTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add SqlLiteral.cs tests/RowPeek.Tests/SqlLiteralTests.cs
git commit -m "feat: SQL literals per engine and batched INSERT statements for export"
```

---

### Task 8: Структура для експорту — MySQL і SQLite (`DumpStructure`)

**Files:**
- Create: `DumpStructure.cs`
- Test: `tests/RowPeek.Tests/DumpStructureTests.cs`, `tests/RowPeek.Tests/EngineTests.cs`

**Interfaces:**
- Consumes: `SchemaOps.Name`, `Profile.Quote`, `TableSql.Parameter`, `SqlLiteral.Text` (Task 7), `TableName`.
- Produces (PostgreSQL-гілки додасть Task 9; тут вони кидають `NotImplementedException`):
  - `record DumpColumn(string Name, bool Generated, bool Numeric = false, bool IdentityAlways = false)`
  - `record DumpObject(string Kind, string Name, string Sql)` — `Kind`: `"TYPE"`, `"VIEW"`, `"MATERIALIZED VIEW"`, `"PROCEDURE"`, `"FUNCTION"`, `"TRIGGER"`; `Name` уже закавичена.
  - `record DumpTable(TableName Name, IReadOnlyList<string> Create, IReadOnlyList<DumpColumn> Columns, IReadOnlyList<string> AfterData, IReadOnlyList<string> SyncSequences, IReadOnlyList<string> ForeignKeys)` — команди без `;`. `Create` — перед даними; `AfterData` — після даних (індекси, тригери SQLite, `OWNED BY`); `SyncSequences` — вирівнювання послідовностей після даних; `ForeignKeys` — `ALTER TABLE … ADD CONSTRAINT`, у кінці файлу.
  - `record DumpExtras(IReadOnlyList<DumpObject> Types, IReadOnlyList<DumpObject> Views, IReadOnlyList<DumpObject> Routines, IReadOnlyList<DumpObject> Triggers)` з `static DumpExtras None`.
  - `static class DumpStructure`:
    - `string NameFor(Profile p, TableName t, bool qualify)` — `schema.table` при `qualify` (не для SQLite), інакше лише таблиця.
    - `string Drop(Profile p, string name)` — `DROP TABLE IF EXISTS name` (+ ` CASCADE` для PostgreSQL).
    - `Task Prepare(DbConnection db, Profile p, string? singleSchema, CancellationToken token)` — MySQL: `USE <schema>` (коли схема одна, щоб `SHOW CREATE VIEW` не кваліфікував назви) і `SET time_zone = '+00:00'`; PostgreSQL: `search_path` = схема або порожній (Task 9); SQLite нічого.
    - `Task<DumpTable> Table(DbConnection db, Profile p, TableName t, bool qualify, CancellationToken token)`
    - `Task<DumpExtras> Extras(DbConnection db, Profile p, string schema, bool qualify, CancellationToken token)`

MySQL:
- `SHOW CREATE TABLE` (колонка 1); при `qualify` заголовок `` CREATE TABLE `t` `` замінюється на `` CREATE TABLE `s`.`t` ``. Зовнішні ключі лишаються в `CREATE TABLE` (у файлі перевірку вимкнено), `ForeignKeys` порожній.
- Колонки з `information_schema.COLUMNS` за `ORDINAL_POSITION`; `Generated`, якщо `EXTRA` містить `VIRTUAL GENERATED`, `STORED GENERATED` або `PERSISTENT GENERATED` (але не `DEFAULT_GENERATED`).
- Extras: представлення (`SHOW CREATE VIEW`, колонка 1, впорядковані так, щоб залежні йшли після тих, від яких залежать), процедури й функції (`SHOW CREATE PROCEDURE|FUNCTION`, колонка 2; `NULL` через брак прав — пропустити), тригери (`SHOW CREATE TRIGGER`, колонка 2). У всіх прибирається перший `DEFINER=…@…`, щоб дамп імпортувався під іншим користувачем.

SQLite:
- `sqlite_schema` схеми: `table` → `Create`; `index` і `trigger` цієї таблиці → `AfterData` (тригери після даних, щоб не спрацювали під час вставки). Назви не кваліфікуються.
- Колонки `pragma_table_xinfo(table, schema)`; `Generated`, якщо `hidden <> 0`.
- Extras: представлення (у порядку створення) і тригери на представленнях.

- [ ] **Step 1: Write the failing tests**

Створити `tests/RowPeek.Tests/DumpStructureTests.cs`:

```csharp
using Microsoft.Data.Sqlite;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class DumpStructureTests
{
    private static readonly Profile Lite = new(Guid.NewGuid(), "lite", Engine.SQLite, "", 0, "", ":memory:", false);

    private static SqliteConnection Db(string sql)
    {
        var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
        return db;
    }

    [Fact]
    public async Task Sqlite_table_has_ddl_indexes_triggers_and_generated_columns()
    {
        using var db = Db("""
            CREATE TABLE "order items" (id INTEGER PRIMARY KEY, qty INTEGER, price REAL, total REAL GENERATED ALWAYS AS (qty * price) VIRTUAL);
            CREATE INDEX ix_qty ON "order items"(qty);
            CREATE TABLE log (msg TEXT);
            CREATE TRIGGER tr AFTER INSERT ON "order items" BEGIN INSERT INTO log VALUES ('x'); END;
            CREATE VIEW big AS SELECT * FROM "order items" WHERE qty > 10;
            CREATE TRIGGER big_insert INSTEAD OF INSERT ON big BEGIN SELECT 1; END;
            """);
        var t = await DumpStructure.Table(db, Lite, new TableName("main", "order items"), false, default);
        Assert.StartsWith("CREATE TABLE \"order items\"", Assert.Single(t.Create));
        Assert.Equal(["id", "qty", "price", "total"], t.Columns.Select(c => c.Name));
        Assert.Equal([false, false, false, true], t.Columns.Select(c => c.Generated));
        Assert.Contains(t.AfterData, s => s.StartsWith("CREATE INDEX ix_qty"));
        Assert.Contains(t.AfterData, s => s.StartsWith("CREATE TRIGGER tr"));
        Assert.Empty(t.ForeignKeys);
        Assert.Empty(t.SyncSequences);

        var extras = await DumpStructure.Extras(db, Lite, "main", false, default);
        var view = Assert.Single(extras.Views);
        Assert.Equal(("VIEW", "\"big\""), (view.Kind, view.Name));
        Assert.StartsWith("CREATE VIEW big", view.Sql);
        Assert.Equal("\"big_insert\"", Assert.Single(extras.Triggers).Name);
    }

    [Fact]
    public void Names_and_drops()
    {
        var my = Lite with { Engine = Engine.MySQL };
        var pg = Lite with { Engine = Engine.PostgreSQL };
        var t = new TableName("shop", "order");
        Assert.Equal("`order`", DumpStructure.NameFor(my, t, false));
        Assert.Equal("`shop`.`order`", DumpStructure.NameFor(my, t, true));
        Assert.Equal("\"order\"", DumpStructure.NameFor(Lite, t, true));
        Assert.Equal("DROP TABLE IF EXISTS \"x\" CASCADE", DumpStructure.Drop(pg, "\"x\""));
        Assert.Equal("DROP TABLE IF EXISTS `x`", DumpStructure.Drop(my, "`x`"));
    }
}
```

Додати в `tests/RowPeek.Tests/EngineTests.cs`:

```csharp
    [EngineTheory]
    [InlineData("mysql")]
    public async Task MySql_structure_for_export(string engine)
    {
        using var server = new Server(engine);
        server.Exec($"CREATE TABLE {server.Table("parent")} (id int PRIMARY KEY)");
        server.Exec($"CREATE TABLE {server.Table("child")} (id int AUTO_INCREMENT PRIMARY KEY, pid int, qty int, twice int AS (qty * 2) STORED, created datetime DEFAULT CURRENT_TIMESTAMP, FOREIGN KEY (pid) REFERENCES {server.Table("parent")} (id))");
        server.Exec($"CREATE VIEW {server.Table("v_child")} AS SELECT id FROM {server.Table("child")}");
        server.Exec($"CREATE VIEW {server.Table("a_on_view")} AS SELECT id FROM {server.Table("v_child")}");
        server.Exec($"CREATE PROCEDURE {server.Table("p_count")}() BEGIN SELECT COUNT(*) FROM child; END");
        server.Exec($"CREATE TRIGGER {server.Table("t_child")} BEFORE INSERT ON {server.Table("child")} FOR EACH ROW SET NEW.qty = IFNULL(NEW.qty, 0)");
        using var db = server.Profile.CreateConnection(bulk: true);
        await db.OpenAsync();
        await DumpStructure.Prepare(db, server.Profile, Scratch, default);

        var t = await DumpStructure.Table(db, server.Profile, new TableName(Scratch, "child"), false, default);
        Assert.StartsWith("CREATE TABLE `child`", Assert.Single(t.Create));
        Assert.Equal([false, false, false, true, false], t.Columns.Select(c => c.Generated));
        var q = await DumpStructure.Table(db, server.Profile, new TableName(Scratch, "child"), true, default);
        Assert.StartsWith("CREATE TABLE `rowpeek_check`.`child`", Assert.Single(q.Create));

        var extras = await DumpStructure.Extras(db, server.Profile, Scratch, false, default);
        Assert.Equal(["`v_child`", "`a_on_view`"], extras.Views.Select(v => v.Name));
        Assert.All(extras.Views, v => Assert.DoesNotContain("DEFINER=", v.Sql));
        Assert.DoesNotContain("rowpeek_check", extras.Views[0].Sql);
        var proc = Assert.Single(extras.Routines);
        Assert.Equal("PROCEDURE", proc.Kind);
        Assert.StartsWith("CREATE PROCEDURE", proc.Sql);
        Assert.StartsWith("CREATE TRIGGER", Assert.Single(extras.Triggers).Sql);
    }
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~DumpStructureTests`
Expected: помилка компіляції.

- [ ] **Step 3: Implement `DumpStructure.cs` (MySQL і SQLite)**

```csharp
using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

internal sealed record DumpColumn(string Name, bool Generated, bool Numeric = false, bool IdentityAlways = false);
internal sealed record DumpObject(string Kind, string Name, string Sql);
internal sealed record DumpTable(TableName Name, IReadOnlyList<string> Create, IReadOnlyList<DumpColumn> Columns,
    IReadOnlyList<string> AfterData, IReadOnlyList<string> SyncSequences, IReadOnlyList<string> ForeignKeys);
internal sealed record DumpExtras(IReadOnlyList<DumpObject> Types, IReadOnlyList<DumpObject> Views,
    IReadOnlyList<DumpObject> Routines, IReadOnlyList<DumpObject> Triggers)
{
    public static readonly DumpExtras None = new([], [], [], []);
}

/// DDL for export, read from each engine's catalog. Statements carry no trailing ';'.
internal static partial class DumpStructure
{
    [GeneratedRegex(@"\b(?:VIRTUAL|STORED|PERSISTENT) GENERATED\b", RegexOptions.IgnoreCase)]
    private static partial Regex MySqlGenerated();
    [GeneratedRegex(@"\s*DEFINER\s*=\s*(?:`[^`]*`|'[^']*'|[^\s@]+)@(?:`[^`]*`|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex Definer();

    public static string NameFor(Profile p, TableName t, bool qualify) =>
        qualify && p.Engine != Engine.SQLite ? SchemaOps.Name(p, t) : p.Quote(t.Table);

    public static string Drop(Profile p, string name) =>
        $"DROP TABLE IF EXISTS {name}" + (p.Engine == Engine.PostgreSQL ? " CASCADE" : "");

    public static async Task Prepare(DbConnection db, Profile p, string? singleSchema, CancellationToken token)
    {
        switch (p.Engine)
        {
            case Engine.MySQL:
                if (singleSchema != null) await Exec(db, $"USE {p.Quote(singleSchema)}", token);
                await Exec(db, "SET time_zone = '+00:00'", token);
                break;
            case Engine.PostgreSQL:
                await PreparePostgres(db, p, singleSchema, token); // Task 9
                break;
        }
    }

    public static Task<DumpTable> Table(DbConnection db, Profile p, TableName t, bool qualify, CancellationToken token) => p.Engine switch
    {
        Engine.MySQL => MySqlTable(db, p, t, qualify, token),
        Engine.SQLite => SqliteTable(db, p, t, token),
        _ => PostgresTable(db, p, t, qualify, token)
    };

    public static Task<DumpExtras> Extras(DbConnection db, Profile p, string schema, bool qualify, CancellationToken token) => p.Engine switch
    {
        Engine.MySQL => MySqlExtras(db, p, schema, token),
        Engine.SQLite => SqliteExtras(db, p, schema, token),
        _ => PostgresExtras(db, p, schema, qualify, token)
    };

    // Task 9 replaces these three.
    private static Task PreparePostgres(DbConnection db, Profile p, string? schema, CancellationToken token) => throw new NotImplementedException();
    private static Task<DumpTable> PostgresTable(DbConnection db, Profile p, TableName t, bool qualify, CancellationToken token) => throw new NotImplementedException();
    private static Task<DumpExtras> PostgresExtras(DbConnection db, Profile p, string schema, bool qualify, CancellationToken token) => throw new NotImplementedException();

    private static async Task<DumpTable> MySqlTable(DbConnection db, Profile p, TableName t, bool qualify, CancellationToken token)
    {
        string create = Str((await Rows(db, $"SHOW CREATE TABLE {SchemaOps.Name(p, t)}", token))[0][1]);
        string head = "CREATE TABLE " + p.Quote(t.Table);
        if (qualify && create.StartsWith(head, StringComparison.Ordinal))
            create = "CREATE TABLE " + SchemaOps.Name(p, t) + create[head.Length..];
        var columns = (await Rows(db, "SELECT COLUMN_NAME, EXTRA FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @v0 AND TABLE_NAME = @v1 ORDER BY ORDINAL_POSITION",
                token, t.Schema, t.Table))
            .Select(r => new DumpColumn(Str(r[0]), MySqlGenerated().IsMatch(Str(r[1])))).ToList();
        return new DumpTable(t, [create], columns, [], [], []);
    }

    private static async Task<DumpExtras> MySqlExtras(DbConnection db, Profile p, string schema, CancellationToken token)
    {
        string Of(string name) => $"{p.Quote(schema)}.{p.Quote(name)}";
        var views = new List<DumpObject>();
        foreach (var r in await Rows(db, "SELECT TABLE_NAME FROM information_schema.VIEWS WHERE TABLE_SCHEMA = @v0 ORDER BY TABLE_NAME", token, schema))
        {
            string name = Str(r[0]);
            views.Add(new DumpObject("VIEW", p.Quote(name), NoDefiner(Str((await Rows(db, $"SHOW CREATE VIEW {Of(name)}", token))[0][1]))));
        }
        var routines = new List<DumpObject>();
        foreach (var r in await Rows(db, "SELECT ROUTINE_NAME, ROUTINE_TYPE FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @v0 ORDER BY ROUTINE_TYPE, ROUTINE_NAME", token, schema))
        {
            string name = Str(r[0]), kind = Str(r[1]).ToUpperInvariant();
            if ((await Rows(db, $"SHOW CREATE {kind} {Of(name)}", token))[0][2] is { } sql)
                routines.Add(new DumpObject(kind, p.Quote(name), NoDefiner(Str(sql))));
        }
        var triggers = new List<DumpObject>();
        foreach (var r in await Rows(db, "SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @v0 ORDER BY EVENT_OBJECT_TABLE, ACTION_ORDER", token, schema))
        {
            string name = Str(r[0]);
            if ((await Rows(db, $"SHOW CREATE TRIGGER {Of(name)}", token))[0][2] is { } sql)
                triggers.Add(new DumpObject("TRIGGER", p.Quote(name), NoDefiner(Str(sql))));
        }
        return new DumpExtras([], DependencyOrder(views), routines, triggers);
    }

    private static async Task<DumpTable> SqliteTable(DbConnection db, Profile p, TableName t, CancellationToken token)
    {
        var rows = await Rows(db, $"""
            SELECT type, sql FROM {p.Quote(t.Schema)}.sqlite_schema
            WHERE tbl_name = @v0 COLLATE NOCASE AND sql IS NOT NULL AND type IN ('table', 'index', 'trigger')
            ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 ELSE 2 END, name
            """, token, t.Table);
        var create = rows.Where(r => Str(r[0]) == "table").Select(r => Str(r[1])).ToList();
        var after = rows.Where(r => Str(r[0]) != "table").Select(r => Str(r[1])).ToList();
        var columns = (await Rows(db, "SELECT name, hidden FROM pragma_table_xinfo(@v0, @v1)", token, t.Table, t.Schema))
            .Select(r => new DumpColumn(Str(r[0]), Convert.ToInt64(r[1]) != 0)).ToList();
        return new DumpTable(t, create, columns, after, [], []);
    }

    private static async Task<DumpExtras> SqliteExtras(DbConnection db, Profile p, string schema, CancellationToken token)
    {
        string catalog = $"{p.Quote(schema)}.sqlite_schema";
        var views = (await Rows(db, $"SELECT name, sql FROM {catalog} WHERE type = 'view' AND sql IS NOT NULL ORDER BY rowid", token))
            .Select(r => new DumpObject("VIEW", p.Quote(Str(r[0])), Str(r[1]))).ToList();
        var triggers = (await Rows(db, $"SELECT name, sql FROM {catalog} WHERE type = 'trigger' AND sql IS NOT NULL AND tbl_name IN (SELECT name FROM {catalog} WHERE type = 'view') ORDER BY rowid", token))
            .Select(r => new DumpObject("TRIGGER", p.Quote(Str(r[0])), Str(r[1]))).ToList();
        return new DumpExtras([], views, [], triggers);
    }

    /// Views that mention another view come after it (by quoted name), so the file creates them in a working order.
    private static List<DumpObject> DependencyOrder(List<DumpObject> views)
    {
        var pending = views.ToList();
        var ordered = new List<DumpObject>();
        while (pending.Count > 0)
        {
            var next = pending.FirstOrDefault(v => !pending.Any(o => o != v && v.Sql.Contains(o.Name, StringComparison.OrdinalIgnoreCase))) ?? pending[0];
            ordered.Add(next);
            pending.Remove(next);
        }
        return ordered;
    }

    private static string NoDefiner(string sql) => Definer().Replace(sql, "", 1);

    private static string Str(object? value) => value switch
    {
        null => "",
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
    };

    /// Runs a catalog query; parameters are bound in order as @v0, @v1, … (TableSql.Parameter naming).
    private static async Task<List<object?[]>> Rows(DbConnection db, string sql, CancellationToken token, params object[] args)
    {
        using var cmd = db.CreateCommand();
        foreach (var arg in args) TableSql.Parameter(cmd, arg);
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        using var reader = await cmd.ExecuteReaderAsync(token);
        var list = new List<object?[]>();
        while (await reader.ReadAsync(token))
        {
            var row = new object?[reader.FieldCount];
            for (int i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    private static async Task Exec(DbConnection db, string sql, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(token);
    }
}
```

У тесті MySQL порядок представлень: `a_on_view` за алфавітом іде першим, але згадує `` `v_child` ``, тож `DependencyOrder` ставить `v_child` раніше.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~DumpStructureTests`
Expected: PASS.
Run (live): `$env:ROWPEEK_ENGINES='1'; dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~MySql_structure_for_export`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add DumpStructure.cs tests/RowPeek.Tests/DumpStructureTests.cs tests/RowPeek.Tests/EngineTests.cs
git commit -m "feat: export structure for MySQL and SQLite tables, views, routines and triggers"
```

---

### Task 9: Структура для експорту — PostgreSQL

**Files:**
- Modify: `DumpStructure.cs` (замінити три заглушки PostgreSQL)
- Test: `tests/RowPeek.Tests/EngineTests.cs`

**Interfaces:**
- Consumes: усе з Task 8 (`DumpTable`, `DumpColumn`, `DumpObject`, `DumpExtras`, `Rows`, `Exec`, `Str`, `NameFor`); `SqlLiteral.Text`.
- Produces: робочі `Prepare`/`Table`/`Extras` для PostgreSQL:
  - `Prepare`: `SELECT set_config('search_path', <схема або ''>, false)` — з однією схемою каталожні функції (`format_type`, `pg_get_expr`, `pg_get_constraintdef`, `pg_get_indexdef`, `pg_get_viewdef`) пишуть назви без схеми, з порожнім шляхом — зі схемою.
  - `Table`:
    - колонки (`pg_attribute` + `format_type` + `pg_attrdef`): `name type` + `GENERATED ALWAYS|BY DEFAULT AS IDENTITY` (attidentity `a`/`d`) або `GENERATED ALWAYS AS (expr) STORED` (attgenerated `s`) або `DEFAULT expr`, + `NOT NULL`; `DumpColumn(Generated: attgenerated = 's', Numeric: typcategory = 'N', IdentityAlways: attidentity = 'a')`;
    - обмеження `p`, `u`, `c`, `x` — усередині `CREATE TABLE` як `CONSTRAINT name def`; `f` — у `ForeignKeys` як `ALTER TABLE name ADD CONSTRAINT cname def`; `n` (NOT NULL у PostgreSQL 18) і `t` пропускаються;
    - послідовності `serial` (`pg_depend.deptype = 'a'`): `CREATE SEQUENCE IF NOT EXISTS seq` у `Create` перед таблицею, `ALTER SEQUENCE seq OWNED BY name.col` в `AfterData`, `setval` у `SyncSequences`;
    - identity-колонки: `setval(pg_get_serial_sequence(...))` у `SyncSequences`;
    - індекси, що не належать обмеженням (`pg_get_indexdef`), — в `AfterData`.
  - `Extras`: перелічувані типи схеми як `DO $rowpeek$ BEGIN CREATE TYPE … AS ENUM (…); EXCEPTION WHEN duplicate_object THEN NULL; END $rowpeek$` (`Kind = "TYPE"`); представлення й матеріалізовані представлення в порядку `oid` (`pg_get_viewdef(oid, true)` без кінцевої `;`). `Routines`/`Triggers` для PostgreSQL порожні (поза обсягом специфікації).

- [ ] **Step 1: Write the failing test**

Додати в `tests/RowPeek.Tests/EngineTests.cs`:

```csharp
    [EngineTheory]
    [InlineData("pg")]
    public async Task PostgreSql_structure_rebuilds_the_schema(string engine)
    {
        using var server = new Server(engine);
        string T(string n) => server.Table(n);
        server.Exec("CREATE TYPE rowpeek_check.mood AS ENUM ('sad', 'ok', 'it''s fine')");
        server.Exec($"CREATE TABLE {T("parent")} (id serial PRIMARY KEY, code text UNIQUE)");
        server.Exec($"CREATE TABLE {T("child")} (id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY, pid int REFERENCES {T("parent")} (id), qty int NOT NULL DEFAULT 1 CHECK (qty > 0), twice int GENERATED ALWAYS AS (qty * 2) STORED, mood rowpeek_check.mood, price numeric(10,2))");
        server.Exec($"CREATE INDEX child_qty ON {T("child")} (qty)");
        server.Exec($"CREATE VIEW {T("v_child")} AS SELECT id, qty FROM {T("child")}");
        server.Exec($"CREATE MATERIALIZED VIEW {T("m_child")} AS SELECT count(*) AS n FROM {T("child")}");

        using var db = server.Profile.CreateConnection(bulk: true);
        await db.OpenAsync();
        await DumpStructure.Prepare(db, server.Profile, Scratch, default);
        var extras = await DumpStructure.Extras(db, server.Profile, Scratch, false, default);
        var parent = await DumpStructure.Table(db, server.Profile, new TableName(Scratch, "parent"), false, default);
        var child = await DumpStructure.Table(db, server.Profile, new TableName(Scratch, "child"), false, default);

        Assert.DoesNotContain("rowpeek_check.", string.Join("\n", child.Create.Concat(child.AfterData).Concat(child.ForeignKeys)));
        Assert.StartsWith("CREATE SEQUENCE IF NOT EXISTS", parent.Create[0]);
        Assert.Equal([false, false, false, true, false, false], child.Columns.Select(c => c.Generated));
        Assert.True(child.Columns[0].IdentityAlways);
        Assert.True(child.Columns.Single(c => c.Name == "price").Numeric);
        Assert.Single(child.ForeignKeys);
        Assert.Single(extras.Types);
        Assert.Equal(["VIEW", "MATERIALIZED VIEW"], extras.Views.Select(v => v.Kind));

        server.Exec("DROP SCHEMA rowpeek_check CASCADE");
        server.Exec("CREATE SCHEMA rowpeek_check");
        var script = extras.Types.Select(x => x.Sql).Concat(parent.Create).Concat(child.Create).Concat(parent.AfterData).Concat(child.AfterData)
            .Concat(parent.SyncSequences).Concat(child.SyncSequences).Concat(child.ForeignKeys).Concat(extras.Views.Select(v => v.Sql));
        foreach (var sql in script)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
        server.Exec("INSERT INTO rowpeek_check.parent (code) VALUES ('a')");
        server.Exec("INSERT INTO rowpeek_check.child (pid, mood) VALUES (1, 'it''s fine')");
        Assert.Equal(2L, Convert.ToInt64(server.Scalar("SELECT twice FROM rowpeek_check.child")));
        Assert.Equal(1L, Convert.ToInt64(server.Scalar("SELECT count(*) FROM pg_indexes WHERE schemaname = 'rowpeek_check' AND indexname = 'child_qty'")));
        Assert.Equal(1L, Convert.ToInt64(server.Scalar("SELECT count(*) FROM pg_matviews WHERE schemaname = 'rowpeek_check' AND matviewname = 'm_child'")));
        Assert.ThrowsAny<Exception>(() => server.Exec("INSERT INTO rowpeek_check.child (pid) VALUES (99)"));
    }
```

- [ ] **Step 2: Run test to verify it fails**

Run: `$env:ROWPEEK_ENGINES='1'; dotnet test tests/RowPeek.Tests --filter FullyQualifiedName~PostgreSql_structure_rebuilds_the_schema`
Expected: FAIL з `NotImplementedException`.

- [ ] **Step 3: Implement the PostgreSQL branches**

Замінити три заглушки в `DumpStructure.cs`:

```csharp
    private const string Relation =
        "(SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @v0 AND c.relname = @v1)";

    private static Task PreparePostgres(DbConnection db, Profile p, string? schema, CancellationToken token) =>
        Exec(db, $"SELECT set_config('search_path', {SqlLiteral.Text(Engine.PostgreSQL, schema == null ? "" : p.Quote(schema))}, false)", token);

    private static async Task<DumpTable> PostgresTable(DbConnection db, Profile p, TableName t, bool qualify, CancellationToken token)
    {
        string name = NameFor(p, t, qualify);
        var lines = new List<string>();
        var columns = new List<DumpColumn>();
        var sync = new List<string>();
        foreach (var r in await Rows(db, $"""
            SELECT a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull, pg_get_expr(d.adbin, d.adrelid),
                   a.attidentity::text, a.attgenerated::text, ty.typcategory::text
            FROM pg_attribute a
            JOIN pg_type ty ON ty.oid = a.atttypid
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE a.attrelid = {Relation} AND a.attnum > 0 AND NOT a.attisdropped
            ORDER BY a.attnum
            """, token, t.Schema, t.Table))
        {
            string column = Str(r[0]), identity = Str(r[4]), generated = Str(r[5]);
            string? expr = r[3] as string;
            var line = new StringBuilder($"  {p.Quote(column)} {Str(r[1])}");
            if (identity == "a") line.Append(" GENERATED ALWAYS AS IDENTITY");
            else if (identity == "d") line.Append(" GENERATED BY DEFAULT AS IDENTITY");
            else if (generated == "s") line.Append($" GENERATED ALWAYS AS ({expr}) STORED");
            else if (expr != null) line.Append($" DEFAULT {expr}");
            if (r[2] is true) line.Append(" NOT NULL");
            lines.Add(line.ToString());
            columns.Add(new DumpColumn(column, generated == "s", Str(r[6]) == "N", identity == "a"));
            if (identity is "a" or "d")
                sync.Add($"SELECT setval(pg_get_serial_sequence({SqlLiteral.Text(Engine.PostgreSQL, name)}, {SqlLiteral.Text(Engine.PostgreSQL, column)}), "
                         + $"COALESCE(MAX({p.Quote(column)}), 1), MAX({p.Quote(column)}) IS NOT NULL) FROM {name}");
        }
        var foreignKeys = new List<string>();
        foreach (var r in await Rows(db, $"""
            SELECT conname, contype::text, pg_get_constraintdef(oid) FROM pg_constraint
            WHERE conrelid = {Relation} AND contype IN ('p', 'u', 'c', 'x', 'f')
            ORDER BY CASE contype WHEN 'p' THEN 0 WHEN 'u' THEN 1 WHEN 'c' THEN 2 WHEN 'x' THEN 3 ELSE 4 END, conname
            """, token, t.Schema, t.Table))
        {
            string constraint = $"CONSTRAINT {p.Quote(Str(r[0]))} {Str(r[2])}";
            if (Str(r[1]) == "f") foreignKeys.Add($"ALTER TABLE {name} ADD {constraint}");
            else lines.Add("  " + constraint);
        }
        var create = new List<string>();
        var after = new List<string>();
        foreach (var r in await Rows(db, $"""
            SELECT s.relname, sn.nspname, a.attname FROM pg_depend dep
            JOIN pg_class s ON s.oid = dep.objid AND s.relkind = 'S'
            JOIN pg_namespace sn ON sn.oid = s.relnamespace
            JOIN pg_attribute a ON a.attrelid = dep.refobjid AND a.attnum = dep.refobjsubid
            WHERE dep.refobjid = {Relation} AND dep.classid = 'pg_class'::regclass AND dep.deptype = 'a'
            """, token, t.Schema, t.Table))
        {
            string sequence = qualify ? $"{p.Quote(Str(r[1]))}.{p.Quote(Str(r[0]))}" : p.Quote(Str(r[0]));
            string column = p.Quote(Str(r[2]));
            create.Add($"CREATE SEQUENCE IF NOT EXISTS {sequence}");
            after.Add($"ALTER SEQUENCE {sequence} OWNED BY {name}.{column}");
            sync.Add($"SELECT setval({SqlLiteral.Text(Engine.PostgreSQL, sequence)}, COALESCE(MAX({column}), 1), MAX({column}) IS NOT NULL) FROM {name}");
        }
        create.Add($"CREATE TABLE {name} (\n{string.Join(",\n", lines)}\n)");
        foreach (var r in await Rows(db, $"""
            SELECT pg_get_indexdef(i.indexrelid) FROM pg_index i
            WHERE i.indrelid = {Relation}
              AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conindid = i.indexrelid AND c.contype IN ('p', 'u', 'x'))
            ORDER BY i.indexrelid
            """, token, t.Schema, t.Table))
            after.Add(Str(r[0]));
        return new DumpTable(t, create, columns, after, sync, foreignKeys);
    }

    private static async Task<DumpExtras> PostgresExtras(DbConnection db, Profile p, string schema, bool qualify, CancellationToken token)
    {
        string Name(string n) => qualify ? $"{p.Quote(schema)}.{p.Quote(n)}" : p.Quote(n);
        var types = (await Rows(db, """
            SELECT t.typname, string_agg(quote_literal(e.enumlabel), ', ' ORDER BY e.enumsortorder)
            FROM pg_type t JOIN pg_enum e ON e.enumtypid = t.oid JOIN pg_namespace n ON n.oid = t.typnamespace
            WHERE n.nspname = @v0 GROUP BY t.typname ORDER BY t.typname
            """, token, schema))
            .Select(r => new DumpObject("TYPE", Name(Str(r[0])),
                $"DO $rowpeek$ BEGIN CREATE TYPE {Name(Str(r[0]))} AS ENUM ({Str(r[1])}); EXCEPTION WHEN duplicate_object THEN NULL; END $rowpeek$"))
            .ToList();
        var views = (await Rows(db, """
            SELECT c.relname, c.relkind::text, pg_get_viewdef(c.oid, true)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @v0 AND c.relkind IN ('v', 'm') ORDER BY c.oid
            """, token, schema))
            .Select(r =>
            {
                string kind = Str(r[1]) == "m" ? "MATERIALIZED VIEW" : "VIEW";
                return new DumpObject(kind, Name(Str(r[0])), $"CREATE {kind} {Name(Str(r[0]))} AS\n{Str(r[2]).TrimEnd().TrimEnd(';')}");
            })
            .ToList();
        return new DumpExtras(types, views, [], []);
    }
```

Перевірити, що Npgsql повертає `attnotnull` як `bool` (`r[2] is true`), а колонки `"char"` прочитані як `text` завдяки `::text`.

- [ ] **Step 4: Run tests to verify they pass**

Run: `$env:ROWPEEK_ENGINES='1'; dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~PostgreSql_structure_rebuilds_the_schema|FullyQualifiedName~DumpStructureTests"`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add DumpStructure.cs tests/RowPeek.Tests/EngineTests.cs
git commit -m "feat: export structure for PostgreSQL tables, sequences, enums and views"
```

---

### Task 10: Експорт `DumpExporter`

**Files:**
- Create: `DumpExporter.cs`
- Modify: `Locales/uk.json`
- Test: `tests/RowPeek.Tests/DumpExporterTests.cs`, `tests/RowPeek.Tests/EngineTests.cs`

**Interfaces:**
- Consumes: `DumpStructure`, `DumpTable`, `DumpExtras`, `DumpObject` (Tasks 8–9); `SqlLiteral`, `InsertBatch`, `InsertStyle` (Task 7); `DumpImporter` (Task 4, у тестах для зворотного імпорту); `LogOperation`; `SchemaOps.SchemaComparer`, `SchemaOps.Name`.
- Produces:
  - `enum ExportContent { StructureAndData, StructureOnly, DataOnly }`
  - `record ExportOptions(IReadOnlyList<TableName> Tables, ExportContent Content = ExportContent.StructureAndData, bool DropTables = true, InsertStyle Insert = InsertStyle.Plain, int RowsPerInsert = 1000, bool FilePerTable = false, bool Compress = false, IReadOnlyList<string>? ExtrasSchemas = null)`
  - `sealed class DumpExporter(Profile profile, DbConnection db, LogOperation op)`:
    - `Task<IReadOnlyList<string>> Run(string target, ExportOptions o, CancellationToken token)` — `target` — файл (один файл; при `Compress` додається `.gz`, якщо його немає) або тека (`FilePerTable`: `<schema>.<table>.sql[.gz]` з безпечними для файлової системи символами, плюс `_objects.sql[.gz]` для представлень/процедур). Повертає записані файли. При помилці або «Стоп» видаляє всі файли цього запуску.
    - `internal Action<long>? AfterRow { get; init; }` — хук тестів.

Поведінка:
1. `qualify` = таблиці з кількох схем і рушій не SQLite. SQLite з однаковими назвами таблиць у різних схемах — `InvalidOperationException(Lang.T("Tables from different SQLite schemas share a name; export them separately."))`. Далі `DumpStructure.Prepare(db, profile, qualify ? null : єдина схема, token)`.
2. Заголовок файлу (без перекладу): `-- RowPeek {версія збірки} SQL dump`, `-- Engine: {engine} · Database: {profile.Database або назва файлу SQLite} · {yyyy-MM-dd HH:mm:ss}`.
3. Пролог: MySQL `/*!40101 SET NAMES utf8mb4 */;`, `SET FOREIGN_KEY_CHECKS=0;`, `SET SQL_MODE='NO_AUTO_VALUE_ON_ZERO';`, `SET time_zone='+00:00';`, при `qualify` — `CREATE DATABASE IF NOT EXISTS` для кожної схеми; PostgreSQL `SET client_encoding = 'UTF8';`, `SET standard_conforming_strings = on;`, при `qualify` — `CREATE SCHEMA IF NOT EXISTS`; SQLite `PRAGMA foreign_keys=OFF;`, `BEGIN TRANSACTION;`. Епілог: MySQL `SET FOREIGN_KEY_CHECKS=1;`, SQLite `COMMIT;`.
4. Порядок у файлі: типи (`ExtrasSchemas`, PostgreSQL) → для кожної таблиці: `-- Table schema.table`, [`Drop` при `DropTables`, `Create`] (не для `DataOnly`), дані (не для `StructureOnly`), `AfterData` (не для `DataOnly`), `SyncSequences` (коли є дані) → представлення (`DROP {Kind} IF EXISTS name` при `DropTables`, потім `Sql`) → MySQL процедури/функції/тригери у `DELIMITER ;;` … `;;` `DELIMITER ;` з `DROP … IF EXISTS` перед кожним; при `qualify` перед об'єктами схеми — `USE` → усі `ForeignKeys` → епілог. Кожна команда закінчується `;\n`.
5. Дані: `SELECT cols FROM schema.table` (без згенерованих колонок; PostgreSQL — `col::text`), `CommandBehavior.SequentialAccess`, `CommandTimeout = 0`; значення: `NULL` для `IsDBNull`; PostgreSQL `SqlLiteral.Postgres(GetString, Numeric)`; MySQL `DECIMAL` — `MySqlDataReader.GetMySqlDecimal(i).ToString()` (якщо `GetDataTypeName(i)` починається з `DECIMAL`); інакше `SqlLiteral.Format(engine, GetValue(i))`. `InsertBatch(Head(..., overriding: PostgreSQL і є IdentityAlways), Tail, RowsPerInsert)`.
6. Журнал: `op.Add(Info, "{0}: {1:N0} rows")` після кожної таблиці; `op.Report(частка таблиць, "{0} · {1:N0} rows · {2} · {3:N0} rows/s")` раз на 250 мс; наприкінці `op.Report(1, "{0:N0} tables · {1:N0} rows · {2}")`, де `{2}` — розмір (`"{0:0.0} MB"`).
7. Писати через `StreamWriter` (UTF-8 без BOM, буфер 1 МБ, `NewLine = "\n"`) поверх `FileStream` або `GZipStream(CompressionLevel.Fastest)`.

- [ ] **Step 1: Write the failing tests** — `tests/RowPeek.Tests/DumpExporterTests.cs` (SQLite, тимчасові файли, як у `DumpImporterTests`):
  - `Round_trip_keeps_every_value`: джерело з таблицями `"odd name"(id INTEGER PRIMARY KEY, "first name" TEXT, price REAL, data BLOB, note TEXT, total REAL GENERATED ALWAYS AS (price * 2) VIRTUAL)` з рядками `('Привіт 👋', 1.5, X'0001FF', 'it''s\nmulti')`, `(NULL, NULL, NULL, NULL)`; `child(id INTEGER PRIMARY KEY, pid INTEGER REFERENCES "odd name"(id))`; індекс, тригер, представлення. Експорт усіх таблиць з `ExtrasSchemas = ["main"]` → імпорт `DumpImporter` у новий порожній файл → однакові рядки (`SELECT quote(col)…` кожної таблиці з `ORDER BY 1`), існують індекс, тригер і представлення.
  - `Structure_only_and_data_only`: у файлі `StructureOnly` немає `INSERT`, у `DataOnly` немає `CREATE`.
  - `Rows_per_insert_splits_statements`: 5 рядків, `RowsPerInsert = 2` → 3 команди `INSERT`; `IgnoreDuplicates` → `INSERT OR IGNORE`.
  - `File_per_table_and_gzip`: `FilePerTable` + `Compress` → по файлу `main.<table>.sql.gz` на таблицю, кожен імпортується.
  - `Stop_deletes_partial_files`: `AfterRow` скасовує на 2-му рядку → `OperationCanceledException`, файлу немає.
  - `Header_and_log`: перший рядок `-- RowPeek`; `op.Entries()` містить `"odd name: 2 rows"` (через `Lang.T`).
  - Live в `EngineTests` `Export_import_round_trip(engine)` для mysql і pg: таблиці з типами (MySQL: `INT AUTO_INCREMENT`, `VARCHAR` з юнікодом/лапками/`\`, `TEXT NULL`, `DECIMAL(30,10)` = `12345678901234567890.0123456789`, `DOUBLE`, `DATETIME(6)`, нульова `DATE` через `SET SESSION sql_mode=''`, від'ємний `TIME`, `BLOB` з `0x00 0x1A`, `TINYINT(1)`, `JSON`, `BIT(3)`, згенерована колонка, назва з пробілом; PostgreSQL: `serial`, identity always, `text` з `\` і лапками, `bytea`, `numeric`, `double precision` з `NaN`, `boolean`, `timestamptz`, `interval`, `int[]`, `jsonb`, `uuid`, enum, згенерована колонка, `"Mixed Case"`). Знімок даних до → експорт схеми (`ExtrasSchemas = [Scratch]`) → `DROP`/`CREATE` схеми → `DumpImporter` (`Schema: Scratch`) → знімок після; знімки рівні. Знімок: для PostgreSQL `SELECT col::text …`, для MySQL `SqlLiteral.Format(GetValue)` по кожній колонці, `ORDER BY 1`.
- [ ] **Step 2:** запустити — помилка компіляції.
- [ ] **Step 3:** реалізувати `DumpExporter.cs` за поведінкою вище; переклади: `"Tables from different SQLite schemas share a name; export them separately."`, `"{0}: {1:N0} rows"`, `"{0} · {1:N0} rows · {2} · {3:N0} rows/s"`, `"{0:N0} tables · {1:N0} rows · {2}"`, `"{0:0.0} MB"`.
- [ ] **Step 4:** `dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~DumpExporterTests|FullyQualifiedName~GuardTests"` і live `Export_import_round_trip` — PASS.
- [ ] **Step 5: Commit** — `git commit -m "feat: streaming dump export with structure, batched inserts, gzip and file per table"`

---

### Task 11: Діалог «Експортувати дамп» і пункти меню

**Files:**
- Modify: `DumpDialogs.cs`, `MainWindow.cs`, `Locales/uk.json`
- Test: `tests/RowPeek.Tests/DumpDialogTests.cs`, `tests/RowPeek.Tests/DumpExplorerTests.cs`

**Interfaces:**
- Consumes: `ExportOptions`, `ExportContent`, `DumpExporter` (Task 10); `InsertStyle`; `RunJob`, `Catalog`, `SelectedTables`, `ContextMenuFor` (Task 6 / етап 1).
- Produces:
  - `record ExportRequest(string Target, ExportOptions Options)`
  - `sealed class ExportDialog(Profile p, IReadOnlyList<TableName> tables, IReadOnlyCollection<TableName> selected, IReadOnlyList<string> extrasSchemas, bool qualifyLabels)` з internal-полями: `Window`, `filter` (TextBox), `checks` (`IReadOnlyDictionary<TableName, CheckBox>`), `selectAll`, `selectNone`, `content` (ComboBox: структура + дані / лише структура / лише дані), `dropTables`, `insert` (ComboBox: `INSERT` / рушієве «пропускати дублікати»: `INSERT IGNORE`, `INSERT … ON CONFLICT DO NOTHING`, `INSERT OR IGNORE`), `rows` (TextBox, типово `1000`), `filePerTable`, `compress`, `extras` (CheckBox, видимий лише коли `extrasSchemas` не порожній, типово увімкнений; підпис: MySQL «Views, triggers, procedures and functions», PostgreSQL «Views and enum types», SQLite «Views»), `target` (TextBox) + `browse` (`SaveFilePickerAsync` з `.sql`/`.sql.gz`, або `OpenFolderPickerAsync` при `filePerTable`), `ok`; `ExportRequest? Request`; `Show(Window)`.
  - Фільтр ховає рядки, у назві яких немає тексту фільтра (без урахування регістру); «Вибрати всі»/«Жодної» діють лише на видимі. `ok` увімкнений, коли відмічено ≥ 1 таблицю, ціль не порожня і `rows` — ціле 1–100 000. Відмічені — таблиці з `selected`, у порядку `tables`.
  - `MainWindow.ExportTables(Session s, IReadOnlyList<TableName> selected, string? schema, bool whole, Func<ExportDialog, Task<ExportRequest?>>? ask = null)`: `Work` → `Catalog`; список — таблиці схеми (`schema != null`) або всі; відмічені — `selected`, а для схеми/бази — усі; `extrasSchemas` — `[schema]` для схеми, усі незахищені схеми для бази, порожньо для таблиць. Далі `RunJob(s, Lang.T("Export {0}", назва файлу/теки), …)` з `DumpExporter.Run` і `op.Add(Success, Lang.T("Saved {0}", target))`.
  - Меню: таблиця — «Export table…» / «Export tables ({0})…»; схема — «Export schema…»; підключення — «Export database…» (усі `open && idle`).
- [ ] **Step 1: Write the failing tests:** у `DumpDialogTests` — попередній вибір відмічено; фільтр + «Жодної» знімає лише видимі; `ok` вимкнено без цілі / з `rows = 0`; `Request` переносить усі опції (у т. ч. `ExtrasSchemas` лише при увімкненому `extras`); `extras` прихований без схем. У `DumpExplorerTests` — меню містять нові пункти; `ExportTables` з хуком пише файл, який `DumpImporter` імпортує в новий SQLite-файл з тими самими таблицями й рядками.
- [ ] **Step 2–4:** червоні → реалізація → `dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~DumpDialogTests|FullyQualifiedName~DumpExplorerTests|FullyQualifiedName~GuardTests"` PASS. Переклади всіх нових рядків у `uk.json` (перевірити, що ключі не дублюються).
- [ ] **Step 5: Commit** — `git commit -m "feat: export dump dialog with table checkboxes; export from table, schema and connection menus"`

---

### Task 12: Скриншоти, документація, збірка, ручна перевірка

**Files:**
- Modify: `tests/RowPeek.Tests/ScreenshotTests.cs`, `README.md`, `SPEC.md`

- [ ] **Step 1:** у `ScreenshotTests` за наявним зразком додати знімки `ImportDialog` і `ExportDialog` (темна й світла тема) та журнал із завершеним імпортом (кілька команд, одна помилка з номером рядка). Переглянути PNG з `TestResults/screens/` через Read: нічого не обрізано, кольори з теми.
- [ ] **Step 2:** `README.md` — у можливості: імпорт SQL-файлів (повний дамп / лише дані в наявну таблицю, `.gz`, файли будь-якого розміру, «Стоп», журнал у файл), експорт (таблиця, вибрані таблиці, схема, база; структура/дані, `INSERT IGNORE`/`ON CONFLICT`, пакети, файл на таблицю, `.gz`); у карту коду — нові файли; в обмеження — PostgreSQL: функції, тригери, розширення й права не експортуються; SQLite: назви при експорті не кваліфікуються; MySQL: `NO_BACKSLASH_ESCAPES` у дампі не підтримується. `SPEC.md` — розділ «Дампи» за специфікацією 2.1–2.3 як реалізовано, список тестів.
- [ ] **Step 3: Full verification**

```bash
dotnet test tests/RowPeek.Tests
$env:ROWPEEK_ENGINES='1'; dotnet test tests/RowPeek.Tests
dotnet publish RowPeek.csproj -c Release -r win-x64 --self-contained true -o bin/Release/RowPeek
```

Expected: обидва прогони `Failed: 0`; публікація успішна.

- [ ] **Step 4 (контролер, не субагент):** вручну імпортувати `C:\Users\slusa\Downloads\waiz\waizwais_newfood.sql` у нову локальну базу MySQL через RowPeek (або через `DumpImporter` у разовому скрипті поза репозиторієм): час, пік пам'яті, помилки; потім експортувати цю базу і імпортувати експорт у ще одну базу, порівняти кількість рядків у таблицях. Файл дампу не копіювати в репозиторій.
- [ ] **Step 5: Commit** — `git commit -m "docs: dump import and export; screenshots of the dump dialogs"`
