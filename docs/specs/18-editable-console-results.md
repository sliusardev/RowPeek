# 18. Редагування результату запиту в консолі

Розмір: L · Залежності: 9 (план змін і перегляд SQL у `TableChanges`)

## Навіщо

Часто таблицю відкривають не через Провідник, а запитом `SELECT * FROM orders WHERE customer_id = 42`. TablePlus і DataGrip дозволяють правити такий результат на місці, якщо він однозначно відповідає рядкам однієї таблиці.

## Поведінка

1. Після виконання в консолі RowPeek визначає, чи результат **редагований**. Умови (усі разом):
   - останній набір результатів (той, що показано) повернула інструкція `SELECT`;
   - усі колонки результату походять з **однієї** базової таблиці (за метаданими драйвера) і є простими колонками, не виразами;
   - у результаті є **всі** колонки первинного ключа цієї таблиці;
   - таблиця не в read-only базі/підключенні;
   - SQL лише читає (`ConsoleGuard.Changes == false` для всього тексту), щоб результат можна було перечитати після збереження.
2. Редагований результат: на панелі консолі з'являються кнопки «Revert changes» і «Submit changes (Ctrl+S)», як на сторінці таблиці (без «Add row» і «Delete rows»), і мітка «Editable: `schema.table`» (`Text.Secondary`, з підказкою «Cells change rows of this table by its primary key.»).
3. Нередагований результат: мітка «Read-only result» з підказкою, **чому**: «Columns come from several tables or expressions» / «The primary key of {table} is not in the result» / «{database} is read-only» / «The SQL changes data, so the result cannot be read again».
4. Редагування клітинок — як на сторінці таблиці: inline, `NULL`/порожній рядок з меню, панель значення з редагуванням, стани змінених клітинок, лічильник на кнопці «Submit», Esc скасовує правку клітинки. Додавання й видалення рядків — **не** в цьому пункті.
5. Колонки ключа лише для читання. Колонки, яких немає в таблиці (неможливо за умовою 1), не бувають.
6. «Submit» — перегляд SQL (пункт 9, з урахуванням safe mode пункту 15), перевірка конфліктів і транзакція — той самий код, що на сторінці таблиці. Після успіху той самий SQL консолі виконується знову, щоб показати свіжі значення; рядок стану: «Changes applied: N».
7. Новий запуск консолі, коли є незбережені правки результату: питання «Discard unsaved changes in the result?» (Discard / Cancel).
8. Закриття вкладки консолі з незбереженими правками заборонене, як для таблиці (`CloseTab` перевіряє `DataPage.HasChanges` — додай консоль).
9. Псевдоніми колонок (`SELECT name AS n`) дозволені, якщо драйвер повертає базову колонку; у SQL змін — справжня назва.

## Технічний дизайн

### Визначення базової таблиці

- `DbDataReader.GetColumnSchemaAsync()` після читання (до `NextResult`) дає для кожної колонки `BaseSchemaName`, `BaseTableName`, `BaseColumnName`, `IsExpression`, `IsAliased`:
  - **MySqlConnector**: заповнює з протоколу (`org_table`, `org_name`, `db`). Вираз → порожня `BaseTableName`.
  - **Npgsql**: `BaseTableName`/`BaseColumnName` заповнюються з OID таблиці й номера колонки (Npgsql робить додатковий запит до каталогу для цього; перевір, що з `CommandBehavior.Default` це працює і не ламає наступні набори результатів).
  - **Microsoft.Data.Sqlite**: `BaseTableName`/`BaseColumnName` з `sqlite3_column_table_name` (e_sqlite3 зібрано з `SQLITE_ENABLE_COLUMN_METADATA`; перевір тестом). `BaseSchemaName` — назва приєднаної бази (`main` тощо).
- Новий `ResultSource.cs`:
  ```csharp
  internal sealed record EditableSource(TableName Table, string[] BaseColumns, int[] KeyIndices, Type[] Types, string[] SqlTypes);
  internal static class ResultSource
  {
      /// The single table a result's columns come from, or why the result cannot be edited.
      public static Task<(EditableSource? Source, string? Reason)> Find(DbConnection db, Profile p, ReadOnlyCollection<DbColumn> schema,
          string? defaultSchema, CancellationToken token);
  }
  ```
  Ключі — `TableSql.Keys`. Порожня `BaseSchemaName` → схема консолі (`ConsolePage.Database` або `ConsoleGuard.DefaultSchema`). Порівняння назв — з урахуванням правил рушія (`SchemaOps.SchemaComparer`).
