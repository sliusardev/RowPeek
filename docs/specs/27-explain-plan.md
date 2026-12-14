# 27. План запиту (EXPLAIN)

Розмір: M · Залежності: 11 (інструкція під курсором)

## Навіщо

Зрозуміти, чому запит повільний: де повне сканування, скільки рядків очікувалось і скільки реально, що коштує найбільше.

## Поведінка

1. У консолі: кнопка «Explain» (іконка — дерево) і **Ctrl+Shift+E** — план для виділення або інструкції під курсором (правила пункту 11). У меню кнопки: «Explain» (без виконання) і «Explain analyze» (з виконанням; для SQL, що змінює дані, — підтвердження «EXPLAIN ANALYZE runs the statement. Its changes are rolled back.» і виконання в транзакції з `ROLLBACK`).
2. Результат з'являється в області результатів консолі замість сітки, у вкладці-перемикачі «Result | Plan» (остання активна лишається між запусками).
3. «Plan» — дерево-таблиця (`TreeDataGrid` чи `TreeView` з колонками; якщо `TreeDataGrid` не підключено — `TreeView` з `Grid`-рядками фіксованих ширин колонок):
   - Operation (з відступом за глибиною; `Seq Scan on orders`, `Index Scan using … on …`, `Hash Join`, `Sort`, …);
   - Cost (PostgreSQL `startup..total`), Rows (estimated), Actual rows і Actual time (лише для analyze), Loops, Details (умова фільтра, індекс, ключ сортування).
   - Смужка «вартості» в колонці Cost: горизонтальна риска довжиною, пропорційною частці загальної вартості (кольором `Accent`).
4. Підсвітка: повне сканування великої таблиці (`Seq Scan` PostgreSQL з rows > 1 000; MySQL `type = ALL`; SQLite `SCAN table` без `USING INDEX`) — назва операції `Text.Warning` і значок; розбіжність оцінки й факту в 10+ разів (analyze) — `Text.Warning` у колонці Actual rows з підказкою «Estimate is off by ×N.»
5. Вузол розгортається/згортається; за замовчуванням усе розгорнуто. Виділений вузол — деталі повністю в панелі значення (Shift+Enter).
6. «Copy plan» — сирий текст плану (`EXPLAIN` у текстовому форматі рушія), щоб вставити в чат чи explain.depesz.com.

## Рушії

- **PostgreSQL**: `EXPLAIN (FORMAT JSON [, ANALYZE, BUFFERS]) …` → JSON-дерево `Plan` / `Plans`. Поля: `Node Type`, `Relation Name`, `Alias`, `Index Name`, `Startup Cost`, `Total Cost`, `Plan Rows`, `Actual Rows`, `Actual Total Time`, `Actual Loops`, `Filter`, `Index Cond`, `Hash Cond`, `Sort Key`, `Shared Hit Blocks`… «Copy plan» — окремий `EXPLAIN (FORMAT TEXT …)`, або побудуй текст з JSON.
- **MySQL 8**: `EXPLAIN FORMAT=JSON …` (дерево `query_block` → `nested_loop` / `table` …, `cost_info`, `rows_examined_per_scan`, `access_type`, `key`, `attached_condition`); `EXPLAIN ANALYZE …` (8.0.18+) дає лише текстове дерево `-> …` з `(actual time=… rows=… loops=…)` — розбирай текстове дерево за відступами. MariaDB: `ANALYZE FORMAT=JSON …` / `EXPLAIN FORMAT=JSON` з іншою структурою — підтримай базові поля або покажи табличний `EXPLAIN` як плоский список (зафіксуй у «Відхиленнях»).
- **SQLite**: `EXPLAIN QUERY PLAN …` → рядки `(id, parent, notused, detail)` → дерево за `parent`. Вартості немає — колонки Cost/Rows порожні й приховані. Analyze немає — пункт меню вимкнено.

## Технічний дизайн

- `QueryPlan.cs` (без UI): `record PlanNode(string Operation, string? Target, double? StartupCost, double? TotalCost, double? Rows, double? ActualRows, double? ActualMs, long? Loops, IReadOnlyList<(string Key, string Value)> Details, IReadOnlyList<PlanNode> Children, bool FullScan)`; `Task<(PlanNode Root, string Text)> Explain(DbConnection, Profile, string statement, bool analyze, CancellationToken)`; парсери `FromPostgresJson`, `FromMySqlJson`, `FromMySqlAnalyzeText`, `FromSqlite`.
- Виконання — через `work` консолі, з тим самим вибором бази (`UseStatement`), read-only захистом (analyze SQL, що змінює дані, у read-only базі — відмова як зараз) і журналом («Explain» у заголовку операції). В історію запитів не пишеться.
- UI — `PlanView.cs`, вбудований у `ConsolePage` поруч з `results`.

## Тести

- `QueryPlanTests`: парсери на збережених фікстурах JSON/тексту (поклади приклади в `tests/RowPeek.Tests/Fixtures/plans/` — по одному для кожного рушія, включно з вкладеними JOIN), позначка FullScan, розбіжність оцінки.
- `EngineTests` (live): `EXPLAIN` і `EXPLAIN ANALYZE` на таблиці з індексом і без на MySQL і PostgreSQL; analyze для `UPDATE` нічого не змінює.
- SQLite у `ConsolePageTests`: план з `SCAN` і `SEARCH … USING INDEX`.
- `ScreenshotTests`: вкладка «Plan» з деревом у двох темах.

## Переклади (основне)

| English | Українська |
|---|---|
| Explain | План запиту |
| Explain analyze | План з виконанням |
| EXPLAIN ANALYZE runs the statement. Its changes are rolled back. | EXPLAIN ANALYZE виконує інструкцію. Її зміни буде відкочено. |
| Result | Результат |
| Plan | План |
| Operation | Операція |
| Cost | Вартість |
| Rows | Рядки |
| Actual rows | Фактично рядків |
| Actual time | Фактичний час |
| Loops | Цикли |
| Details | Деталі |
| Estimate is off by ×{0}. | Оцінка відрізняється в {0} раз(и). |
| Full scan | Повне сканування |
| Copy plan | Копіювати план |

## Відхилення

- Дерево використовує `TreeView` та рядки з фіксованою шириною комірок. Назва операції вже містить ціль, а повний опис вузла зберігається як текст для наявної панелі значення.
- Для PostgreSQL текст будується з того самого JSON, щоб не виконувати запит повторно. Для MySQL і MariaDB копіюється відповідь сервера у форматі JSON або текстового дерева, для SQLite — рядки `id|parent|0|detail`.
- Для плану можна виділити лише одну інструкцію. Меню відкривається правою кнопкою на іконці дерева. Усі запити з ANALYZE проходять у транзакції з відкатом. Відкат не скасовує нетранзакційних ефектів, зокрема змін послідовностей PostgreSQL.
