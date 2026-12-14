# 22. Імпорт та експорт підключень

Розмір: S · Залежності: немає

## Навіщо

Передати колезі набір підключень (dev, staging, prod) або перенести їх на інший комп'ютер — без паролів.

## Поведінка

### Експорт

1. Меню перемикача підключень (`MainWindow.SessionMenu`, там, де «New connection…») і контекстне меню порожнього місця Провідника: **«Export connections…»**.
2. Діалог: список усіх профілів з чекбоксами (іконка рушія, назва, `host:port/db` приглушено), поле фільтра, «Select all / none» (як у `ExportDialog` дампів — діє на видимі), чекбокс «Include SSH settings» (увімкнено), підпис «Passwords are never exported.» Кнопка «Export…» вимкнена, поки нічого не вибрано.
3. Файл `rowpeek-connections.json` (вибір через `SaveFilePickerAsync`). Після запису в рядку стану зеленим «Exported {n} connections to {file}».

### Імпорт

4. Ті самі меню: **«Import connections…»** → вибір файлу → діалог перегляду:
   - таблиця «Name | Engine | Server | Status», де статус: **New** (`Text.Success`), **Already exists — skipped** (`Text.Secondary`), **Renamed to „{name} (2)“** (`Text.Warning`);
   - чекбокс біля кожного (за замовчуванням увімкнено для New і Renamed, вимкнено для Already exists);
   - кнопка «Import {n}».
5. «Already exists» = профіль з тим самим рушієм, хостом (без урахування регістру), портом, користувачем, базою і SSH (хост, порт, користувач) — незалежно від назви. Такий профіль не дублюється.
6. Інший профіль з такою самою назвою → імпортується з назвою `{name} (2)` (або `(3)`, …).
7. Імпортовані профілі отримують **нові** `Id` (щоб ключі паролів у системному сховищі `RowPeek/<id>/…` не перетиналися), з'являються в Провіднику непід'єднаними. Пароль запитується при першому підключенні, як зараз.
8. Файл іншого формату чи пошкоджений → повідомлення «This is not a RowPeek connections file.» і нічого не імпортується.

## Формат файлу

```json
{
  "format": "rowpeek-connections",
  "version": 1,
  "exported": "2026-12-09T10:00:00+02:00",
  "connections": [ { …поля Profile як у profiles.json, без Id… } ]
}
```

- Поля — ті самі, що серіалізує `ProfileStore` (тобто `Profile` з його `JsonConverter`-ами), **крім** `Id`. Властивості з `[JsonIgnore]` (`Password`, `SshPassword`, `TunnelPort`) туди й так не потрапляють — перевір це тестом, а не на слово.
- Без «Include SSH settings» — `Ssh = null`.
- `SshSettings.Fingerprint` зберігається (ключ сервера, якому довіряє автор файлу; при зміні ключа RowPeek і так заблокує підключення, а «Забути» в налаштуваннях доступне).
- `SshSettings.KeyFile` зберігається як є; при імпорті, якщо файл ключа не існує, статус-рядок «SSH key file not found: {path}» жовтим, імпорт усе одно можливий.
- `ReadOnlySchemas`, колір, тайм-аути, параметри драйвера, середовище й safe mode (пункт 15) — зберігаються.
- `SavePassword` зберігається як налаштування, але паролів немає.
- Невідомі поля (з новішої версії) ігноруються; `version > 1` → попередження «Made by a newer RowPeek; some settings may be lost.», імпорт можливий.

## Технічний дизайн

- Новий `ConnectionTransfer.cs` (без UI):
  ```csharp
  internal enum ImportStatus { New, Exists, Renamed }
  internal sealed record ImportCandidate(Profile Profile, ImportStatus Status, string? Note);
  internal static class ConnectionTransfer
  {
      public static string Export(IEnumerable<Profile> profiles, bool includeSsh);
      public static IReadOnlyList<ImportCandidate> Plan(string json, IReadOnlyList<Profile> existing); // FormatException on a foreign file
      public static bool SameServer(Profile a, Profile b);
  }
  ```
  Серіалізація — тими самими `JsonSerializerOptions`, що в `ProfileStore` (винеси їх у `internal static` поле, якщо вони зараз локальні).
- Діалоги — `ConnectionTransferDialogs.cs` за зразком `ExportDialog` (`DumpDialogs.cs`).
- Імпорт: `ProfileStore.Save` для кожного вибраного, потім оновлення дерева (як після створення профілю).

## Тести

`ConnectionTransferTests`: експорт не містить пароля, SSH-пароля й `Id` (перевір рядок JSON на відсутність тестових паролів); round trip; дубль за сервером → Exists; та сама назва з іншим сервером → Renamed `(2)`, `(3)`; без SSH; чужий JSON → `FormatException`; новіша версія → попередження; нові `Id`.

`ScreenshotTests`: діалоги експорту й імпорту з трьома статусами в обох темах.

## Переклади

| English | Українська |
|---|---|
| Export connections… | Експортувати підключення… |
| Import connections… | Імпортувати підключення… |
| Include SSH settings | Включити налаштування SSH |
| Passwords are never exported. | Паролі ніколи не експортуються. |
| Export… | Експортувати… |
| Exported {0} connections to {1} | Експортовано підключень: {0} у {1} |
| New | Нове |
| Already exists — skipped | Вже є — пропущено |
| Renamed to „{0}“ | Перейменовано на «{0}» |
| Import {0} | Імпортувати ({0}) |
| This is not a RowPeek connections file. | Це не файл підключень RowPeek. |
| Made by a newer RowPeek; some settings may be lost. | Створено новішою версією RowPeek; частина налаштувань може загубитися. |
| SSH key file not found: {0} | Файл SSH-ключа не знайдено: {0} |
| Server | Сервер |
| Status | Стан |

## Готово, коли

Вибрані підключення експортуються в JSON без паролів і імпортуються на іншій машині без дублів, з новими Id.

## Відхилення

План повертає також ознаку новішої версії, а кандидат зберігає початкову назву для перегляду. `ProfileStore.Import` повторно перевіряє дублікати під блокуванням і записує всі вибрані профілі за одну заміну файлу. Обидва серіалізатори використовують стандартні параметри System.Text.Json. Паролі з додаткових параметрів драйвера також виключаються.
