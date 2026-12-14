# 26. Views, функції, процедури, тригери, послідовності в дереві

Розмір: L · Залежності: немає

## Навіщо

Зараз Провідник показує в схемі лише таблиці. Подання, функції, процедури, тригери й послідовності не видно, хоча експорт дампів (`DumpStructure`) їх уже вміє читати.

## Поведінка

1. Під схемою в дереві — групи-теки (як «колонки/ключі/індекси» під таблицею, тими самими `FolderNode`): **tables** (як зараз — таблиці лишаються безпосередньо під схемою, якщо інших об'єктів немає, щоб не додавати клік; якщо є хоч один інший об'єкт — з'являються теки), **views**, **materialized views** (PostgreSQL), **functions**, **procedures**, **triggers**, **sequences** (PostgreSQL), **events** (MySQL — лише перелік). Порожні теки не показуються. Кількість — приглушено після назви теки.
2. Читаються ліниво при першому розгортанні теки одним запитом на теку.
3. **View / materialized view**: подвійний клік відкриває його як таблицю **лише для читання** (сторінка даних з фільтром і сортуванням, без редагування; `DataPage` з `Locked = true` і поясненням «Views are read-only in RowPeek.»). Контекстне меню: «Open», «Show DDL», «Refresh materialized view» (PostgreSQL, з підтвердженням), «Drop view…».
4. **Function / procedure / trigger / sequence / event**: подвійний клік або «Show DDL» відкриває вкладку з DDL лише для читання (з підсвіткою, кнопкою «Open in console» — вставляє DDL у нову консоль для правки) і контекстне меню «Drop…» з підтвердженням (`DropDialog`-стиль). Функції PostgreSQL з перевантаженнями показуються з сигнатурою `name(int, text)`.
5. **Sequence** (PostgreSQL): DDL плюс поточне значення (`last_value`, якщо є права) і «Reset…» (`ALTER SEQUENCE … RESTART WITH n`, через перегляд SQL).
6. Пошук у Провіднику (Ctrl+F) шукає й у назвах цих об'єктів, коли їх уже прочитано (не провокує читання всіх тек).
7. «Generate DDL to console» для схеми додає ці об'єкти (якщо ще не додає).
8. Тригер також видно під своєю таблицею (тека «triggers» поруч з «індекси»).

## Джерела

- **PostgreSQL**: views — `pg_class.relkind = 'v'`, `pg_get_viewdef`; matviews — `'m'`; функції/процедури — `pg_proc` (`prokind` `f`/`p`/`a`/`w`), `pg_get_functiondef`, `pg_get_function_identity_arguments`; тригери — `pg_trigger` (без `tgisinternal`), `pg_get_triggerdef`; послідовності — `pg_class.relkind = 'S'` / `pg_sequences`. Виключай об'єкти розширень (`pg_depend.deptype = 'e'`).
- **MySQL**: `information_schema.VIEWS`, `ROUTINES` (`ROUTINE_TYPE`), `TRIGGERS`, `EVENTS`; DDL — `SHOW CREATE VIEW/FUNCTION/PROCEDURE/TRIGGER/EVENT` (як у `DumpStructure`, але `DEFINER` тут не вирізай: це перегляд, а не дамп).
- **SQLite**: `sqlite_schema` (`type IN ('view', 'trigger')`), DDL — колонка `sql`. Функцій, процедур і послідовностей немає.
- Перевикористай запити з `DumpStructure` (`DumpExtras`: Types, Views, …) — винеси читання в спільний клас `SchemaObjects` (новий `SchemaObjects.cs`), щоб експорт і дерево мали одне джерело.

## Технічний дизайн

- `SchemaObjects.cs`: `record SchemaObject(string Kind, string Schema, string Name, string? Signature, string? Table)`; `Task<IReadOnlyList<SchemaObject>> List(DbConnection, Profile, string schema, string kind, CancellationToken)`; `Task<string> Ddl(DbConnection, Profile, SchemaObject, CancellationToken)`; `string DropSql(Profile, SchemaObject)`.
- Дерево: нові вузли `ObjectNode(Session, SchemaObject)` у `MainWindow.Structure.cs`, теки за зразком наявних `FolderNode` / `NotRead`.
- Сторінка DDL: невеликий `DdlPage.cs` (редактор лише для читання з `UseSqlColors` і панеллю «Open in console», «Copy»), новий вид документа (див. пункт 24 про `DocumentKind`).
- Відкриття подання як таблиці: `OpenTable` з поданням працює вже зараз, якщо `TableName` вказує на нього (перевір: `TableSql.Keys` поверне порожньо → сторінка лише для читання — саме те, що треба; додай пояснення в `state`).

## Тести

- `SchemaObjectsTests` (SQLite): view і trigger у списку, DDL, drop.
- `EngineTests` (live): на MySQL і PostgreSQL створити view, функцію, процедуру, тригер, (PG) matview і sequence; перевірити список, DDL, відкриття view як таблиці лише для читання, drop. Об'єкти розширень (PG: створи `pgcrypto`, якщо доступне) у списку не з'являються.
- `ObjectExplorerTests`: теки з'являються лише коли є об'єкти; лениве читання; пошук знаходить прочитані об'єкти.
- `ScreenshotTests`: дерево з теками і сторінка DDL в обох темах.

## Переклади (основне)

| English | Українська |
|---|---|
| views | подання |
| materialized views | матеріалізовані подання |
| functions | функції |
| procedures | процедури |
| triggers | тригери |
| sequences | послідовності |
| events | події |
| Show DDL | Показати DDL |
| Open in console | Відкрити в консолі |
| Refresh materialized view | Оновити матеріалізоване подання |
| Views are read-only in RowPeek. | Подання в RowPeek лише для читання. |
| Reset… | Скинути… |

(Назви тек — з малої літери, як наявні «колонки», «ключі».)

## Поза межами

Редагування функцій у формі (лише через консоль), налагодження процедур, редагування даних через оновлювані подання.

## Відхилення

- У поточному коді немає `DocumentKind`. Вкладка `DdlPage` використовує звичайний `AddTab`, а підтвердження змін — `SqlPreviewDialog` з повним SQL.
- `FolderNode` вимагає таблицю, тому теки схеми мають окремий тег `ObjectFolder` із тим самим оформленням. Під час читання каталогу один запит на схему рахує об’єкти, а розгортання теки читає назви. Таблиці, як і раніше, читаються разом із каталогом для пошуку.
- Для подань пропускаємо фізичні ідентифікатори рядків під час пагінації й експорту. Порядок без вибраного сортування визначає рушій.
- Дампи й Провідник використовують спільні запити SHOW CREATE та опис послідовностей. Для генерації SQL у консолі окремо додаються програми PostgreSQL і події MySQL.
