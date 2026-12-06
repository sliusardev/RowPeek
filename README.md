# RowPeek

RowPeek is a desktop database client for everyday work with PostgreSQL, MySQL, and SQLite. It is built with C# and Avalonia and provides a compact DataGrip-inspired workspace for browsing, editing, filtering, and querying data.

## Implemented features

### Connections and database explorer

- Named, persistent connection profiles for PostgreSQL, MySQL, and SQLite
- Connection testing before saving a profile
- Open, disconnect, and edit actions from the connection list and context menu
- Separate in-memory session per connection profile
- Schema and table explorer in the left sidebar
- First-table opening after a connection is established
- PostgreSQL, MySQL, and SQLite connection-string handling

### Workspace and tabs

- Right-side document sidebar for open tables and SQL consoles
- Flat, file-list presentation matching the left explorer style
- Readable full-width tab rows, table/SQL icons, active and hover states, and close controls
- Full tab target in a tooltip when a long name is truncated
- Sessions preserve their tabs while switching between application settings and the workspace

### Table browser

- Server-side paging in batches of 100 rows
- A dedicated `WHERE` filter bar
- A dedicated `ORDER BY` bar with typed column and direction
- Sorting from data-grid column headers
- Visible direction indicators on sortable columns
- Apply and refresh actions
- Invalid filters or sorting expressions preserve the currently displayed page
- Read-only mode for tables without a usable primary key

### Editing

- Inline cell editing
- Explicit save and discard controls
- Staged-change count
- Per-cell dirty-state display
- Composite-primary-key update targeting
- Atomic rollback when a concurrent update conflict is detected
- Separate `NULL` and empty-string values
- Guarded close/disconnect flow when a table contains unsaved changes
- Binary and unsupported-key cells remain read-only

### SQL console

- SQL editor with syntax highlighting and line numbers
- Execute all SQL or only the selected text
- `Ctrl+Enter` / `Command+Enter` execution
- Result grid with a 100-row display limit
- Affected-row reporting for non-query commands
- Cancellation of a running operation
- Explicit SQL target showing the connection and active table context
- Autocomplete for SQL keywords and database objects
- `Ctrl+Space`, letter, and dot-triggered completion

### Interface and settings

- Dark, JetBrains/DataGrip-inspired visual language
- English and Ukrainian interface
- Runtime language switching
- Comfortable and Compact data density
- Persisted UI settings
- Branded mountain application and window icon
- Consistent icon-only table controls with tooltips
- Status, loading, empty, error, read-only, and unsaved-change states

## Tech stack

- .NET 9 (`net9.0`)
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

`bin/Release/net9.0` is normal SDK build output; `bin/Release/RowPeek` is the user-facing release folder.

## Validation

Run the focused integration check:

```bash
dotnet run -c Release --project tests/EditorCheck/EditorCheck.csproj
```

The check covers:

- inline editing and staging
- `Save changes` and `Discard`
- typed `WHERE`
- typed `ORDER BY` in both directions
- invalid query conditions preserving the displayed page
- column-header sorting
- composite-primary-key updates
- concurrent-write conflict detection and atomic rollback
- SQL `NULL` versus empty strings
- read-only behavior without a primary key

## Code map

- `MainWindow.axaml`, `MainWindow.cs` - workspace shell, sidebars, sessions, connection actions, document tabs
- `DataPage.cs` - table paging, filters, sorting, inline editing, save/discard, conflict handling
- `DataViews.cs` - SQL editor, completion, result grid, SQL execution
- `TableSql.cs` - primary-key discovery, predicates, quoted identifiers, save operations
- `ProfileDialog.cs` - connection profile editor and connection test
- `Profile.cs` - profile model and provider-specific connection creation
- `ProfileStore.cs` - profile persistence in local application data
- `UiSettings.cs` - persisted interface density settings
- `ButtonIcons.cs` - shared button icons
- `Lang.cs`, `Locales/uk.json` - runtime localization
- `tests/EditorCheck/Program.cs` - focused integration behavior check
- `SPEC.md` - product specification and implementation status

## Current limitations

- SSH tunneling is not connected to profile opening yet
- Database dump export is not implemented
- Table truncate/clear is not implemented
- Password storage is currently session-oriented rather than a secure credential-vault integration
- Clean-machine installers have not been verified for Windows, macOS, and Linux

See `SPEC.md` for the current acceptance-state matrix and remaining work.
