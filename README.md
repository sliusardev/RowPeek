# RowPeek

RowPeek is a desktop database client for everyday work with PostgreSQL, MySQL, and SQLite. It is built with C# and Avalonia and provides a compact DataGrip-inspired workspace for browsing, editing, filtering, and querying data.

## Implemented features

### Connections and Database Explorer

- Named, persistent connection profiles for PostgreSQL, MySQL (MariaDB and Percona compatible), and SQLite
- Connection test, edit, and delete (with confirmation)
- Optional TLS with server-certificate verification toggle
- Password prompt when the server rejects the login; passwords can be saved per profile in the OS store (Windows Credential Manager, macOS Keychain, Secret Service), never in RowPeek's files
- One explorer tree: connection → schema (with table count) → table, with engine icons and a connected indicator
- Explorer toolbar and context menus: connect/disconnect, refresh, SQL console, edit, delete
- SQLite: every attached schema is listed
- Each connection runs its own operations, so a slow query on one server does not block another

### Workspace and documents

- Shared document list on the right for all connections, shown as `table [@connection]` / `console [@connection]`
- Distinct active and hover states, close button on hover, middle-click and Ctrl+W to close
- Full target in a tooltip when a name is truncated

### Table editor (DataGrip layout)

- Icon toolbar: refresh, paging, add row, delete rows, revert, submit, open SQL console, export page to CSV
- One `WHERE` | `ORDER BY` row; Enter applies, Refresh keeps the current page
- Column headers with key/column icon, value filter, and sort (ascending → descending → none)
- Row numbers, monospace cells, numbers right-aligned, muted `<null>` / `<default>`
- Server-side paging in batches of 100 rows
- Safe filter parser: only real columns, bound literals, and whitelisted scalar functions
- Staged edits, inserts, and deletes with distinct cell/row states; one transaction on submit
- New rows keep column defaults for cells that were not filled in
- Composite-primary-key targeting and conflict detection before the first write, with atomic rollback
- Warning for MySQL tables on non-transactional engines (MyISAM, Aria, MEMORY); zero dates load
- Separate `NULL` and empty-string values; read-only mode without a primary key

### SQL console

- Syntax highlighting (theme-aware) and line numbers
- Execute all SQL or only the selected text; `Ctrl+Enter` / `Command+Enter`
- Shows the last result set that returns columns; affected-row count for commands
- Cancellation of a running operation
- Autocomplete for SQL keywords, schemas, tables, and columns (`Ctrl+Space`, letter and dot triggers)

### Log panel and object management

- Log panel under the documents: every statement of explorer operations and SQL console runs, with timing, rows, and errors; last 5,000 entries per operation plus up to 1,000 errors
- Create/attach and drop schemas, drop and empty tables (Ctrl/Shift multi-select, Delete key) with typed-name confirmation
- Engine-specific SQL (`CASCADE`, `RESTART IDENTITY`, `ATTACH`/`DETACH`) shown before it runs; system schemas are protected

### SQL dump import and export

- **Run SQL file…** (connection and schema menus): a full dump into the chosen database/schema, or only the rows of one dumped table into an existing table (the file is scanned first and the table can be renamed on the way)
- Plain `.sql` and `.sql.gz`; files of any size are streamed (1 MB buffer, only the current statement in memory) with MySQL `DELIMITER`, `/*!…*/`, PostgreSQL `$tag$` and `COPY … FROM stdin`, SQLite triggers
- Options: ignore `USE` / `\connect`, continue after errors, foreign key checks off during the import, full log written to `<dump>.log`; errors name the line in the file, with hints such as `max_allowed_packet`
- **Export table / tables / schema / database…**: table checkboxes with a filter, structure and data / structure only / data only, `DROP TABLE IF EXISTS`, plain `INSERT` or `INSERT IGNORE` / `ON CONFLICT DO NOTHING` / `INSERT OR IGNORE`, rows per `INSERT` (default 1,000, ~1 MB cap), one file or a file per table, `.gz`
- Views, materialized views, MySQL routines and triggers, PostgreSQL enum/domain/composite/range types and sequences, SQLite views and triggers; foreign keys after the data; the export dialog remembers its options while the app runs
- Both run in the background on their own connection with no command timeout: progress (for imports %, rate and time left), **Stop**, and every statement in the log; other tabs of the connection stay usable
- A dump written by RowPeek for an engine imports back into that engine without loss (live round-trip tests on MySQL and PostgreSQL)

### Interface and settings

- JetBrains New UI–style dark and light themes, plus "follow system"
- Every colour is a semantic key in `Themes.axaml`; adding a theme means adding one dictionary
- English and Ukrainian interface with runtime switching
- Comfortable and Compact data density
- New application icon (window and executable)

## Tech stack

- .NET 10 (`net10.0`)
- Avalonia UI
- AvaloniaEdit
- Avalonia DataGrid
- Npgsql
- MySqlConnector
- Microsoft.Data.Sqlite
- SSH.NET package is referenced for the planned SSH-tunnel implementation

## Build and run

Restore and build:

```bash
dotnet restore
dotnet build -c Release
```

