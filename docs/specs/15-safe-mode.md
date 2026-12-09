# 15. Safe mode для продакшну

Розмір: M · Залежності: 9 (вікно перегляду SQL), 11 (межі інструкцій — для показу лише тих, що змінюють дані)

## Навіщо

Найнебезпечніше в клієнті БД — випадковий `UPDATE` без `WHERE` чи збережена правка не в тій базі. TablePlus має «Safe mode» і позначку середовища. RowPeek уже має колір підключення (пункт 3) і read-only; бракує середнього рівня: «можна, але спершу спитай».

## Поведінка

### Профіль

1. У діалозі підключення (`ProfileDialog`), поруч із полем «Color», нове поле **«Environment»**: None (за замовчуванням), Local, Development, Staging, Production.
2. Під ним **«Safe mode»**: 
   - Off — без підтверджень;
   - Confirm changes — підтвердження перед SQL консолі, що змінює дані, і перед збереженням правок у таблиці, імпортом SQL/CSV і операціями Провідника, що змінюють дані;
   - Confirm every query — те саме плюс підтвердження перед **кожним** запуском консолі, навіть `SELECT`.
   
   Значення за замовчуванням залежить від середовища, поки користувач не вибрав сам: Production → Confirm changes, решта → Off. Явний вибір користувача зберігається й більше не перевизначається при зміні середовища.
3. Колір підключення не змінюється автоматично; але якщо вибрано Production і колір None, під полем з'являється тиха порада «Tip: give production connections a colour, e.g. red.» з кнопкою-посиланням «Use red».

### Позначка

4. Середовище, відмінне від None, видно:
   - у дереві Провідника після назви підключення — маленька мітка `PROD` / `STAGE` / `DEV` / `LOCAL` (шрифт 10, капітель, рамка 1 px, без заливки, кольором `Env.Production` тощо);
   - у заголовку вікна після назви підключення (там, де зараз кольорова риска);
   - у консолі поруч з вибором бази.
5. Нові ключі теми в обох словниках: `Env.Production` (червоний, як `Text.Error`), `Env.Staging` (помаранчевий), `Env.Development` (синій), `Env.Local` (сірий).

### Підтвердження в консолі

6. Перед виконанням (після визначення тексту за пунктом 11, перед `log.Start`): якщо safe mode вимагає — модальне вікно «Run on {connection}?»:
   - вгорі банер `Text.Warning`/`Env.Production`: «Production · {connection} · {database}»;
   - тіло — SQL лише для читання з підсвіткою; при Confirm changes показуються **інструкції, що змінюють дані** (за `ConsoleGuard.Changes`), решта згорнута рядком «+ N read-only statements»;
   - якщо серед них `UPDATE` або `DELETE` без `WHERE` — окреме червоне попередження «UPDATE without WHERE changes every row of {table}.»;
   - кнопки: «Cancel» (за замовчуванням, Esc і Enter) і «Run» (`danger`). Enter **не** підтверджує — лише клік або Alt+R, щоб звичка «Ctrl+Enter, Enter» не обходила захист.
7. Скасування: у журнал нічого; в історію запитів — запис з `Cancelled` і помилкою «Not confirmed (safe mode).»
8. Підтвердження не питається для SQL, що лише читає, при Confirm changes; для `SET`, `USE`, `BEGIN`, `COMMIT`, `ROLLBACK` — ніколи (вони в `ConsoleGuard.Reading`).

### Інші дії

9. Збереження правок таблиці: якщо перегляд SQL (пункт 9) увімкнено — це і є підтвердження, але з `danger: true` і банером середовища; якщо вимкнено — у safe mode перегляд показується все одно.
10. Імпорт SQL-файлу, імпорт CSV (пункт 13), «Очистити таблицю», «Видалити таблицю/схему»: ці діалоги вже підтверджують; додай у них банер середовища для Staging/Production. Нових вікон не потрібно.
11. Read-only підключення ігнорує safe mode (там і так нічого не змінюється).

## Технічний дизайн

- `Profile.cs`:
  ```csharp
  internal enum DeploymentTier { None, Local, Development, Staging, Production }
  internal enum SafeMode { Off, ConfirmChanges, ConfirmAll }
  // у record Profile, нові параметри в кінці:
  DeploymentTier Tier = DeploymentTier.None, SafeMode? Safety = null
  // null = за замовчуванням від Tier
  public SafeMode EffectiveSafety => Safety ?? (Tier == DeploymentTier.Production ? SafeMode.ConfirmChanges : SafeMode.Off);
  ```
  Не називай властивість `Environment` — вона затінить `System.Environment` у класі. У JSON enum зберігається назвою: познач обидва enum атрибутом `[JsonConverter(typeof(JsonStringEnumConverter<…>))]`, як `ConnectionColor` у `Profile.cs`; старі профілі читаються з None/null.
