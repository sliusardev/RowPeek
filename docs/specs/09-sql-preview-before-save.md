# 9. Перегляд SQL перед збереженням

Розмір: M · Залежності: немає · На цьому пункті будуються 15 (safe mode), 18 (редагування в консолі), 25 (структура).

## Навіщо

Зараз Ctrl+S і «Застосувати» на сторінці таблиці одразу пишуть у базу. Користувач хоче бачити, що саме виконається: які `UPDATE`/`INSERT`/`DELETE`, з якими значеннями й за якими умовами. Так працює TablePlus («Code Review»).

## Поведінка

1. На сторінці таблиці є незбережені зміни. Ctrl+S або кнопка «Submit changes» відкривають модальне вікно **«Review changes»** («Перегляд змін»).
2. Вгорі — підсумок одним рядком: «2 updates · 1 insert · 3 deletes · table `public.users`» (порожні частини не показуються).
3. Тіло — редактор лише для читання (AvaloniaEdit `TextEditor`, `IsReadOnly = true`) з підсвіткою SQL (`ConsolePage.UseSqlColors`), моноширинний шрифт, номери рядків. Текст — інструкції в тому порядку, в якому їх виконає `Write`: спершу всі `DELETE`, потім `UPDATE`, потім `INSERT`, кожна закінчується `;`, між групами порожній рядок. Значення стоять **літералами** замість параметрів, тож скопійований текст можна виконати в консолі.
4. Висота тіла — за вмістом, але не більша за ~60 % висоти екрана; далі скрол. Ширина ~760 px.
5. Футер: ліворуч «Copy SQL» (копіює текст у буфер, показує «Copied» зеленим поруч на 2 с), праворуч «Cancel» і «Apply» (основна кнопка, `Dialogs.Action(..., primary: true)`). Enter = Apply, Esc = Cancel.
6. Під тілом приглушений підпис: «You can turn this preview off in Settings.»
7. «Apply» закриває вікно і запускає збереження як раніше (перевірка конфліктів, одна транзакція, перезавантаження сторінки, зелене «Changes applied: N»). «Cancel» нічого не змінює: правки лишаються staged, фокус повертається в сітку.
8. На сторінці налаштувань застосунку (`settingsPage` у `MainWindow.axaml`) новий чекбокс **«Show SQL before saving table changes»**, увімкнений за замовчуванням. Вимкнено — Ctrl+S пише одразу, як зараз.

## Технічний дизайн

### Один код для SQL і для перегляду

Не дублюй побудову SQL. Зараз `DataPage.Write` будує команди на льоту з `TableSql.Parameter`. Винеси побудову в чисту функцію, яка повертає план, і використовуй її і для виконання, і для перегляду.

Новий файл `TableChanges.cs`:

```csharp
internal enum ChangeKind { Delete, Update, Insert }

/// One statement of a save: SQL with @v0… placeholders and the values bound to them.
internal sealed record PlannedStatement(ChangeKind Kind, string Sql, IReadOnlyList<object> Values, TableRow Row);

internal static class TableChanges
{
    /// Everything a save will run, in run order (deletes, updates, inserts), plus the conflict checks.
    public static (IReadOnlyList<PlannedStatement> Checks, IReadOnlyList<PlannedStatement> Statements) Plan(
        Profile profile, TableName table, string[] columns, Type[] types, string[] sqlTypes,
        Func<object, string>[] formats, int[] keyIndices, IEnumerable<TableRow> rows);

    /// The statements with every placeholder replaced by an SQL literal of the engine, for review and copying.
    public static string Preview(Profile profile, IReadOnlyList<PlannedStatement> statements);
}
```

