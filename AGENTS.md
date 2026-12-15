# AGENTS.md — як працювати в RowPeek

Цей файл для AI-агентів (Codex, Claude Code та інших), які продовжують розробку. Спершу прочитай його, потім [`docs/specs/README.md`](docs/specs/README.md).

## Що це

RowPeek — десктопний клієнт баз даних на C# (.NET 10) і Avalonia 11.3 для PostgreSQL, MySQL (і MariaDB/Percona) та SQLite, у стилі DataGrip. Загальна специфікація й поточний стан функцій — у [`SPEC.md`](SPEC.md). Детальні спеки наступних задач — у [`docs/specs/`](docs/specs/).

## Порядок роботи

1. Бери **перший незроблений пункт** з таблиці в `docs/specs/README.md`, по одному. Не берися за кілька пунктів одночасно.
2. Прочитай його спеку повністю, потім код, який вона згадує. Спека описує намір і рекомендовану будову; якщо код уже інший, ніж у спеці, правильний код, а не спека. Тоді відійди від спеки і коротко запиши це в розділі «Відхилення» наприкінці файлу спеки.
3. Спершу напиши тести (xUnit + Avalonia.Headless), потім код. Запускай тести лише наприкінці задачі після реалізації та рев’ю, ніколи на початку. Тести мають покривати всі три рушії: SQLite працює завжди, MySQL і PostgreSQL — live-тестами `EngineTests` з `ROWPEEK_ENGINES=1`.
4. Перевір вигляд у темній і світлій темах: додай новий екран чи діалог у `ScreenshotTests` (PNG пишуться в `TestResults/screens`) і подивись на картинки.
5. Після кожної задачі перед комітом проведи код-рев’ю змін. Перевір відповідність спеці, крайові випадки, безпеку й покриття тестами. Виправ знайдені проблеми та повторно запусти тести.
6. Коли пункт зроблено й усі тести зелені:
   - познач його `[x]` у `SPEC.md` (розділ «Наступні задачі») і допиши туди 1–3 речення про те, як воно працює, у стилі сусідніх пунктів;
   - познач «Готово» в таблиці `docs/specs/README.md`;
   - зроби коміт на `main` і запуш його в `origin` (гілки й PR не потрібні).
7. Повідомлення коміту англійською, у стилі історії (`feat: …`, `fix: …`, `docs: …`), одним рядком про суть.

## Релізи

Репозиторій: https://github.com/sliusardev/RowPeek (публічний, гілка `main`). Реліз робиться тегом `v<версія>`; workflow [`.github/workflows/release.yml`](.github/workflows/release.yml) сам збирає на серверах GitHub і публікує в Releases:

- `RowPeek-win-x64.exe` і `RowPeek-win-x64.zip` — один self-contained файл, .NET не потрібен;
- `RowPeek-linux-x64.tar.gz` і `rowpeek_amd64.deb` — програма в `/opt/rowpeek`, команда `rowpeek`, ярлик у меню.

Перед публікацією workflow запускає `RowPeek --self-check` на Windows Server 2022/2025, у голих контейнерах Ubuntu 22.04/24.04 і Debian 12 (з `.deb`) та на Fedora (з `.tar.gz`) під `xvfb`. Він також перевіряє бюджет розміру пакетів (job `sizes`). Детальніше в [`docs/specs/29-clean-builds.md`](docs/specs/29-clean-builds.md).

Кнопки завантаження на сайті (`site/`, GitHub Pages) відкривають сторінку останнього релізу `https://github.com/sliusardev/RowPeek/releases/latest`, де користувач обирає файл для своєї платформи.

Зміна самого `release.yml` у `main` запускає збірку й перевірки без публікації релізу — так перевіряй правки workflow.

macOS-релізів поки немає (рішення власника, 2026-12-10). Збірка `RowPeek.app` для macOS (Apple Silicon та Intel, іконка `.icns`, ad-hoc підпис) була в workflow і прибрана комітом після `623c18f`: її можна повернути з історії git.

Порядок:

