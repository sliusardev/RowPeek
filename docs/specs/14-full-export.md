# 14. Повний експорт таблиці й результату в CSV/JSON

Розмір: M · Залежності: немає

## Навіщо

Зараз кнопка «CSV» на сторінці таблиці пише лише поточну сторінку (100 рядків), а експорт результату консолі перечитує все **в пам'ять** (`ConsolePage.ExportText` → `ResultGrid.Read(..., int.MaxValue)` → рядок `ResultExport.Write`). Таблиця на мільйони рядків або не експортується, або з'їдає пам'ять.

## Поведінка

### Сторінка таблиці

1. Кнопка «CSV» стає кнопкою **«Export»** з меню:
   - «Current page as CSV» — як зараз (рядки сторінки, без staged-видалених).
   - «All rows…» — відкриває діалог експорту (нижче). У підказці пункту — кількість рядків з урахуванням фільтра, якщо вона вже відома («All rows (12 345)…»).
2. «All rows» експортує **усі рядки таблиці з поточними `WHERE` і `ORDER BY`** сторінки (те, що користувач зараз бачить, але без пагінації). Незбережені правки не враховуються (у діалозі підпис: «Unsaved changes are not exported.», якщо вони є).

### Консоль

3. Кнопка «Export result» лишає меню CSV / JSON / SQL INSERT, але кожен пункт відкриває той самий діалог, а запис іде потоком.
4. Правило повторного запуску не змінюється: результат перечитується повністю, лише якщо SQL лише читає (`ConsoleGuard`); інакше пишуться показані рядки й рядок стану про це каже (як зараз).

### Діалог «Export {table / result}»