- `ResultGrid.Read` має зберегти `DbColumn`-схему в `ResultSet` (новий необов'язковий параметр record) — тоді визначення можна робити поза читачем.

### Модель і сітка

- Зараз `ConsolePage` показує `string?[]` рядки в `ResultGrid`, а `DataPage` — `TableRow`/`TableCell` зі своїм `CellView`. Для редагованого результату потрібна модель `TableRow`.
- **Рекомендовано:** винеси з `DataPage` в окремий клас `RowEditor` (новий `RowEditor.cs`) спільне: `ObservableCollection<TableRow>`, побудову колонок сітки з `CellView` (`AddColumn`), `Editable`, `HasChanges`, `Revert`, `Submit` через `TableChanges` (пункт 9), меню NULL/порожній рядок, зв'язок з панеллю значення. `DataPage` використовує `RowEditor`; консоль створює `RowEditor` для редагованого результату й підставляє його сітку замість `ResultGrid` (або `ResultGrid` уміє обидва режими). Рефакторинг `DataPage` — окремим комітом **до** нової функції, з усіма зеленими тестами.
- Якщо винесення виявиться надто великим, допустимий запасний шлях: консоль будує `DataPage`-подібну сітку тим самим `CellView` через `internal static` фабрику в `DataPage`. Зафіксуй вибір у «Відхиленнях».
- Значення для `WHERE` при перевірці конфліктів — оригінали, прочитані `TableSql.ReadCell` (а не тексти з `ResultGrid`): прочитай результат для редагування через `ReadCell`, як сторінка таблиці.

### Межі

- Результат обрізано на 100 рядках (`More == true`) — редагувати можна показані 100.
- `SELECT *` з таблиці без первинного ключа → нередагований з причиною.
- Подання (view) — драйвер може повернути базову таблицю подання або саме подання; якщо `TableSql.Keys` для назви не дає ключа — нередагований. Не намагайся писати в подання.
- `SELECT … FOR UPDATE`, `LIMIT`, `ORDER BY`, `WHERE` — нормально, лише одна таблиця.
- Кілька наборів результатів — редагується лише показаний останній.

## Тести

- `ResultSourceTests` (SQLite): `SELECT *`, `SELECT a, b` з ключем, без ключа, з виразом (`a + 1`), з JOIN, з псевдонімом, `UNION`, з приєднаної схеми.
- `ConsolePageTests` (SQLite): редагований результат → правка → Submit (з `ConfirmChanges` що повертає true) → дані в базі, результат перечитано; конфлікт (рядок змінили між читанням і записом) → помилка без часткового запису; новий запуск з правками → питання; read-only база → «Read-only result» з причиною; закриття вкладки з правками заборонене.
- `EngineTests` (live MySQL і PostgreSQL): `SELECT * FROM t WHERE …` редагований; `SELECT t.*, u.name FROM t JOIN u …` — ні; псевдонім колонки; JSON-колонка MySQL (порівняння `CAST(… AS JSON)` з пункту 7).
- `ScreenshotTests`: консоль із редагованим результатом і зміненою клітинкою в обох темах.

## Переклади

| English | Українська |
|---|---|
| Editable: {0} | Редагується: {0} |
| Cells change rows of this table by its primary key. | Клітинки змінюють рядки цієї таблиці за первинним ключем. |
| Read-only result | Результат лише для читання |
| Columns come from several tables or expressions | Колонки з кількох таблиць або вирази |
| The primary key of {0} is not in the result | Первинного ключа {0} немає в результаті |
| {0} is read-only | {0} лише для читання |
| The SQL changes data, so the result cannot be read again | SQL змінює дані, тому результат не можна перечитати |
| Discard unsaved changes in the result? | Скасувати незбережені зміни в результаті? |
| Discard | Скасувати зміни |

## Готово, коли

Результат `SELECT` з однієї таблиці з ключем правиться й зберігається тим самим кодом, що й сторінка таблиці, на всіх трьох рушіях; усе інше чесно пояснює, чому лише для читання.

## Відхилення

Консоль вбудовує `DataPage` у режимі редагування результату без пагінації, фільтрів, додавання й видалення рядків. Так обидва екрани використовують спільні клітинки, панель значення, перегляд SQL і транзакцію без окремого `RowEditor`. Для PostgreSQL читач відкривається з `CommandBehavior.KeyInfo`. Якщо походження колонки невідоме, базова колонка повторюється або запит містить JOIN чи операції над множинами, результат доступний лише для читання.
