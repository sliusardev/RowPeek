# 24. Процеси й користувачі сервера

Розмір: L (раджу 2 коміти: процеси → користувачі) · Залежності: 9 (вікно перегляду SQL) бажано

## Навіщо

Знайти й зупинити запит, що висить, побачити, хто підключений, створити користувача для сервісу й дати йому права — без ручного SQL. TablePlus і DataGrip мають це в меню сервера.

SQLite не має ні сесій, ні користувачів: для нього цих пунктів меню немає.

## А. Процеси (сесії)

### Поведінка

1. Контекстне меню підключення (MySQL, PostgreSQL): **«Server sessions»**. Відкриває документ-вкладку «sessions [@connection]» (новий тип документа поруч із таблицею й консоллю, іконка — пульс/список).
2. Панель інструментів: «Refresh» (F5), «Auto refresh» (`ComboBox`: Off / 2 s / 5 s / 10 s; за замовчуванням Off), «Hide idle» (чекбокс, увімкнено), «Only my user» (вимкнено), поле фільтра (за користувачем, базою, текстом запиту).
3. Сітка (`ResultGrid`, лише читання, сортування за колонками):
   - MySQL: Id, User, Host, Database, Command, Time (s), State, Query;
   - PostgreSQL: PID, User, Client, Database, Application, State, Wait, Duration, Query.
   Тривалість понад 60 с — `Text.Warning`, понад 10 хв — `Text.Error`. Власна сесія RowPeek позначена «(this connection)» приглушено.
4. Виділений рядок: кнопки й контекстне меню **«Cancel query»** і **«Kill session»** (`danger`), «Copy query», «Open query in console».
   - Підтвердження для обох: «Cancel the query of session {id} ({user})?» / «Close session {id} ({user})? Its open transaction is rolled back.»
   - Власну сесію RowPeek і сесію, через яку працює ця вкладка, перервати не можна (пункти вимкнені з підказкою).
5. Панель значення (Shift+Enter) показує повний текст запиту.
6. Помилка прав («Access denied», «must be a superuser or have the same role») — у рядку стану червоним, без розриву з'єднання.
7. Read-only підключення: перегляд можна, перервати — теж (це не змінює даних), але з тим самим підтвердженням.

### SQL

- MySQL перелік: `SELECT ID, USER, HOST, DB, COMMAND, TIME, STATE, INFO FROM information_schema.PROCESSLIST` (на MySQL 8.0.22+ можна `performance_schema.processlist`, але `information_schema` працює скрізь, включно з MariaDB); «idle» = `COMMAND = 'Sleep'`; власна — `CONNECTION_ID()`.
  Скасувати: `KILL QUERY {id}`; закрити: `KILL {id}` (id — ціле число з сітки, параметром не передається, тож перевір, що це `long`).
- PostgreSQL перелік: `SELECT pid, usename, client_addr, client_port, datname, application_name, state, wait_event_type, wait_event, now() - query_start AS duration, query FROM pg_stat_activity WHERE backend_type = 'client backend'`; «idle» = `state = 'idle'`; власна — `pg_backend_pid()`.
  Скасувати: `SELECT pg_cancel_backend(@pid)`; закрити: `SELECT pg_terminate_backend(@pid)`; результат `false` → «The session was not found or you lack the rights.»
- Запити переліку йдуть через `work` сесії (`MainWindow.Work`). Під час Auto refresh наступне оновлення не починається, поки попереднє не завершилось; коли вкладка не видима — авто-оновлення на паузі.

## Б. Користувачі й права

### Поведінка

8. Контекстне меню підключення: **«Users and roles»**. Документ-вкладка з двома частинами: ліворуч список користувачів/ролей, праворуч — деталі вибраного.
9. Список:
   - MySQL: `User@Host`, плагін автентифікації, заблокований, термін пароля; з `mysql.user` (потрібні права на читання `mysql.user`; без них — пояснення «Reading users needs SELECT on mysql.user.»).
   - PostgreSQL: ролі з `pg_roles` (без `pg_*` системних, перемикач «Show system roles»): login так/ні, superuser, createdb, createrole, replication, valid until, членство в ролях.
10. Деталі: «Privileges» — таблиця «Object | Privileges» (MySQL: `SHOW GRANTS FOR 'u'@'h'` розкладені на рядки; PostgreSQL: права на бази `has_database_privilege`, схеми й таблиці з `information_schema.role_table_grants` / `aclexplode` для схем), плюс сирий текст грантів (MySQL) у згортці «Show GRANT statements».
11. Дії (усі через вікно перегляду SQL пункту 9: користувач бачить точний SQL і натискає «Apply»):
    - **«New user…»**: Name, Host (MySQL, за замовчуванням `%`), Password + Repeat, для PostgreSQL — чекбокси Login (так), Create DB, Create role, Superuser; для MySQL — «Require TLS». SQL:
      - MySQL: `CREATE USER 'name'@'host' IDENTIFIED BY '…' [REQUIRE SSL];`
      - PostgreSQL: `CREATE ROLE "name" LOGIN PASSWORD '…' [CREATEDB] [CREATEROLE] [SUPERUSER];`
    - **«Grant privileges…»**: рівень (сервер/усі бази · база · таблиця), об'єкт (вибір зі списку баз/таблиць підключення), чекбокси прав (MySQL: SELECT, INSERT, UPDATE, DELETE, CREATE, DROP, ALTER, INDEX, EXECUTE, ALL PRIVILEGES; PostgreSQL: для бази CONNECT, CREATE, TEMPORARY; для схеми USAGE, CREATE; для таблиць SELECT, INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER, ALL), «With grant option». Генерує `GRANT …` (і для PostgreSQL «усі таблиці схеми» — `GRANT … ON ALL TABLES IN SCHEMA "s" TO "u"` плюс опційно `ALTER DEFAULT PRIVILEGES`).
    - **«Revoke…»** з рядка прав — `REVOKE …` тих самих прав.
    - **«Change password…»**: `ALTER USER 'u'@'h' IDENTIFIED BY '…'` / `ALTER ROLE "u" PASSWORD '…'`.
    - **«Drop user…»**: підтвердження з уведенням імені (як видалення таблиці, `DropDialog`-стиль); PostgreSQL — попередження, що роль, яка володіє об'єктами, не видаляється (`REASSIGN OWNED`/`DROP OWNED` — не робимо автоматично, лише текст помилки сервера).
