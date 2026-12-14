# 21. Підключення з URL

Розмір: S · Залежності: немає

## Навіщо

Рядки підключення приходять як URL: з `.env`, Heroku, Railway, Supabase, docker-compose. Заповнювати п'ять полів руками — повільно й з помилками.

## Поведінка

### Вставити URL

1. У діалозі підключення (`ProfileDialog`) першим рядком — поле **«URL»** з плейсхолдером `postgres://user:password@host:5432/database` і кнопкою «Fill fields» праворуч.
2. Вставка в поле (або Enter, або кнопка) розбирає URL і заповнює поля: рушій, хост, порт, користувач, пароль (у поле пароля сесії), база, TLS і перевірка сертифіката, додаткові параметри драйвера. Порожні частини URL залишають поля без змін, **крім** порту: його нема → порт рушія за замовчуванням.
3. Помилка розбору — червоний рядок під полем («Not a connection URL: unknown scheme „http“.» тощо), поля не змінюються.
4. Також: вставка URL у поле **Host** (Ctrl+V тексту, що починається з відомої схеми `…://`) робить те саме — люди часто вставляють туди.
5. Поле URL не зберігається в профілі — це лише засіб заповнення.

### Копіювати як URL

6. Контекстне меню підключення: «Copy as URL». Копіює URL **без пароля** (`postgres://user@host:5432/db?sslmode=verify-full`). Якщо в профілі SSH — після копіювання в рядку стану: «Copied. The SSH tunnel is not part of the URL.» (`Text.Warning`).
7. SQLite: `sqlite:///absolute/path/to/file.db` (на Windows `sqlite:///C:/data/file.db`).

## Формат

| Схема | Рушій | Порт за замовчуванням |
|---|---|---|
| `postgres://`, `postgresql://` | PostgreSQL | 5432 |
| `mysql://`, `mariadb://`, `mysql2://` | MySQL | 3306 |
| `sqlite://`, `sqlite3://`, `file:` | SQLite | — |

- `user:password@` — percent-декодування (`%40` → `@`); пароль без користувача неможливий.
- Хост: імена, IPv4, IPv6 у дужках `[::1]`. Кілька хостів через кому (PostgreSQL failover) — беремо перший і показуємо попередження «Only the first host is used.»
- Шлях `/db` — база; без шляху — порожнє поле бази (рушій візьме за замовчуванням). Для MySQL/PostgreSQL percent-декодування назви.
- Query-параметри:
  - PostgreSQL `sslmode`: `disable` → TLS вимкнено; `allow`, `prefer`, `require` → TLS увімкнено, перевірка сертифіката вимкнена; `verify-ca`, `verify-full` → TLS увімкнено з перевіркою.
  - MySQL `ssl-mode` / `sslmode` (`DISABLED`, `PREFERRED`, `REQUIRED`, `VERIFY_CA`, `VERIFY_IDENTITY`) і `ssl=true|false` — так само.
  - `connect_timeout` / `connectTimeout` → тайм-аут підключення.
  - `sslrootcert`, `sslcert`, `sslkey` (PostgreSQL) і `ssl-ca`, `ssl-cert`, `ssl-key` (MySQL) → поля клієнтського сертифіката, якщо пункт 23 вже зроблено; інакше — у попередження «Ignored: sslcert».
  - Інші параметри → «Additional driver parameters» (`ключ=значення`), **якщо** `DriverParameters.Problem(engine, key, value)` не повертає проблему; невідомі — у попередження «Ignored: a, b» (не помилка).
  - Ключі, які RowPeek задає сам (`DriverParameters` → зарезервовані), — ігноруються з попередженням.
- Профіль у URL при «Copy as URL»: `scheme://user@host:port/database?sslmode=…` (лише якщо TLS увімкнено), плюс параметри драйвера (percent-кодування). Назва профілю, колір, read-only, SSH у URL не потрапляють.

## Технічний дизайн

- Новий `ConnectionUrl.cs` (без UI):
  ```csharp
  internal sealed record ParsedUrl(Engine Engine, string Host, int Port, string User, string Password, string Database,
      bool Tls, bool VerifyServer, int? ConnectTimeout, IReadOnlyDictionary<string, string> Parameters, IReadOnlyList<string> Warnings);
  internal static class ConnectionUrl
  {
      public static bool LooksLikeUrl(string text);
      public static ParsedUrl Parse(string url);              // FormatException with a translated message
      public static string Format(Profile profile);           // never includes a password
  }
  ```
  Розбирай вручну або через `Uri` з обережністю: `Uri` не любить `mysql2://` і порожній хост у `sqlite:///`. Простий власний розбір надійніший — `scheme://[user[:pass]@]host[:port][/db][?query]`.
- `ProfileDialog`: поле URL, обробник вставки в `Host` (`TextBox.PastingFromClipboard` або перевірка в `TextChanged`, якщо весь текст — URL), заповнення наявних контролів, показ попереджень (`Text.Warning`) під полем.
- `MainWindow.ContextMenuFor` (вузол підключення): пункт «Copy as URL» → `TopLevel.Clipboard.SetTextAsync(ConnectionUrl.Format(profile))`.
- Пароль з URL: потрапляє в поле пароля діалогу. Чи зберігати його — вирішує наявна опція «Save passwords» (тобто `Secrets`), як для введеного вручну.

## Тести

`ConnectionUrlTests`: усі схеми; percent-кодування в користувачі/паролі/базі; IPv6; без порту; без бази; кожне значення `sslmode`/`ssl-mode`; невідомі й зарезервовані параметри → попередження; кілька хостів; помилки (невідома схема, порожній хост, порт не число, порт > 65535); `sqlite:///C:/x.db` і `sqlite:///home/u/x.db`; round trip `Parse(Format(p))` дає ті самі поля (крім пароля).

`ProfileTests` / UI: вставка URL у поле URL і в Host заповнює поля; «Copy as URL» не містить пароля.

`ScreenshotTests`: діалог підключення з полем URL і попередженням (додай у `Render_every_dialog`).

## Переклади

| English | Українська |
|---|---|
| URL | URL |
| Fill fields | Заповнити поля |
| Not a connection URL: unknown scheme „{0}“. | Це не URL підключення: невідома схема «{0}». |
| Not a connection URL: {0} | Це не URL підключення: {0} |
| The port must be a number from 1 to 65535. | Порт має бути числом від 1 до 65535. |
| Only the first host is used. | Використано лише перший хост. |
| Ignored: {0} | Пропущено: {0} |
| Copy as URL | Копіювати як URL |
| Copied. The SSH tunnel is not part of the URL. | Скопійовано. SSH-тунель не входить в URL. |

## Готово, коли

URL трьох рушіїв заповнює діалог підключення, «Copy as URL» дає URL без пароля, який знову розбирається в той самий профіль.

## Відхилення

- Без шляху парсер повертає порожню назву бази. Діалог залишає попереднє значення, як і для інших пропущених полів, окрім порту. Ознака `HasTls` відрізняє пропущений режим TLS від явного вимкнення.
- Поле URL маскує введений текст і очищається після успішного розбору. Вставка в Host обробляється до зміни тексту, тому URL з паролем не потрапляє в історію редагування хоста.
- Під час копіювання додається `connect_timeout`, якщо значення відрізняється від стандартного. Параметри драйвера з паролями пропускаються.
