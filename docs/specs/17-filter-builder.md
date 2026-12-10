# 17. Фільтр-конструктор

Розмір: M · Залежності: немає

## Навіщо

Вільний `WHERE` зручний тим, хто знає SQL. Для швидкого фільтра без набору тексту (і без помилок у лапках) TablePlus має рядки «колонка / оператор / значення».

## Поведінка

1. Поруч з полем `WHERE` на сторінці таблиці — кнопка-перемикач «Filter builder» (іконка — лійка з плюсом). Вона розгортає під рядком `WHERE | ORDER BY` смугу з умовами (не спливне вікно — смуга лишається, поки її не згорнули; стан згортання глобальний, `UiSettings.FilterBuilderOpen`).
2. Кожна умова — рядок:
   - з другої умови — `ComboBox` «AND» / «OR»;
   - `ComboBox` колонки (з пошуком за набором: `IsTextSearchEnabled`), з іконкою ключа для PK;
   - `ComboBox` оператора: `=`, `≠`, `<`, `≤`, `>`, `≥`, `contains`, `does not contain`, `starts with`, `ends with`, `LIKE`, `NOT LIKE`, `IN`, `NOT IN`, `BETWEEN`, `IS NULL`, `IS NOT NULL`, `is empty` (`= ''`), `is not empty`;
   - поле значення (для `BETWEEN` — два поля; для `IN` — одне поле, значення через кому; для `IS NULL` тощо — поля немає);
   - кнопка «−» (видалити умову).
3. Під умовами — «+ Condition», «Apply» (основна, також Enter у будь-якому полі) і «Clear».
4. **Apply** записує згенерований текст у поле `WHERE` і застосовує фільтр, як ручне введення (`DataPage.ApplyFilters`). Текст видно й можна правити далі вручну.
5. Якщо користувач змінив `WHERE` вручну після останнього Apply, над умовами з'являється тихий рядок `Text.Warning`: «The WHERE text was edited by hand; Apply will replace it.» Розбирати довільний текст назад в умови **не потрібно**.
6. Порожні умови (без колонки або без значення там, де воно потрібне) при Apply ігноруються; якщо всі порожні — `WHERE` очищається.
7. Умови живуть, поки відкрита вкладка (не зберігаються між запусками).
8. Меню фільтра за значенням із заголовка колонки (наявне) лишається як є.

## Генерація тексту

- Колонка — `DataPage.FilterIdentifier(name)`.
- Значення: для числових колонок (`TableSql.IsNumeric(types[i])`) — число як ввели, якщо воно розбирається інваріантно (крапка як роздільник; кома в полі замінюється на крапку). Нечислове значення в числовій колонці — поле підсвічується червоним, Apply вимкнений. Для булевих — `TRUE`/`FALSE` з `ComboBox` замість поля. Для решти — рядковий літерал `'…'` з подвоєнням `'` (так, як `FilterLiteral`). Дати — як рядок `'2026-12-09'` (рушії приводять самі).
- `contains` → `col LIKE '%v%'`, `starts with` → `LIKE 'v%'`, `ends with` → `LIKE '%v'`. Символи `%` і `_` у значенні — екранування: додай `ESCAPE` лише якщо `TableSql.Predicate` його пропускає; інакше (простіше) не екрануй і напиши в підказці оператора «% and _ in the value are wildcards». Перевір, що `Predicate` приймає `NOT LIKE`, `IN (…)`, `BETWEEN … AND …`, `IS NOT NULL` — це ключові слова з його списку `Operators`; додай відсутні.
- PostgreSQL і `contains` для нерядкових колонок (число, uuid): `LIKE` по числу в PostgreSQL падає. Для нерядкових колонок у PostgreSQL генеруй `CAST(col AS TEXT) LIKE …`, якщо `Predicate` приймає `CAST`; інакше не пропонуй текстові оператори для нерядкових колонок у PostgreSQL. Вибери одне і зафіксуй у «Відхиленнях».
- Поєднання: умови з'єднуються по порядку `AND`/`OR` без додаткових дужок — SQL сам дає `AND` пріоритет, і саме цей текст виконується, тож користувач бачить точну логіку. Якщо серед умов є і `AND`, і `OR`, під смугою підказка: «AND is applied before OR.»
- Безпека: згенерований текст проходить той самий `TableSql.Predicate`, що й ручний, тобто значення все одно передаються параметрами. Генератор не повинен створювати нічого, що `Predicate` відкидає, — це перевіряє тест.

## Технічний дизайн

- Чиста частина — новий `FilterBuilder.cs`:
  ```csharp
  internal enum FilterOp { Eq, Ne, Lt, Le, Gt, Ge, Contains, NotContains, StartsWith, EndsWith, Like, NotLike, In, NotIn, Between, IsNull, IsNotNull, IsEmpty, IsNotEmpty }
  internal sealed record FilterCondition(bool Or, string Column, FilterOp Op, string? Value, string? Value2);
  internal static class FilterBuilder
  {
      public static string? Problem(FilterCondition c, Type columnType);        // null when fine
      public static string Where(IEnumerable<FilterCondition> conditions, Func<string, Type> typeOf, Engine engine);
  }
  ```
- UI — `FilterBuilderBar : StackPanel` у тому ж файлі або в `DataPage`; DataPage дає їй `columns`, `types`, `keys` і колбек `Apply(string where)`.

## Тести

- `FilterBuilderTests`: кожен оператор для числової, рядкової, булевої колонки; лапки в значенні; `IN` з пробілами; кома в числі; порожні умови; AND/OR; **кожен** згенерований текст проходить `TableSql.Predicate` для кожного рушія без винятку.
- `DataPageTests` (SQLite): дві умови → текст у полі `WHERE` і правильні рядки; ручна правка → попередження; Clear.
- `EngineTests` (live): `contains` по числовій колонці на PostgreSQL (обраний варіант з «Генерації»), `BETWEEN` по датах на MySQL і PostgreSQL.
- `ScreenshotTests`: смуга з трьома умовами в обох темах.

## Переклади

| English | Українська |
|---|---|
| Filter builder | Конструктор фільтра |
| + Condition | + Умова |
| contains | містить |
| does not contain | не містить |
| starts with | починається з |
| ends with | закінчується на |
| is empty | порожнє |
| is not empty | не порожнє |
| Clear | Очистити |
| The WHERE text was edited by hand; Apply will replace it. | Текст WHERE змінено вручну; «Застосувати» його замінить. |
| AND is applied before OR. | AND виконується раніше за OR. |
| % and _ in the value are wildcards | % і _ у значенні — шаблони |
| Not a number | Не число |

## Готово, коли

Фільтр збирається з умов без набору SQL, текст видно у `WHERE`, і він завжди приймається парсером фільтра на всіх рушіях.

## Відхилення

Текстові оператори доступні для рядкових колонок. Парсер не підтримує `CAST`, а PostgreSQL вимагає текст для `LIKE`. У полі шаблону символи `%` і `_` мають значення SQL-шаблонів, про що повідомляє підказка.