12. Паролі в SQL: у вікні перегляду пароль показується як `'••••••'` і кнопка «Copy SQL» копіює теж з маскою; реальний SQL з паролем виконується, але **в журнал пишеться маскований текст**. Історія консолі ці дії не записує (вони не з консолі).
13. Read-only підключення: перегляд можна, дії — ні (кнопки вимкнені з поясненням).

### Технічний дизайн

- Новий `ServerOps.cs` (без UI, як `SchemaOps`): усі запити й генерація SQL для обох рушіїв: `Sessions(...)`, `Cancel(...)`, `Kill(...)`, `Users(...)`, `Privileges(...)`, `CreateUserSql(...)`, `GrantSql(...)`, `RevokeSql(...)`, `PasswordSql(...)`, `DropUserSql(...)`. Назви лапкуються `Profile.Quote` / рядкові літерали MySQL-акаунтів — `SqlLiteral.Text(engine, …)`. Пароль не можна передати параметром у DDL — він іде літералом через `SqlLiteral.Text`; маскування для показу — окрема функція `Masked(sql)` або генератор повертає пару (`Sql`, `Display`).
- Нові документи: `SessionsPage.cs`, `UsersPage.cs`. `MainWindow.Document` зараз `(Session, TableName?)`, де `null` = консоль. Додай вид документа, наприклад `Document(Session Session, TableName? Table, DocumentKind Kind = DocumentKind.Auto)`, і `AddTab` бере назву й іконку з виду. Перевір усі місця, що вважають `Table == null` консоллю (`grep -n "Table: null\|Table == null\|Table is null" MainWindow*.cs`).
- Нові іконки в `ButtonIcons` (контурні, у стилі наявних).

## Тести

- `ServerOpsTests` (без бази): SQL створення/грантів/відкликання/пароля/видалення для обох рушіїв з незвичними іменами (`o'brien`, `user"x`, `%` хост), маскування пароля в `Display`.
- `EngineTests` (live MySQL і PostgreSQL):
  - друге з'єднання виконує `SELECT SLEEP(30)` / `pg_sleep(30)`; «Cancel query» перериває його (запит завершується помилкою скасування за < 5 с), сесія жива; «Kill session» закриває її;
  - власна сесія в списку позначена, перервати її не можна;
  - створити користувача `rowpeek_u1` з паролем, дати SELECT на таблицю `rowpeek_check`, підключитися ним і прочитати таблицю, відкликати, переконатися в відмові, видалити користувача (прибрати в `finally`);
  - у журналі немає пароля.
- `ScreenshotTests`: вкладка сесій і вкладка користувачів з відкритою формою «Grant» в обох темах.

## Переклади

| English | Українська |
|---|---|
| Server sessions | Сесії сервера |
| Auto refresh | Автооновлення |
| Hide idle | Ховати неактивні |
| Only my user | Лише мій користувач |
| (this connection) | (це підключення) |
| Cancel query | Скасувати запит |
| Kill session | Закрити сесію |
| Copy query | Копіювати запит |
| Open query in console | Відкрити запит у консолі |
| Cancel the query of session {0} ({1})? | Скасувати запит сесії {0} ({1})? |
| Close session {0} ({1})? Its open transaction is rolled back. | Закрити сесію {0} ({1})? Її відкриту транзакцію буде відкочено. |
| The session was not found or you lack the rights. | Сесію не знайдено або бракує прав. |
| Users and roles | Користувачі й ролі |
| Show system roles | Показувати системні ролі |
| Privileges | Права |
| Show GRANT statements | Показати інструкції GRANT |
| New user… | Новий користувач… |
| Grant privileges… | Надати права… |
| Revoke… | Відкликати… |
| Change password… | Змінити пароль… |
| Drop user… | Видалити користувача… |
| Repeat password | Повторіть пароль |
| Require TLS | Вимагати TLS |
| With grant option | З правом передачі (GRANT OPTION) |
| Reading users needs SELECT on mysql.user. | Щоб читати користувачів, потрібне право SELECT на mysql.user. |

(Колонки сіток — назви з каталогу, не перекладаються, крім заголовків, які RowPeek формує сам.)

## Готово, коли

На MySQL і PostgreSQL видно сесії з поточними запитами й їх можна скасувати чи закрити; видно користувачів і їхні права, можна створити користувача, змінити пароль, надати й відкликати права через перегляд SQL; паролі ніде не потрапляють у журнал.

## Відхилення

- Вид вкладки визначається за типом сторінки в `TabItem.Content`. Перевірки консолі вже використовують `ConsolePage`, тому окреме поле в `Document` не потрібне.
- Для MySQL у live-тесті використано `SELECT 1 WHERE SLEEP(30)=0`. Окремий `SELECT SLEEP(30)` після переривання повертає 1, а в умові запиту скасування дає помилку.
- Імена облікових записів і паролі екрануються подвоєнням апострофів. Для значень зі зворотною скісною рискою використовується PostgreSQL `E'…'` або подвоєння рисок у MySQL. Якщо в MySQL увімкнено `NO_BACKSLASH_ESCAPES`, виконання таких команд заблоковано.
