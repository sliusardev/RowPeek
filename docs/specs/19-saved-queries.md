# 19. Збережені запити

Розмір: M · Залежності: немає

## Навіщо

Історія (пункт 5) пам'ятає все підряд. Потрібні ще й іменовані запити, до яких повертаються: «звіт по замовленнях за місяць», «знайти користувача за email».

## Поведінка

### Зберегти

1. У консолі: кнопка «Save query» (іконка — закладка) і **Ctrl+Shift+S**. Ctrl+S у консолі лишається за «Submit changes» редагованого результату (пункт 18).
2. Що зберігається: виділення, якщо є; інакше весь текст консолі.
3. Діалог «Save query»: Name (обов'язкове; за замовчуванням — перший рядок SQL без ключових слів, до 60 символів), Folder (`ComboBox` з можливістю ввести нову; вкладеність через `/`, наприклад `Reports/Monthly`), Scope: «Only for {connection}» (за замовчуванням) / «For all connections», чекбокс «Remember database {db}» (якщо в консолі вибрано базу). Збереження з наявною назвою в тій самій теці й області — питання «Replace „{name}“?».
4. Якщо консоль відкрито із збереженого запиту і текст змінено, «Save query» одразу перезаписує його без діалогу (рядок стану «Saved „{name}“»), а «Save as…» (в меню кнопки) відкриває діалог.

### Знайти й використати

5. Кнопка «Saved queries» (іконка — стос закладок) у консолі і пункт «Saved queries…» в контекстному меню підключення відкривають вікно **«Saved queries»** (за зразком `HistoryWindow`, той самий стиль і розміри):
   - ліворуч дерево: теки → запити; зверху поле пошуку (за назвою і текстом SQL, без урахування регістру), фільтр «This connection» / «All connections» (за замовчуванням — запити цього підключення плюс загальні);
   - праворуч: назва, область, база, дата зміни, SQL з підсвіткою (лише читання);
   - дії: «Insert into console» (Enter, подвійний клік) і «Run» (Ctrl+Enter) — як в історії (`HistoryChoice` → `ConsolePage.UseHistory`: вставка в кінець, виділення, вибір бази); «Open in new console»; «Rename» (F2), «Move to folder…», «Delete» (Delete, з підтвердженням), «Copy SQL».
6. У Провіднику під кожним підключенням **немає** окремого вузла (щоб не роздувати дерево); доступ через меню підключення і консоль.

### Зберігання

7. Файл `saved-queries.json` у теці даних. Запити, прив'язані до підключення, видаляються разом з профілем (з попередженням у діалозі видалення профілю: «and {n} saved queries»). Імпорт/експорт підключень (пункт 22) запити не переносить.
8. Запис атомарний (тимчасовий файл + `File.Move`), пошкоджений файл не валить застосунок: перейменовується в `saved-queries.json.bad-<дата>` і в журнал іде попередження.

## Технічний дизайн

- Новий `SavedQueries.cs`:
  ```csharp
  internal sealed record SavedQuery(Guid Id, string Name, string Folder, string Sql, Guid? ConnectionId, string? Database,
      DateTimeOffset Created, DateTimeOffset Updated);
  internal sealed class SavedQueries(string path)
  {
      public static SavedQueries Default { get; }       // AppPaths.DataDirectory/saved-queries.json
      public IReadOnlyList<SavedQuery> All();
      public SavedQuery Save(SavedQuery query);          // insert or replace by Id
      public SavedQuery? Find(string name, string folder, Guid? connectionId);
      public void Delete(Guid id);
      public void ForgetConnection(Guid connectionId);
      public IReadOnlyList<SavedQuery> Search(string? text, Guid? connectionId, bool includeShared);
  }
  ```
  За зразком `QueryHistory` (файл, блокування, тестовий шлях через конструктор).
- `SavedQueriesWindow.cs` — за зразком `HistoryWindow.cs`; повертає `SavedChoice(SavedQuery Query, bool Run, bool NewConsole)`.
- `ConsolePage`: нові кнопки; поле `SavedQuery? source` для п. 4; `ConsolePage` отримує `SavedQueries?` у конструкторі, як `QueryHistory`.
- `MainWindow`: пункт меню підключення, відкриття нової консолі з текстом (`NewConsole(s, …, text)`), `ForgetConnection` при видаленні профілю.
- Назва вкладки консолі, відкритої із збереженого запиту, — назва запиту замість `console_N`.

## Тести

- `SavedQueriesTests`: збереження/заміна/пошук/видалення, області (підключення vs усі), теки з `/`, пошкоджений файл, `ForgetConnection`.
- `ConsolePageTests`: Ctrl+Shift+S з виділенням → збережено лише виділене; повторне збереження відкритого запиту без діалогу; вставка з вікна як з історії.
- `ScreenshotTests`: діалог збереження і вікно списку в обох темах.

## Переклади

| English | Українська |
|---|---|
| Save query | Зберегти запит |
| Save query (Ctrl+Shift+S) | Зберегти запит (Ctrl+Shift+S) |
| Save as… | Зберегти як… |
| Saved queries | Збережені запити |
| Saved queries… | Збережені запити… |
| Folder | Тека |
| Only for {0} | Лише для {0} |
| For all connections | Для всіх підключень |
| Remember database {0} | Запам'ятати базу {0} |
| Replace „{0}“? | Замінити «{0}»? |
| Saved „{0}“ | Збережено «{0}» |
| This connection | Це підключення |
| All connections | Усі підключення |
| Open in new console | Відкрити в новій консолі |
| Rename | Перейменувати |
| Move to folder… | Перемістити в теку… |
| and {0} saved queries | і збережені запити: {0} |

## Готово, коли

Запит зберігається під назвою в теці, знаходиться пошуком і вставляється чи виконується одним кліком; дані переживають перезапуск і видаляються разом з профілем.

## Відхилення

Для вибору теки використано Avalonia AutoCompleteBox, щоб можна було вводити новий шлях і вибирати наявний зі списку. Вставка з історії та зі збережених запитів використовує спільну функцію InsertSql без створення штучного запису історії. Якщо відкритий запит видалили або змінили його SQL в іншій вкладці, збереження знову відкриває діалог, щоб не затерти чужі правки.
