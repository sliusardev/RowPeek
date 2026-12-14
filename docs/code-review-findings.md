# Code review findings (2026-12-08)

## Follow-up review, 2026-12-14

- A comma join could combine a key from one row with a value from another alias of the same table. SQLite reproduced a write to the wrong row when the original values matched. Results with comma joins, multiple SELECTs in a statement or ambiguous FROM clauses now open read-only.
- A saved query could run against the current database when its remembered target was unavailable. RowPeek keeps the SQL, cancels automatic execution and asks for a target on MySQL and PostgreSQL.
- The explorer now blocks dropping or emptying a table and dropping a schema while an affected console has pending edits. Successful operations clear stale editable results and preserve the SQL.
- A narrow editor pane clipped the second BETWEEN input. The filter builder now scrolls horizontally.

## Follow-up review, 2026-12-10

- The release job downloaded the unsigned SignPath input alongside the distribution artifacts. It now downloads the Windows and Linux packages by name. Only the publishing job has permission to write repository contents.
- Query history could append a completed query again if compaction failed after the append. Appending and compacting now share a writer lock across windows, and a compaction retry preserves the successful append.
- JSON export accepted leading zeroes, non-ASCII digits and a trailing newline as raw numeric text. The writer now checks the JSON number grammar before emitting a raw value.
- Loading SQLite table metadata in the explorer ran synchronously on the UI thread. The explorer now uses the cancellable SQLite worker used by the table editor.
- The table editor intercepted Ctrl+C without copying table rows. It now copies the selection as TSV. Page navigation also checks for edits made while a database read was in flight.
- SQLite schema inspection omitted generated columns and misidentified certain integer primary keys as automatic row IDs. It now reads extended column metadata and checks whether the database created a primary-key index.

This is a full review of every `*.cs` file in the root. The password-store code is already fixed in commit cdc7b6c. No missing localization keys were found.

Next step: fix these findings one at a time, adding a test for each and checking on all three engines.

## Important

- [x] **1. A read-only connection can be made writable from the console** — `Profile.cs:39-46,91`, `DataViews.cs:208-223`.
  - **Problem:** Read-only is only the session default. The console can run `SET SESSION TRANSACTION READ WRITE` (MySQL), or `SET default_transaction_read_only=off` / `BEGIN READ WRITE` (PostgreSQL), and then change data.
  - **Fix:**
    - Refuse these statements on a read-only connection.
    - Set read-only again before every console run.
- [x] **2. Import writes into read-only databases** — `MainWindow.cs:1024`, `DumpDialogs.cs:52-55,63`, `DumpImporter.cs:54,66`.
  - **Problem:**
    - The import dialog's database list includes read-only databases.
    - Its "Existing table to fill" list does too.
    - A `USE locked_db` in the file is executed.
  - **Fix:**
    - Filter read-only schemas out of both lists.
    - In the importer, refuse `USE` and `SET search_path` into a read-only schema.
    - Refuse any statement whose target (`DumpSql.Target`) is a read-only schema.
- [x] **3. PostgreSQL `timestamptz` edits are shifted by the server time zone** — `TableSql.cs:102,126-131`, `DataPage.cs:376-381,502`, `Profile.cs:86-95`.
  - **Problem:** The grid shows the value in UTC, but the server reads the edited text in its session `TimeZone`. The value filter is broken the same way.
  - **Fix:** Set `Timezone = "UTC"` in the Npgsql connection string, or send edits as UTC `DateTime` parameters.
- [x] **4. Editing PostgreSQL `json`, `xml` or `point` columns always fails** — `DataPage.cs:466-469`.
  - **Problem:** `MatchCondition` builds `col = @p`, and these types have no `=` operator.
  - **Fix:** Compare them as `col::text = @p::text`, or leave them out of the condition.
- [x] **5. Editing a MySQL `FLOAT` cell always reports "A row changed"** — `DataPage.cs:466-469,482,379`.
  - **Problem:** In MySQL `FLOAT 0.1` is not equal to the literal `0.1`. The value filter on FLOAT columns is broken the same way.
  - **Fix:** Compare with `CAST(col AS CHAR)` or with an epsilon, or skip FLOAT columns in the condition.
