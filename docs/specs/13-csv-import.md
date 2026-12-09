# 13. Імпорт CSV у таблицю

Розмір: L (раджу 3 коміти: `CsvReader` → `CsvImporter` → діалог) · Залежності: немає

## Навіщо

Найчастіший спосіб занести дані з Excel чи іншої системи — CSV. Зараз RowPeek імпортує лише SQL-дампи.

## Поведінка

### Звідки

- Контекстне меню таблиці в Провіднику: **«Import CSV…»** (після «Run SQL file…», якщо такий пункт є для таблиці, інакше після DDL-пунктів).
- Кнопка на панелі сторінки таблиці поруч із «CSV»: «Import CSV…».
- Недоступно (пункт вимкнений з підказкою), якщо підключення або база read-only.

### Діалог «Import CSV into {table}»

Ширина ~900 px, висота до 85 % екрана, тіло прокручується, футер завжди видно.

1. **Файл**: поле шляху з кнопкою «Choose file…» (фільтр `*.csv; *.tsv; *.txt; *.gz`). Після вибору файл читається для попереднього перегляду (перші 64 КБ / 50 рядків).
2. **Формат** (зміна будь-якого поля одразу оновлює перегляд):
   - Encoding: UTF-8 (за замовчуванням; BOM визначається сам), UTF-16 LE/BE (за BOM), Windows-1251, Windows-1252, ISO-8859-1.
   - Delimiter: Auto (за замовчуванням), `,`, `;`, Tab, `|`, інше (одне поле на 1 символ). Auto вибирає той з `, ; \t |`, що дає однакову ненульову кількість полів у перших 20 рядках; якщо таких кілька — найбільшу кількість.
   - Quote: `"` (за замовчуванням), `'`, None. Подвоєна лапка всередині = лапка (RFC 4180). Поле в лапках може містити роздільник і переноси рядків.
   - First row is a header (за замовчуванням увімкнено, якщо перший рядок не схожий на дані: усі поля не числа і серед них немає дублікатів).
   - Skip first N lines (0 за замовчуванням) — для файлів з «шапкою».
3. **Попередній перегляд**: `ResultGrid` (лише читання) з першими 50 рядками, заголовки — назви з файлу або `column1…N`. Під ним кількість полів і попередження, якщо в якомусь рядку перегляду інша кількість полів.
4. **Зіставлення колонок**: таблиця «Table column | Type | From file». Для кожної колонки таблиці — `ComboBox` з варіантами «(skip — use DEFAULT)» і всіма колонками файлу. Авто-зіставлення: однакова назва без урахування регістру, пробілів і `_`; якщо заголовка немає — за позицією. Колонки з автоінкрементом/identity за замовчуванням «skip». Тип — з `TableStructure.Load` (`ColumnInfo.Type`), ключ — значок.
5. **Значення**:
   - Empty field → NULL (за замовчуванням) / empty string.
   - Treat as NULL text: поле, за замовчуванням порожнє (типові варіанти — `NULL`, `\N`); точний збіг без лапок.
   - Trim spaces (вимкнено за замовчуванням).
6. **Запис**:
   - All rows in one transaction (за замовчуванням): будь-яка помилка відкочує все.
   - In batches of N rows (N = 1 000 за замовчуванням), each committed: помилка зупиняє імпорт, уже записані пакети лишаються; повідомлення каже, скільки рядків записано.
   - On error: Stop (за замовчуванням) / Skip the row and continue (лише з пакетами; пропущені рядки з номером рядка файлу й текстом помилки йдуть у журнал, максимум 1 000 записів помилок як у `LogOperation`).
7. Футер: ліворуч — підсумок «N columns mapped · file ~M rows» (оцінка за розміром файлу), праворуч «Cancel» і «Import» (основна, вимкнена, поки немає файлу або жодної зіставленої колонки).

### Виконання