- Нове `SafeModeGate.cs` (без UI): `static bool NeedsConfirmation(Profile p, string sql)` і `static IReadOnlyList<string> ChangingStatements(Profile p, string sql)`, `static string? UnboundedWrite(string statement, Engine engine)` (назва таблиці для `UPDATE`/`DELETE` без `WHERE` поза дужками; `TRUNCATE` теж). Розбір інструкцій — через `SqlScriptReader`, як `ConsoleGuard.ReadOnlyTarget`.
- `ConsolePage`: `internal Func<SafeModeRequest, Task<bool>> ConfirmRun` (тести підміняють), за замовчуванням — вікно на основі `SqlPreviewDialog` з пункту 9 з параметрами `danger`, `warning`, `applyKey: "Run"`; додай у `SqlPreviewDialog` опцію `enterConfirms = false`.
- `DataPage.Submit` (пункт 9): `if (UiSettings.PreviewChanges || profile.EffectiveSafety != SafeMode.Off)` → перегляд з `danger` для Staging/Production.
- Мітка: невеликий метод `ConnectionColors.TierBadge(DeploymentTier)` → `Control?` поруч із `ConnectionColors.Slot`, використаний у дереві (`MainWindow`), заголовку вікна й консолі. У вкладки (`AddTab`) мітку не додавай: там уже є колір підключення.
- `ProfileDialog`: два `ComboBox`; при зміні Tier оновлюй Safe mode, лише якщо користувач його не чіпав у цьому діалозі й у профілі `Safety == null`.

## Тести

- `SafeModeGateTests`: класифікація інструкцій (SELECT, UPDATE з WHERE і без, DELETE без WHERE, `WITH … UPDATE`, `SET`), `UnboundedWrite` з підзапитом, що має `WHERE` (`UPDATE t SET a = (SELECT … WHERE …)` — без WHERE на верхньому рівні → попередження).
- `ProfileTests`: старий JSON без полів → None/Off; Production без явного вибору → ConfirmChanges; явний Off лишається Off.
- `ConsolePageTests` (SQLite): Production + `UPDATE` → `ConfirmRun` викликано, `false` → дані не змінились, у журналі нічого, в історії Cancelled; `SELECT` → без підтвердження; ConfirmAll → і `SELECT`; read-only підключення → не питає.
- `DataPageTests`: Production з вимкненим переглядом → перегляд усе одно показано.
- `ScreenshotTests`: діалог профілю з середовищем; вікно підтвердження з банером і попередженням без WHERE; дерево з мітками в обох темах.

## Переклади

| English | Українська |
|---|---|
| Environment | Середовище |
| Local | Локальне |
| Development | Розробка |
| Staging | Staging |
| Production | Продакшн |
| Safe mode | Безпечний режим |
| Off | Вимкнено |
| Confirm changes | Підтверджувати зміни |
| Confirm every query | Підтверджувати кожен запит |
| Tip: give production connections a colour, e.g. red. | Порада: позначте продакшн-підключення кольором, наприклад червоним. |
| Use red | Зробити червоним |
| Run on {0}? | Виконати на {0}? |
| + {0} read-only statements | + інструкцій лише для читання: {0} |
| UPDATE without WHERE changes every row of {0}. | UPDATE без WHERE змінить усі рядки {0}. |
| DELETE without WHERE deletes every row of {0}. | DELETE без WHERE видалить усі рядки {0}. |
| Run | Виконати |
| Not confirmed (safe mode). | Не підтверджено (безпечний режим). |

Мітки `PROD`, `STAGE`, `DEV`, `LOCAL` не перекладаються (як у TablePlus).

## Готово, коли

Production-підключення за замовчуванням питає перед кожною зміною даних із консолі й таблиці, показує саме ті інструкції й попереджає про UPDATE/DELETE без WHERE; Enter не підтверджує; мітка середовища видна в дереві, заголовку й консолі.

## Відхилення

У списку Safe mode є варіант «Автоматично» з назвою поточного рівня. Так можна явно вибрати Off навіть у локальному середовищі, а потім повернути автоматичний вибір. Попередження про запис без WHERE використовує наявний токенізатор SQL-форматера, який відрізняє SQL від літералів, коментарів і вкладених підзапитів.