- [x] **6. SQLite operations freeze the UI and cannot be stopped** — `MainWindow.cs:724-735`, `DataPage.cs:263-278`, `DataViews.cs:221-230`.
  - **Problem:** Microsoft.Data.Sqlite's async methods actually run synchronously, so the work happens on the UI thread.
  - **Fix:**
    - Run the database part in `Task.Run`.
    - Cancel through `SqliteCommand.Cancel`.
- [x] **7. On SQLite, emptying or dropping several tables linked by foreign keys fails** — `SchemaOps.cs:326-333`.
  - **Problem:** Foreign keys are on in `e_sqlite3`. `Together` runs the SQLite statements one by one, without a transaction.
  - **Fix:** Use `BEGIN; PRAGMA defer_foreign_keys=ON; … COMMIT;`.
- [x] **8. The MySQL console rejects `@var` and generated DDL with `DELIMITER`** — `Profile.cs:64-80`, `DataViews.cs:221-223`, `MainWindow.cs:1152-1159`, `DumpExporter.cs:456-466`.
  - **Problem:**
    - `AllowUserVariables` is set only on bulk connections.
    - "Generate DDL to console" inserts `DELIMITER ;;` blocks, which the server cannot parse.
  - **Fix:**
    - Set `AllowUserVariables=true` on interactive connections.
    - Run the console text through `SqlScriptReader`, or generate DDL without `DELIMITER`.
- [x] **9. MySQL tables open with the driver's Guid and bool conversions** — `Profile.cs:73-80`, `DataPage.cs:285`, `TableSql.cs:129-130`.
  - **Problem:**
    - A `CHAR(36)` column holding non-GUID text throws, and the table cannot be opened.
    - `TINYINT(1)`=5 shows as `true`.
  - **Fix:** Use `GuidFormat=None` and `TreatTinyAsBoolean=false` on every connection.
- [x] **10. PostgreSQL arrays, `hstore` and `bit varying` show as .NET type names** — `TableSql.cs:100-107`.
  - **Problem:** Values show as text like `System.String[]`. The CSV export, value filter and editing get the same wrong text.
  - **Fix:** Format such values in PostgreSQL array syntax, or read them as text.

## Nit

- [x] **11. One value can stop the whole page loading** — `DataPage.cs:285`, `DataViews.cs:68`.
  - **Problem:** `numeric 'NaN'`, numbers over 28 digits and MySQL `DECIMAL(65,30)` throw on `GetValue`.
  - **Fix:** Catch the error per cell and fall back to the provider's text.
- [x] **12. The 30-second command timeout cuts off long console and grid commands** — `Profile.cs:67,88`.
  - **Problem:** A console `CREATE INDEX` or a large `UPDATE` is killed after 30 s.
  - **Fix:** Use `CommandTimeout = 0` on console commands and rely on Stop.
- [x] **13. Cancelling an export over an existing file destroys the old file** — `DumpExporter.cs:252,205-206`.
  - **Fix:** Write to a `.tmp` file and move it into place on success.
- [x] **14. After disconnecting, pooled connections to the closed tunnel port stay open** — `MainWindow.cs:866-871,883-889`.
  - **Fix:** Call `ClearPool` before `CloseTunnel`.
- [x] **15. Some settings writes are not guarded** — `MainWindow.cs:75-80`, `MainWindow.Search.cs:70-75`.
  - **Problem:** `UiSettings` writes in UI events can crash the app on an IO error.
  - **Fix:** Wrap them in `try/catch`.
- [x] **16. Paging is unstable for tables without a primary key** — `DataPage.cs:273-277`.
  - **Problem:** With no sort column there is no `ORDER BY`, so on PostgreSQL rows can repeat or be skipped between pages.
  - **Fix:** Order by `ctid` (PostgreSQL), `rowid` (SQLite) or all columns.
- [x] **17. A page's CSV export does not match the database** — `DataPage.cs:549-550`.
  - **Problem:** It writes unsaved edits and rows marked for deletion.
  - **Fix:** Export the original values and skip deleted rows.
- [x] **18. The SSH tunnel has no keep-alive** — `SshTunnel.cs:215`.
  - **Problem:** An idle tunnel drops silently.
  - **Fix:** Set `KeepAliveInterval` to 30 s.
- [x] **19. In SQLite scripts, backtick identifiers are not treated as quotes** — `SqlScriptReader.cs:223-230`.
  - **Problem:** A name such as `` `a;b` `` splits the statement.