Компактний (~520 px):
- Format: CSV / JSON / SQL INSERT (для таблиці теж).
- CSV: Delimiter (`,` за замовчуванням, `;`, Tab, `|`), Header row (так), NULL as (порожньо за замовчуванням; поле), Quote all fields (ні), Encoding: UTF-8 with BOM (за замовчуванням, для Excel) / UTF-8.
- JSON: Array of objects (за замовчуванням) / JSON Lines (по об'єкту на рядок).
- SQL INSERT: Rows per INSERT (1 за замовчуванням, до 1 000); таблиця-ціль (для таблиці — вона сама, для консолі — як зараз `ResultExport.TargetTable`).
- Compress (.gz) — вимкнено.
- Файл: «Choose file…» відкриває `SaveFilePickerAsync` з назвою `table.csv`/`.json`/`.sql`(+`.gz`).
- Параметри запам'ятовуються до закриття застосунку.

### Виконання

- Таблиця: фоном через `MainWindow.RunJob` на окремому з'єднанні (сесія не `Busy`); консоль: так само, якщо SQL лише читає; інакше — показані рядки з пам'яті, синхронно.
- Журнал: операція «Export {name} to {file}», прогрес «N rows» не частіше ніж раз на 250 мс, «Стоп». Скасування чи помилка видаляє недописаний файл.
- Підсумок зеленим «Exported N rows to {file}»; у консолі — як зараз у рядку стану.

## Технічний дизайн

### Потоковий запис

Перероби `ResultExport` так, щоб в основі був потоковий писар, а нинішні функції `Csv`/`Json`/`Insert`/`Write` стали тонкими обгортками (наявні тести `ResultExportTests` мають пройти без змін):

```csharp
internal sealed record CsvOptions(char Delimiter = ',', bool Header = true, string NullText = "", bool QuoteAll = false);
internal sealed record ExportSettings(ExportFormat Format, CsvOptions Csv, bool JsonLines, int RowsPerInsert, string? InsertTable);

internal sealed class ResultWriter : IAsyncDisposable
{
    public ResultWriter(TextWriter output, ExportSettings settings, Profile profile);
    public Task Begin(string[] names, bool[] numeric, Func<object, string>[] formats);
    public Task Row(object?[] values);   // raw values as ReadCell gives them
    public Task End();
}
```

- Значення беруться так само, як зараз у `ResultExport`: `Texts` (NULL, hex для `byte[]`, `Formats[i]`), `Number` для JSON і чисел в `INSERT`, `SqlLiteral.Format` для `INSERT`. Перенеси ці функції в писар, не дублюй.
- `INSERT` з кількома рядками — `InsertBatch` з `SqlLiteral.cs` (межа рядків і ~1 МБ на команду).
- JSON: `Utf8JsonWriter` поверх `Stream`, `Flush` кожні ~1 000 рядків.
- CSV-екранування: поле з роздільником, `"`, `\n`, `\r` — у лапках; `QuoteAll` — завжди.

### Джерело рядків

- `TableExport.Rows(DbConnection db, Profile p, TableName t, string where, string? orderBy, bool desc, CancellationToken)` — `IAsyncEnumerable<object?[]>` разом з назвами/типами/форматерами. SQL будуй тим самим кодом, що й `DataPage.Query` (`TableSql.Predicate` для `WHERE`, той самий `ORDER BY`, ті самі форматери з `TableSql.FormatterFor`), лише без `LIMIT/OFFSET`. Найпростіше: винеси з `DataPage.Query` функцію, що будує `SELECT … FROM … WHERE … ORDER BY` в `DbCommand`, і клич її з обох місць.
- Читай `ExecuteReaderAsync(CommandBehavior.SequentialAccess)` і `TableSql.ReadCell` для кожної клітинки, як сторінка.
- PostgreSQL: великий результат Npgsql читає потоком сам; MySQL — MySqlConnector теж потоком за замовчуванням. Таймаут команди 0 (з'єднання `bulk: true`).
- Консоль: `ConsolePage.ExportText` замінюється на потокову версію, що повторює `UseStatement` + `CommandText` і пише в `ResultWriter` останній набір із колонками (як зараз «останній набір результатів»). Для SQL, що змінює дані, — `ResultWriter` по рядках `results.Shown.Values`.

### Діалог

Новий `ResultExportDialog.cs` (або клас у `DumpDialogs.cs` поруч з `ExportDialog`) з `internal` полями для тестів.

## Тести

- `ResultExportTests`: наявні тести без змін; нові — CSV з `;`, без заголовка, `NullText = "NULL"`, `QuoteAll`; JSON Lines; `INSERT` по 3 рядки; потоковість (100 000 рядків через `ResultWriter` у `StreamWriter` у файл — пам'ять процесу не росте понад ~50 МБ).
- `DataPageTests` (SQLite): «All rows» з фільтром і сортуванням дає рівно ті рядки в тому порядку; незбережені правки не потрапляють; скасування видаляє файл.
- `ConsolePageTests`: експорт результату, обрізаного на 100 рядках, пише всі рядки потоком; SQL, що змінює дані, — лише показані.
- `EngineTests` (live): 50 000 рядків таблиці MySQL і PostgreSQL з NULL, числами, датами, `bytea`/`BLOB`, кирилицею в CSV і JSON; перевір кількість рядків і кілька значень.
- `ScreenshotTests`: діалог у двох темах.

## Переклади

| English | Українська |
|---|---|
| Export | Експорт |
| Current page as CSV | Поточна сторінка в CSV |
| All rows… | Усі рядки… |
| All rows ({0})… | Усі рядки ({0})… |
| Export {0} | Експорт {0} |
| Format | Формат |
| Header row | Рядок заголовків |
| NULL as | NULL як |
| Quote all fields | Брати в лапки всі поля |
| UTF-8 with BOM | UTF-8 з BOM |
| Array of objects | Масив об'єктів |
| JSON Lines | JSON Lines |
| Rows per INSERT | Рядків в INSERT |
| Compress (.gz) | Стиснути (.gz) |
| Unsaved changes are not exported. | Незбережені зміни не експортуються. |
| Export {0} to {1} | Експорт {0} у {1} |
| Exported {0} rows to {1} | Експортовано рядків: {0} у {1} |

(Перевір наявні ключі — частина є з пункту 6.)

## Готово, коли

Таблиця будь-якого розміру з фільтром і сортуванням і повний результат запиту пишуться у файл потоком з прогресом і «Стоп» на всіх рушіях; пам'ять не залежить від кількості рядків.

## Поза межами

Excel `.xlsx`, Markdown/HTML як формати файлу (Markdown є для копіювання), експорт кількох таблиць у CSV одним махом.

## Відхилення

- Читач відкрито без `CommandBehavior.SequentialAccess`: `TableSql.ReadCell` повертається до клітинки (`GetStream` для великого `numeric` у Npgsql), а потоковість забезпечують і так Npgsql, MySqlConnector та SQLite (рядок за рядком). Таймаут команди 0 стоїть.
- `DataPage.Query` не будує «SELECT» цілком: з нього винесено лише `TableExport.Order` (ключі й запасний порядок) і `TableExport.SelectText` (SELECT … WHERE … ORDER BY без LIMIT), їх викликають сторінка й експорт. Експорт бере застосовані фільтр і сортування сторінки (`filter`/`sort`/`desc`), а не ще не застосований текст у полях.
- `ConsolePage.ExportText` видалено разом із читанням усього результату в пам'ять. Тести `Export_runs_a_reading_query_again_for_every_row`, `Export_does_not_run_sql_that_changes_data_twice` і живий `Console_insert_export_loads_back_into_a_copy_of_the_table` переписано на експорт у файл через діалог (`AskExport` + допоміжний `ExportTo`); перевірки ті самі: 150 рядків, INSERT завантажується назад, SQL, що змінює дані, не запускається двічі й пише лише показані 100 рядків. `ConsolePage.ExportDone` більше не несе тексту.
- Файл задається полем шляху в діалозі (кнопка «Choose file…» відкриває `SaveFilePickerAsync` і бере локальний шлях), а не `IStorageFile`: експорт перезаписує файл з нуля, коли в скрипті з'являється пізніший набір результатів, а для цього потрібен шлях. Розширення в полі шляху слідує за форматом і прапорцем `.gz`.
- Для `INSERT` з `Rows per INSERT = 1` лишається колишній вигляд (`INSERT … VALUES (…);` в один рядок, як у наявних тестах), більше рядків групує `InsertBatch` (`VALUES` з нового рядка, рядки через `,\n`).
- Скрипт з кількома наборами результатів: файл містить останній набір із колонками, як сітка; ранні набори пишуться й замінюються (файл відкривається наново).
- JSON скидається в потік за обсягом (~32 КБ), а не кожні 1000 рядків. Прогрес «N rows» у журналі не частіше ніж раз на 250 мс.
- Ключ «Export» уже мав переклад «Експортувати» (дія діалогів), його лишено і для кнопки сторінки таблиці. Показані з пам'яті рядки (результат без обрізання чи SQL, що змінює дані) пишуться без запису в журнал, статус іде в рядок консолі як раніше.
- Тести `ConsolePageTests` з переліку спеки лежать у `ResultExportTests` (поруч з наявними тестами експорту консолі); нові тести таблиці — у `FullExportTests`.

## Нотатки для рев'ю

- Нове: `TableExport.cs` (`RowStream`, `Order`, `SelectText`, `Open`), `ExportFile.cs` (`ResultExportRequest`, `ExportSink`, `ExportFile.Run`), `ResultExportDialog.cs`. `ResultExport.cs` переписано: `ResultWriter` (потоковий CSV/JSON/JSON Lines/INSERT), `CsvOptions`, `ExportSettings`; `Write/Csv` лишилися тонкими обгортками, `Insert/Json/Texts` видалено. `DataPage.cs` (кнопка «Export» з меню, `ExportAll`, параметр `runJob`), `DataViews.cs` (`ConsolePage.Export` через діалог і `RunJob`), `MainWindow.cs` передає `RunJob` обом сторінкам.
- Тести: 555 звичайних пройшли (49 пропущено без live), з `ROWPEEK_ENGINES=1` — 633 (4 SSH пропущено), обидва рушії живі. Нові: `ResultExportTests` (CSV-параметри, JSON Lines, INSERT по кілька рядків, 100 000 рядків у файл без росту пам'яті, BOM, gzip, останній набір скрипту), `FullExportTests` (фільтр + сортування, незбережені правки, JSON Lines і INSERT, Стоп/помилка видаляють файл, таблиця без ключа, діалог), живий `Full_export_streams_fifty_thousand_rows_to_csv_and_json` (50 000 рядків MySQL і PostgreSQL з NULL, DECIMAL, датою, BLOB/bytea, кирилицею в CSV і JSON та повторний запуск обрізаного результату консолі). Знімки діалогу в обох темах і українською (`export-rows*.png`) перевірено.
- Менш певні місця: тест пам'яті міряє `GC.GetTotalMemory` (грубо, поріг 50 МБ); у тестах без сесії експорт іде на з'єднанні сторінки (не окремому), справжній окремий потік перевірено лише читанням коду `MainWindow.RunJob`; підпис «All rows (N)» у меню бере `total` сторінки (рахується з фільтром на момент читання сторінки).

## Рев'ю

Прийнято з одним виправленням (зроблено на Sonnet, перевірено на Opus). Повний експорт результату консолі перечитував SQL на окремому з'єднанні через `RunJob`, як і радила спека. Це помилка спеки. Окреме з'єднання не має стану сесії консолі: `SET search_path`, тимчасових таблиць, відкритої транзакції. Тож `SELECT * FROM orders` після `SET search_path TO archive` без жодної помилки експортував би іншу таблицю. Тепер консоль пише файл потоком на своєму ж з'єднанні через `work` + `DbWork.Run`, із записом у журналі й зупинкою через скасування сесії. Пам'ять, як і раніше, не росте. Тест: `A_full_console_export_reads_again_in_the_console_session` (тимчасова таблиця на 250 рядків). Таблиця й далі експортується на окремому з'єднанні, бо там запит іде до таблиці з повною назвою схеми, тож це безпечно.

Після виправлення: 557 тестів пройшли, з живими MySQL і PostgreSQL — 635 (4 SSH пропущено).