Run from source:

```bash
dotnet run --project RowPeek.csproj
```

Create the canonical local release:

```bash
dotnet publish RowPeek.csproj -c Release -o bin/Release/RowPeek
```

Windows executable:

```text
bin/Release/RowPeek/RowPeek.exe
```

Optional self-contained Windows publish:

```bash
dotnet publish RowPeek.csproj -c Release -r win-x64 --self-contained true
```

`bin/Release/net10.0` is normal SDK build output; `bin/Release/RowPeek` is the user-facing release folder.

## Validation

```bash
# all tests: unit, headless UI, SQLite, theme/translation guards, screenshots
dotnet test tests/RowPeek.Tests
# plus live MySQL/MariaDB/Percona and PostgreSQL servers (creates and drops rowpeek_check)
ROWPEEK_ENGINES=1 dotnet test tests/RowPeek.Tests
```

Server settings for live tests: `ROWPEEK_MYSQL_HOST/PORT/USER/PASSWORD` and `ROWPEEK_PG_HOST/PORT/USER/PASSWORD/DATABASE` (defaults: `127.0.0.1`, `root` / `postgres`, empty password). Tests use an isolated data directory (`ROWPEEK_DATA_DIR`), so real profiles and settings are never touched. Dark and light screenshots (main window, dump dialogs, import log) are written to `TestResults/screens`. See `SPEC.md` for the full list of covered behaviour.

## Code map

- `MainWindow.axaml`, `MainWindow.cs` - workspace shell, Database Explorer, per-connection sessions and operations, document list, settings
- `Themes.axaml`, `AppTheme.cs` - semantic colour palette (dark/light) and theme switching
- `AppStyles.axaml` - typography and primary/danger button styles shared by the main window and dialog windows
- `Dialogs.cs` - confirmation and password dialogs
- `OperationLog.cs` - operation and log-entry model with bounded memory
- `LogPanel.cs` - bottom "Log" panel
- `SchemaOps.cs` - per-engine SQL for creating/dropping schemas and dropping/emptying tables
- `ObjectDialogs.cs` - create-schema and drop/empty dialogs with typed-name confirmation
- `DataPage.cs` - table toolbar, filters, sorting, value filter, staged edit/insert/delete, conflict handling, CSV export
- `DataViews.cs` - SQL editor, completion, result grid, SQL execution
- `TableSql.cs` - primary keys, storage-engine transactions, filter parser, value formatting, row/cell model
- `ProfileDialog.cs` - connection profile editor and connection test
- `Profile.cs` - profile model and provider-specific connection creation
- `ProfileStore.cs` - profile persistence in local application data
- `SqlScriptReader.cs` - streaming split of SQL scripts into statements per engine (quotes, comments, `DELIMITER`, `$tag$`, `COPY`)
- `DumpSql.cs` - statement classification (INSERT/COPY targets, session `SET`s, encodings), file scan for tables with data
- `DumpImporter.cs` - runs a dump on its own connection: full and data-only modes, error policy, foreign key toggling, `COPY`
- `DumpStructure.cs` - DDL for export from each engine's catalog (tables, keys, indexes, views, types, routines, triggers)
- `SqlLiteral.cs` - per-engine SQL literals and batched multi-row `INSERT`s
- `DumpExporter.cs` - streaming dump writer: header/footer `SET`s, structure, data, gzip, file per table
- `DumpDialogs.cs` - "Run SQL file" and "Export dump" dialogs
- `UiSettings.cs` - persisted density and theme
- `ButtonIcons.cs` - shared stroke icons and toolbar buttons
- `Lang.cs`, `Locales/uk.json` - runtime localization
- `AppPaths.cs` - local data directory (`ROWPEEK_DATA_DIR` override)
- `tests/RowPeek.Tests` - xUnit + Avalonia Headless: unit, UI, SQLite, live-engine (`ROWPEEK_ENGINES=1`), guard and screenshot tests
- `SPEC.md` - product specification and implementation status

## Current limitations

- SSH tunneling is not connected to profile opening yet
- MariaDB and Percona Server use the MySQL code path but have not been run through the live tests yet
- Dumps, PostgreSQL: functions, procedures, triggers, extensions, comments, ownership and grants are not exported, nor indexes of materialized views
- Dumps, MySQL: events are not exported; a routine or trigger body that contains `;;` breaks the `DELIMITER ;;` block (as in mysqldump); on import, strings are read with backslash escapes, so dumps made under `NO_BACKSLASH_ESCAPES` are not supported (RowPeek's own dumps turn that mode off in their header)
- Dumps, SQLite: table names are not qualified on export, so tables of attached schemas land in the target `main`; tables with the same name in different schemas must be exported separately
- Import accepts UTF-8 dumps only (a file that declares another encoding is refused); rows are exported in storage order
- Clean-machine installers have not been verified for Windows, macOS, and Linux
- Saved passwords were tested with Windows Credential Manager only; the macOS Keychain and Secret Service (`secret-tool`) stores are compiled but not yet run on those systems

See `SPEC.md` for the current acceptance-state matrix and remaining work.