- Перенеси в `TableChanges` логіку `MatchCondition`, `MatchValue` і тіла циклів з `Write`. Замість `TableSql.Parameter(cmd, value)` функції отримують `Func<object, string> bind`: при плануванні `bind` додає значення до списку й повертає `@v{n}`. Зверни увагу: нумерація параметрів у `TableSql.Parameter` — `"@v" + command.Parameters.Count`, тобто на команду; збережи це.
- `DataPage.Write` тепер: `Plan(...)` → для кожної перевірки (`Checks`, це `SELECT COUNT(*) … WHERE …`) створює команду, додає `Values` через `TableSql.Parameter` у тому самому порядку, перевіряє `== 1`; потім транзакція й `Statements` з перевіркою `ExecuteNonQuery == 1`. Поведінка й тексти помилок не змінюються — всі наявні тести `DataPageTests` і `EngineTests` мають пройти без змін.
- `Preview` замінює `@vN` на `SqlLiteral.Format(profile.Engine, value)`. Не роби `string.Replace` по тексту (`@v1` всередині `@v10`); будуй текст з частин або замінюй регуляркою `@v(\d+)\b` за індексом. Літерал рядка з `'` чи `\` має бути коректним для рушія (це вже вміє `SqlLiteral`).
- Особливі порівняння зберігаються й у перегляді: PostgreSQL `json`/`xml`/`point` — `"col"::text = '…'`, MySQL JSON — `` `col` = CAST('…' AS JSON) ``, `float` — розширений до `double`.
- `NULL` в оригіналі дає `"col" IS NULL` (без параметра), як зараз.

### Вікно

Новий файл `SqlPreviewDialog.cs`:

```csharp
internal static class SqlPreviewDialog
{
    /// Shows the statements; true when the user chose Apply.
    public static Task<bool> Show(Window owner, string title, string summary, string sql, string applyKey = "Apply",
        bool danger = false, string? warning = null);
    internal static Window Create(...); // for screenshots and tests, like Dialogs.ConfirmWindow
}
```

- Параметри `danger` і `warning` знадобляться пункту 15 (продакшн: червона кнопка й банер «Production database»). Тут вони лише мають працювати й мати скриншот.
- Будуй через `Dialogs.Shell`/`Dialogs.Frame`, як `Dialogs.ConfirmWindow`.

### Підключення до `DataPage`

- `save.Click` і обробник Ctrl+S зараз викликають `work(Save)`. Зроби спільний `internal async Task Submit()`:
  1. `grid.CommitEdit(); value.Commit();` (як на початку `Save`), вихід, якщо `!HasChanges`;
  2. якщо `UiSettings.PreviewChanges` — `Plan`, `Preview`, `await ConfirmChanges(summary, sql)`; `false` → вихід;
  3. `await work(Save)`.
- `ConfirmChanges` — властивість `internal Func<string, string, Task<bool>> ConfirmChanges`, за замовчуванням відкриває `SqlPreviewDialog.Show` з `TopLevel.GetTopLevel(this)`. Тести підміняють її, щоб не відкривати вікна.
- Поки вікно відкрите, сторінка не змінюється (модальне), тож план лишається актуальним; але перед записом `Save` будує план заново — не передавай готові команди між потоками.
- Перевір, чи хтось ще викликає `Save` (наприклад, MainWindow при закритті з незбереженими змінами): такі виклики теж ідуть через `Submit`.

### Налаштування

`UiSettings`: `public static bool PreviewChanges { get; private set; } = Read("preview-changes.txt", ["true", "false"]) == "true";` і `SavePreviewChanges(bool)`. Чекбокс на сторінці налаштувань зберігається кнопкою «Save settings» разом з рештою (див. `saveSettings.Click` у `MainWindow.cs`).

## Крайові випадки

- Лише видалені рядки, лише вставлені, вставлений рядок без жодного значення: `INSERT INTO … DEFAULT VALUES` (MySQL `() VALUES ()`).
- Рядок, вставлений і видалений до збереження, у план не потрапляє (як зараз у `Write`).
- Значення BLOB у перегляді — hex-літерал рушія. Окремі довгі значення не скорочуй: перегляд має лишатися виконуваним. Обмеж лише загальний розмір у редакторі: якщо текст > 1 МБ, покажи перші 1 МБ (по межі інструкції) і рядок-коментар `-- … N more statements not shown`, а «Copy SQL» копіює повний текст.
- Дата/час: `SqlLiteral.Format` уже форматує інваріантно (ISO). Перевір, що результат виконується на всіх трьох рушіях.
- Таблиця на MyISAM: попередження про нетранзакційний рушій лишається, як зараз.

## Тести

`DataPageTests` (SQLite):
- `Preview_lists_deletes_updates_inserts_with_literals` — змінити клітинку (рядок з апострофом), додати рядок, видалити рядок; `ConfirmChanges` записує отримані `summary` і `sql` й повертає `false`; перевір порядок інструкцій, літерали, `WHERE` за ключем і оригінальним значенням; правки лишились staged.
- `Preview_cancel_keeps_changes`, `Preview_apply_saves` (повертає `true` → дані в базі).
- `Preview_off_saves_directly` — `UiSettings.SavePreviewChanges(false)`, `ConfirmChanges` не викликається. Віднови налаштування в кінці тесту.
- `Preview_sql_runs_as_is` — текст перегляду виконати на копії бази в SQLite і порівняти результат з `Save`.

`TableChangesTests` (новий, без UI): плейсхолдери `@v1`/`@v10` замінюються правильно; NULL в оригіналі → `IS NULL`; складений ключ.

`EngineTests` (live, MySQL і PostgreSQL): `Preview_sql_matches_save_…` — для таблиці з текстом з лапками й `\`, датою, числом, JSON (MySQL) / json (PostgreSQL) виконати текст перегляду в консольному з'єднанні та переконатися, що результат такий самий, як після `Save`.

`ScreenshotTests`: вікно перегляду в обох темах (додай у `Render_every_dialog`), один раз з `danger: true` і `warning`.

## Переклади (uk.json)

| English | Українська |
|---|---|
| Review changes | Перегляд змін |
| {0} updates | Оновлень: {0} |
| {0} inserts | Вставок: {0} |
| {0} deletes | Видалень: {0} |
| table {0} | таблиця {0} |
| Copy SQL | Копіювати SQL |
| Copied | Скопійовано |
| Apply | Застосувати |
| You can turn this preview off in Settings. | Перегляд можна вимкнути в налаштуваннях. |
| Show SQL before saving table changes | Показувати SQL перед збереженням змін у таблиці |

(Перевір, чи «Apply», «Cancel», «Copied» уже є в `uk.json`, і не дублюй ключі.)

## Готово, коли

- Ctrl+S і кнопка показують перегляд; Apply пише, Cancel — ні; налаштування вимикає перегляд і зберігається між запусками.
- Текст перегляду виконується в консолі кожного рушія й дає той самий результат, що й збереження.
- Наявні тести редагування не змінювались і зелені.
- `SPEC.md`: пункт 9 позначено `[x]` з описом; рядок «Редагування» в таблиці «Поточний стан» згадує перегляд.

## Поза межами

- Редагування SQL у вікні перегляду перед виконанням (TablePlus цього теж не дає).
- Перегляд для операцій Провідника (там уже є свої діалоги з SQL).

## Відхилення

Планувальник формує параметризовану команду або SQL з літералами одним проходом тієї самої логіки. Це зберігає ідентифікатори й текстові значення, які самі містять `@v1`. До діалогу передається повний SQL разом зі скороченим варіантом для редактора. Межу 1 МіБ раховано в байтах UTF-8 по цілих інструкціях.

Спільний тестовий хост підтверджує перегляд за замовчуванням. Наявні сценарії редагування перевіряють ті самі результати після натискання кнопки. Нові тести окремо задають відповідь на перегляд.

## Нотатки для рев'ю

- `TableChanges.cs` формує перевірки конфліктів, команди й текст перегляду. `DataPage.cs` відкриває `SqlPreviewDialog.cs` перед записом. Налаштування та журнал підключено в `UiSettings.cs` і `MainWindow`, переклади у `Locales/uk.json`.
- У межах пункту нічого не відкладено. Збірка пройшла без попереджень. Звичайний прогін — 494 пройшли, 45 пропущено. З MySQL і PostgreSQL — 564 пройшли, 4 SSH-тести пропущено. Обидва варіанти діалогу переглянуто в обох темах.
- Для ручного рев'ю варто перевірити копіювання понад 1 МіБ у системний буфер і керування фокусом із клавіатури в нативному вікні Windows. Автотести перевіряють повний і скорочений тексти, а також збіг виконаного SQL із записом на трьох рушіях.

## Рев'ю

Прийнято. Збірка без нових попереджень; 496 тестів пройшли, з живими MySQL і PostgreSQL — 568 (4 SSH пропущено). Порядок інструкцій (DELETE → UPDATE → INSERT), перевірки конфліктів і параметри збігаються зі старим `Write`; запис іде через `Run` → `Work`, тож черга сесії збережена. Live-тест `Preview_sql_matches_save` добре закриває головний ризик: літерали в перегляді дають той самий результат, що й параметри.

Необов'язкові доробки (можна взяти разом із наступним пунктом, що зачіпає `DataPage`):
- **Виправлено.** Назва операції в журналі — `Lang.T("Submit changes (Ctrl+S)")`, тобто текст підказки разом із клавішею і без назви таблиці. Краще писати `"Save changes: {0}"` з `schema.table`, як в інших викликах `Run`, і додавати виконані інструкції до `op`, щоб їх було видно в панелі журналу. Тепер операція називається «Save changes: schema.table», кожна виконана інструкція записується в журнал як SQL з літералами, а підсумок — «Changes applied: N». Тест: `Saving_through_a_logged_operation_records_each_statement_and_the_result`.
- Помилку побудови перегляду показує `await work(_ => Task.FromException(ex))`. Це працює, але читається як хак, тож краще мати окремий метод на сторінці, що показує помилку в статусі.