- Імпорт іде у фоні, як імпорт SQL: `MainWindow.RunJob` на окремому з'єднанні, сесія не стає `Busy`, у журналі операція «Import CSV {file} → {table}» з прогресом (рядків, %, за розміром прочитаних байтів) не частіше ніж раз на 250 мс і кнопкою «Стоп».
- «Стоп» = помилка-скасування: у режимі однієї транзакції — відкат усього; у пакетах — поточний пакет відкочується.
- Підсумок у журналі зеленим: «Imported N rows into {table} in T s» (+ «skipped K» жовтим, якщо були пропуски).
- Після успіху відкрита вкладка цієї таблиці перечитується, якщо в ній немає незбережених змін; Провідник оновлює кількість рядків, якщо її показує.
- Параметри формату запам'ятовуються до закриття застосунку (як у `ExportDialog`).

## Технічний дизайн

### `CsvReader` (новий `CsvReader.cs`, без UI)

```csharp
internal sealed record CsvFormat(Encoding Encoding, char Delimiter, char? Quote, bool Header, int SkipLines);
internal sealed class CsvReader(Stream stream, CsvFormat format) : IDisposable
{
    public string[]? Header { get; }
    public long Line { get; }                      // line number in the file where the current record started (1-based)
    public ValueTask<string[]?> NextAsync(CancellationToken token);  // null at end of file
    public static char DetectDelimiter(IReadOnlyList<string> lines, char? quote);
    public static Encoding DetectEncoding(ReadOnlySpan<byte> start, Encoding fallback);
}
```

- Потоковий, буфер 1 МБ, у пам'яті лише поточний запис (файли на гігабайти мають працювати). `.gz` — через `GZipStream`; прогрес — `CountingStream` з `SqlScriptReader.cs`.
- Windows-1251/1252 потребують `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)` один раз при старті (у `Program`).
- Незакрита лапка в кінці файлу → помилка з номером рядка.
- Кінці рядків `\n`, `\r\n`, `\r`.

### `CsvImporter` (новий `CsvImporter.cs`, без UI)

```csharp
internal sealed record CsvMapping(string Column, int? FileIndex);   // null = skip (DEFAULT)
internal sealed record CsvImportOptions(CsvFormat Format, IReadOnlyList<CsvMapping> Mapping, bool EmptyIsNull,
    string? NullText, bool Trim, int? BatchSize, bool SkipBadRows);
internal sealed record CsvImportResult(long Imported, long Skipped);
internal sealed class CsvImporter(Profile profile, DbConnection db, LogOperation op)
{
    public Task<CsvImportResult> Run(string path, TableName table, CsvImportOptions options, CancellationToken token);
}
```

- Значення передаються **параметрами як рядки** (`TableSql.Parameter`): PostgreSQL отримує їх як `Unknown` і сам приводить до типу колонки, MySQL приводить рядки сам, SQLite — за афінністю колонки. Так не треба вгадувати типи на клієнті. NULL → `DBNull.Value`.
- Багаторядковий `INSERT INTO t (a, b) VALUES (@v0, @v1), (@v2, @v3), …`: рядків в одній команді `min(500, 30000 / mappedColumns)` (межі параметрів: SQLite 32 766, PostgreSQL і MySQL 65 535). Для `SkipBadRows` пакет, що впав, повторюється по одному рядку, щоб знайти й пропустити саме поганий (у PostgreSQL через `SAVEPOINT` перед кожним рядком, бо помилка ламає транзакцію).
- Рядок файлу з іншою кількістю полів, ніж заголовок: якщо зіставлена колонка виходить за межі — помилка рядка (`Line`) «Line {0}: expected {1} fields, found {2}.»
- MySQL: таблиця на MyISAM — попередження в журнал, що відкат неможливий (як `TableSql.Transactional` на сторінці).
- Код бази — у `Task.Run`/`DbWork.Run`; клас не торкається Avalonia.

### Діалог (новий `CsvImportDialog.cs`)

За зразком `ImportDialog`/`ExportDialog` у `DumpDialogs.cs`: клас із полями-контролами `internal` (для тестів), `ShowDialog<CsvImportRequest?>`. Читання перегляду й `TableStructure.Load` — асинхронно, поки читається — «Reading…» у перегляді.