1. Усі тести зелені, зміни закомічені й запушені в `main`.
2. Обери версію (semver: `0.x.y`; нові функції — мінорна, виправлення — патч) і постав тег:
   ```bash
   git tag -a v0.2.0 -m "RowPeek 0.2.0"
   git push origin v0.2.0
   ```
3. Стеж за збіркою в https://github.com/sliusardev/RowPeek/actions (або `https://api.github.com/repos/sliusardev/RowPeek/actions/runs?per_page=1`); вона займає близько 5–10 хвилин. Нотатки релізу генеруються зі списку комітів, їх можна відредагувати на сторінці релізу.
4. Якщо збірка впала, виправ, закоміть, а тег перенеси: `git tag -f -a v0.2.0 -m "RowPeek 0.2.0"; git push -f origin v0.2.0`. Переносити тег можна лише до того, як реліз хтось завантажив; інакше випускай наступну патч-версію.

Підпис Windows: у `release.yml` є кроки SignPath (безкоштовний підпис для open source, https://signpath.org). Вони вмикаються, коли в репозиторії задано секрет `SIGNPATH_API_TOKEN` і змінну `SIGNPATH_ORGANIZATION_ID`, а в SignPath є проєкт `RowPeek` з політиками `release-signing` (теги) і `test-signing`. Без них `.exe` непідписаний, і Windows SmartScreen питає дозволу при першому запуску (описано в `README.md`). Якщо повертатимеш macOS: на macOS 15+ «правий клік → Відкрити» вже не працює: лише «Приватність і безпека → Усе одно відкрити» або `xattr -dr com.apple.quarantine`. Прибрати попередження можна тільки підписом Developer ID і нотаризацією (акаунт Apple Developer, $99/рік).

## Команди

```bash
dotnet build                                   # збірка застосунку
dotnet test tests/RowPeek.Tests                # усі тести без живих серверів (SQLite, UI, теми, переклади, скриншоти)
ROWPEEK_ENGINES=1 dotnet test tests/RowPeek.Tests   # + живі MySQL і PostgreSQL
dotnet test tests/RowPeek.Tests --filter "FullyQualifiedName~DataPageTests"   # один клас
```

Live-тести за замовчуванням ходять на `root@127.0.0.1:3306` (MySQL) і `postgres@127.0.0.1:5432` (PostgreSQL) без пароля; змінні `ROWPEEK_MYSQL_HOST/PORT/USER/PASSWORD`, `ROWPEEK_PG_HOST/PORT/USER/PASSWORD/DATABASE`. Тести створюють і видаляють базу `rowpeek_check`. Якщо серверів немає, все одно запусти звичайні тести і скажи в підсумку, що live-тести не запускались.

На Windows оболонка за замовчуванням — PowerShell 5.1: `&&` не працює, змінну задавай як `$env:ROWPEEK_ENGINES=1; dotnet test tests/RowPeek.Tests`.

## Правила коду (їх перевіряють тести)

- **Кольори лише через семантичні ключі теми** з `Themes.axaml` (словники Dark і Light з однаковими ключами): `control.Res(Property, "Text.Success")` у коді, `{DynamicResource …}` в AXAML. Жодних `Brush.Parse`, `Color.Parse`, `"#RRGGBB"` у коді (`GuardTests`). Новий ключ додавай в обидва словники (тест повноти тем).
- **Усі рядки інтерфейсу англійською в коді** через `Lang.T("…")`, `Lang.Label("…")` (для прив'язок, що оновлюються при зміні мови), `ButtonIcons.Tool("tooltip", icon)`, `{local:Tr '…'}` в AXAML. Кожен такий рядок мусить мати переклад у `Locales/uk.json` з тими самими `{0}`-плейсхолдерами (тест повноти перекладу). Рядки, що йдуть у файли (SQL, CSV, дампи), не перекладаються.
- Успіх — `Text.Success` (зелений), помилка — `Text.Error`, попередження — `Text.Warning`.
- Відмінності рушіїв живуть у класах без UI (`TableSql`, `SchemaOps`, `SqlLiteral`, `DumpStructure`, `ConsoleGuard`…), а не в контролах.
- Значення даних у SQL — лише параметрами (`TableSql.Parameter`); назви — лише через `Profile.Quote`. Вільний текст користувача в `WHERE` проходить через `TableSql.Predicate`.
- Операції з базою на сесії йдуть через `work(...)`/`MainWindow.Work` (черга одного підключення); довгі фонові операції (імпорт, експорт) — через `MainWindow.RunJob` на окремому з'єднанні `Profile.CreateConnection(bulk: true)` із записом у `LogOperation`.
- На SQLite код бази запускається через `DbWork.Run`, щоб не блокувати UI-потік.
- Налаштування інтерфейсу — `UiSettings` (по файлу на налаштування в теці даних). Дані користувача (історія, збережені запити тощо) — файли в `AppPaths.DataDirectory`; у тестах це ізольована тека (`ROWPEEK_DATA_DIR`).
- Паролі ніколи не пишуться у файли RowPeek: лише в системне сховище через `Secrets` (ключі `RowPeek/<id профілю>/<вид>`).
- Діалоги будуються через `Dialogs.Shell` / `Dialogs.Frame` / `Dialogs.Footer` / `Dialogs.Action`: прокручуване тіло з полями 20 px, футер з кнопками завжди видно (допоміжні ліворуч, основні праворуч), висота не більша за екран. Довгі списки й SQL обмежуй висотою зі скролом.
- Вигляд — строгий, як DataGrip/JetBrains New UI: пласкі панелі, тонкі роздільники, без карток і заокруглень; панелі інструментів з іконками `ButtonIcons` і підказками.
- Коментарі в коді англійською, коротко і лише там, де «чому» неочевидне.

## Карта коду

| Файл | Що там |
|---|---|
| `MainWindow.cs` (+ `.Search.cs`, `.Structure.cs`, `.axaml`) | головне вікно: сесії (`Session`), дерево Провідника, контекстні меню, вкладки документів (`AddTab`, `CloseTab`), `Work`, `RunJob`, сторінка налаштувань |
| `DataPage.cs` | сторінка таблиці: сітка, пагінація, `WHERE`/`ORDER BY`, staged-редагування, `Save`/`Write`, FK-навігація |
| `TableSql.cs` | SQL сторінки таблиці: параметри, ключі, парсер фільтра, читання/форматування клітинок; `TableRow`/`TableCell` — модель редагування |
| `DataViews.cs` | `ResultGrid` (сітка результатів), `ConsolePage` (SQL-консоль), автодоповнення |
| `ValuePanel.cs` | бокова панель значення клітинки |
| `ConsoleGuard.cs` | чи змінює SQL дані; захист read-only баз у консолі |
| `SqlScriptReader.cs` | потоковий розбір SQL на інструкції (рядки, коментарі, `$tag$`, `DELIMITER`, COPY) |
| `ResultExport.cs` | CSV/JSON/INSERT/TSV/Markdown з набору результатів |
| `SqlLiteral.cs` | SQL-літерали рушіїв, пакети `INSERT` |
| `DumpImporter.cs`, `DumpExporter.cs`, `DumpStructure.cs`, `DumpSql.cs`, `DumpDialogs.cs` | імпорт/експорт SQL-дампів |
| `SchemaOps.cs`, `ObjectDialogs.cs` | створення/видалення схем, видалення/очищення таблиць |
| `TableStructure.cs` | колонки, ключі, індекси таблиці з каталогу |
| `ForeignLinks.cs` | зовнішні ключі для навігації |
| `Profile.cs`, `ProfileStore.cs`, `ProfileDialog.cs`, `DriverParameters.cs`, `Secrets.cs`, `SshTunnel.cs` | профілі підключень, рядки підключення, паролі, SSH |
| `OperationLog.cs`, `LogPanel.cs` | журнал операцій |
| `QueryHistory.cs`, `HistoryWindow.cs` | історія запитів консолі |
| `UiSettings.cs`, `AppTheme.cs`, `Themes.axaml`, `AppStyles.axaml`, `ButtonIcons.cs`, `Lang.cs`, `Locales/uk.json` | налаштування, теми, стилі, іконки, переклади |
| `tests/RowPeek.Tests/` | тести; `TestSetup.cs` — ізольована тека даних, хост для сторінок у headless-вікні; `EngineTests.cs` — live-тести рушіїв |