### Підключення

`MainWindow`: пункт меню таблиці → діалог → `RunJob(s, Lang.T("Import CSV {0} → {1}", file, table), (op, db, token) => new CsvImporter(...).Run(...))` → після успіху перечитати вкладку (див., як це робить імпорт дампу).

## Тести

- `CsvReaderTests`: роздільники, лапки, подвоєні лапки, перенос рядка в полі, порожні поля vs `""`, BOM, UTF-16, 1251, `\r\n`/`\r`, незакрита лапка (номер рядка), `SkipLines`, автовизначення роздільника, потоковість (синтетичний потік на 200 МБ — пам'ять не росте, як у `SqlScriptReaderTests`).
- `CsvImporterTests` (SQLite): зіставлення з пропуском колонки (DEFAULT), NULL vs порожній рядок, `NullText`, одна транзакція з помилкою → нічого не записано, пакети з помилкою → записані попередні пакети, `SkipBadRows` → пропущено лише поганий рядок і він у журналі, скасування.
- `EngineTests` (live MySQL і PostgreSQL): типи `int`, `numeric`, `boolean` (`true`/`1`/`t`), `date`, `timestamp`, `json`/`jsonb`, `uuid` (PG), кирилиця; помилка типу в пакеті на PostgreSQL з `SkipBadRows` (перевіряє `SAVEPOINT`).
- `ScreenshotTests`: діалог з переглядом і зіставленням у темній і світлій темах.

## Переклади

| English | Українська |
|---|---|
| Import CSV… | Імпортувати CSV… |
| Import CSV into {0} | Імпорт CSV у {0} |
| Choose file… | Вибрати файл… |
| Encoding | Кодування |
| Delimiter | Роздільник |
| Auto | Авто |
| Quote | Лапки |
| None | Немає |
| First row is a header | Перший рядок — заголовки |
| Skip first lines | Пропустити перші рядки |
| Table column | Колонка таблиці |
| From file | З файлу |
| (skip — use DEFAULT) | (пропустити — DEFAULT) |
| Empty field | Порожнє поле |
| Treat as NULL | Вважати NULL |
| Trim spaces | Обрізати пробіли |
| All rows in one transaction | Усі рядки однією транзакцією |
| In batches of {0} rows | Партіями по {0} рядків |
| Skip the row and continue | Пропустити рядок і продовжити |
| Import | Імпортувати |
| Import CSV {0} → {1} | Імпорт CSV {0} → {1} |
| Imported {0} rows into {1} | Імпортовано рядків: {0} у {1} |
| skipped {0} | пропущено: {0} |
| Line {0}: expected {1} fields, found {2}. | Рядок {0}: очікувалось полів: {1}, знайдено: {2}. |
| Unterminated quoted field starting at line {0}. | Незакрите поле в лапках, що починається в рядку {0}. |
| {0} columns mapped | Зіставлено колонок: {0} |

## Готово, коли

CSV на мільйони рядків імпортується в таблицю на всіх трьох рушіях потоком, з прогресом і «Стоп», з коректними NULL і типами; помилки мають номер рядка файлу.

## Поза межами

Створення нової таблиці з CSV, імпорт Excel (`.xlsx`), очищення таблиці перед імпортом (для цього є «Очистити таблицю…»), `COPY FROM STDIN` / `LOAD DATA` як швидший шлях (можна додати пізніше як оптимізацію).

## Відхилення

- `CsvReader` читає синхронно з буфера у фоновому завданні й зберігає ознаку лапок для кожного поля. Це дозволяє відрізнити порожній рядок у лапках від NULL. Файл і лічильник байтів відкриває наявний `SqlScriptReader.OpenFile`.
- На транзакційних таблицях невдалий INSERT повторюється під точками збереження також у режимі зупинки, щоб назвати точний рядок файлу. На MyISAM імпорт пише по одному рядку й показує попередження про відсутність відкату.
