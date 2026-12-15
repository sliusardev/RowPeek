<div align="center">

# RowPeek

**A fast, focused desktop client for PostgreSQL, MySQL and SQLite.**

Browse, filter and edit tables, write SQL with completion, and move data in and out with dumps and CSV,
all in a quiet DataGrip-style workspace that stays out of your way.

![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Avalonia 11.3](https://img.shields.io/badge/Avalonia-11.3-8B44AC)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-4169E1?logo=postgresql&logoColor=white)
![MySQL / MariaDB](https://img.shields.io/badge/MySQL%20%2F%20MariaDB-4479A1?logo=mysql&logoColor=white)
![SQLite](https://img.shields.io/badge/SQLite-003B57?logo=sqlite&logoColor=white)

[Website](https://sliusardev.github.io/RowPeek/) · [Download](https://github.com/sliusardev/RowPeek/releases/latest) · [Сайт українською](https://sliusardev.github.io/RowPeek/uk/)

</div>

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/table-light.png">
  <img alt="RowPeek: the orders table, filtered and sorted, with one staged change ready to submit" src="docs/screenshots/table-dark.png">
</picture>

## Why RowPeek

- **One window for every database.** PostgreSQL, MySQL (MariaDB and Percona too) and SQLite sit side by side in a single explorer. Each connection has its own queue, so a slow query on one server never freezes another.
- **Edit data safely.** Changes are staged, highlighted and written in one transaction. Before anything is saved you see the exact SQL. If someone else changed the row in the meantime, nothing is written.
- **Production stays protected.** Mark a connection as *Production* and RowPeek asks before every write, shows the SQL and warns about `UPDATE` / `DELETE` without `WHERE`.
- **Large files are no problem.** SQL dumps and CSV files of any size are streamed in the background with progress, a Stop button and a full log, while the rest of the app stays usable.
- **Feels native to JetBrains users.** Flat panels, thin dividers, icon toolbars, dark and light themes, and English or Ukrainian interface switchable at runtime.

## Features

### Table editor

- Server-side paging with 100, 300 or 1,000 rows per page. Write a `WHERE` clause or use the visual filter builder to combine conditions with AND or OR.
- Hide, reorder and resize columns per table. Ctrl+D duplicates selected rows for editing. Copy selected rows as TSV, CSV, JSON, Markdown, SQL or a WHERE condition.
- Per-column value filters and sorting, row numbers, muted `<null>` / `<default>`, numbers right-aligned
- Staged inserts, edits and deletes; **review the SQL before saving** (Ctrl+S); composite primary keys and conflict detection
- **Row as a form** (Ctrl+Shift+Enter) and a **value panel** with Text, JSON, Hex and Image views
- **Foreign-key navigation**: jump to the referenced row (Ctrl+B) or list the rows that point here
- Export the current page or **all rows** to CSV, JSON, JSON Lines or `INSERT`s; import CSV with preview and column mapping

### SQL console

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/console-light.png">
  <img alt="SQL console with a formatted JOIN query, its result and the log entry with timing" src="docs/screenshots/console-dark.png">
</picture>

- Syntax highlighting, line numbers and completion for keywords, schemas, tables and columns (Ctrl+Space)
- **Ctrl+Enter runs the statement under the cursor** (it briefly lights up); Ctrl+Shift+Enter runs everything
- Statement boundaries come from a real script parser that understands `$tag$` bodies, MySQL `DELIMITER` and SQLite triggers
- **SQL formatter** (Ctrl+Alt+L) that only changes whitespace, line breaks and keyword case
- Database / schema picker, read-only databases, cancellation and per-query timeouts
- **Query history** with search, timing, row counts and errors (it can be switched off per connection)

<p align="center">
  <img width="49%" alt="Query history window" src="docs/screenshots/history-dark.png">
  <img width="49%" alt="Safe mode confirmation for a DELETE without WHERE on a production connection" src="docs/screenshots/safe-run-dark.png">
</p>

### Database explorer

- Expand a schema to see its tables. If it also contains views, routines, triggers, sequences or events, RowPeek groups objects into folders. Expand a table to see its columns, keys, indexes and triggers.
- Double-click a view to browse, filter, sort or export its rows in read-only mode. Use **Show DDL** to inspect an object, copy its SQL or open it in a new console.
- On PostgreSQL, refresh materialized views and restart sequences after reviewing the SQL. **Show DDL** includes the last sequence value when available.
- Press **Ctrl+F** to search tables, optionally columns, and objects in folders you have already opened. Search leaves unopened folders alone.
- Create and drop schemas, empty and drop tables, with a typed-name confirmation and the SQL shown first
- Per-connection colour stripe and environment badge (*Production*, *Staging*, ...)

<p align="center">
  <img width="49%" alt="Explorer with table structure: columns, keys, foreign keys and indexes" src="docs/screenshots/structure-dark.png">
  <img width="49%" alt="Explorer search highlighting matching tables" src="docs/screenshots/search-dark.png">
</p>

<p align="center">
  <img width="49%" alt="View definition and schema folders in dark mode" src="docs/screenshots/objects-dark.png">
  <img width="49%" alt="View definition and schema folders in light mode" src="docs/screenshots/objects-light.png">
</p>

### Connections

- **SSH tunnels** (password or key with a passphrase) with host-key pinning; TLS with certificate verification
- **Passwords live only in the OS store**: Windows Credential Manager, macOS Keychain or Secret Service, never in RowPeek's files
- Connection and query timeouts, extra driver parameters, read-only databases

#### Connect with a private CA or client certificate

1. Create or edit a MySQL or PostgreSQL connection. Enable **Remote server (TLS)** and leave **Verify server certificate** on. Use the hostname on the server certificate. Through an SSH tunnel, RowPeek checks the certificate chain without matching the hostname.
2. If your provider supplies a CA, select its `ca.crt` or `ca.pem` under **CA certificate**. Otherwise leave it empty to use system trust. Turning off verification also disables the selected CA.
3. For mutual TLS, choose one of the following combinations. For server verification alone, leave all client fields empty.

   | Format | Client certificate | Client key | Key password |
   | --- | --- | --- | --- |
   | PEM | `client.crt` or `client.pem` | Matching `client.key` or `.pem` | Only for an encrypted key |
   | PKCS#12 | `client.pfx` or `client.p12` containing the private key | Hidden | Bundle password, if set |

4. Select **Test connection**, then **Save**. Hover over a test failure to see the driver error. If MySQL denies access, check both the database credentials and the client certificate. **Remember** applies to all passwords for this connection. Without it, RowPeek can ask for the key password again when you reconnect.

Paths starting with `~/` are relative to your home directory. Connection exports and URLs carry paths only. Copy the files securely and update the paths on the destination computer. For example, paste this URL and select **Fill fields**.

```text
postgresql://app@db.example.org/shop?sslmode=verify-full&sslrootcert=~/tls/ca.crt&sslcert=~/tls/client.crt&sslkey=~/tls/client.key
```

For MySQL use `ssl-mode=VERIFY_IDENTITY`, `ssl-ca`, `ssl-cert` and `ssl-key`. Enter the key password in the dialog only.

### Dumps and CSV

- **Run SQL file**: plain `.sql` or `.sql.gz` of any size, streamed with MySQL `DELIMITER`, `/*!...*/`, PostgreSQL `COPY ... FROM stdin` and SQLite triggers; errors point to the line in the file
- **Export** a table, several tables, a schema or a whole database: structure and/or data, views, routines, triggers, PostgreSQL types and sequences, batched `INSERT`s, one file or a file per table, gzip
- A dump written by RowPeek imports back into the same engine without loss (verified by live round-trip tests)
- **CSV import** with encoding, delimiter and header detection, column mapping, one transaction or batches

<p align="center">
  <img width="49%" alt="Import log with timing per statement and an error pointing to the line in the dump" src="docs/screenshots/import-log-dark.png">
  <img width="49%" alt="CSV import dialog with preview and column mapping" src="docs/screenshots/import-csv-dark.png">
</p>

<details>
<summary>Connection dialog with an SSH tunnel</summary>
<p align="center"><img width="420" alt="Connection dialog with SSH tunnel settings" src="docs/screenshots/connection-ssh-dark.png"></p>
</details>

## Download

**Windows:** grab `RowPeek-win-x64.exe` (or `RowPeek-win-x64.zip`) from the [latest release](https://github.com/sliusardev/RowPeek/releases/latest). It is a single self-contained file: no installer and no .NET needed, just run it.

The build is not code-signed yet (see [Code signing policy](#code-signing-policy)), so Windows SmartScreen may warn on the first run: choose *More info*, then *Run anyway*.

**Linux (x64):** on Debian, Ubuntu and Mint install the `.deb`, which adds RowPeek to the app menu and a `rowpeek` command:

```bash
sudo apt install ./rowpeek_amd64.deb
```

On other distributions unpack `RowPeek-linux-x64.tar.gz` and run `RowPeek/RowPeek`. No .NET needed; a minimal system also needs ICU, fontconfig and the X11 client libraries (on Fedora: `sudo dnf install libicu fontconfig libX11 libICE libSM`). To save passwords, install `secret-tool` (package `libsecret-tools` on Debian and Ubuntu). Linux builds are new; issues are welcome.

**macOS:** no ready-made download yet; [build from source](#build-from-source) with the .NET SDK.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
git clone https://github.com/sliusardev/RowPeek.git
cd RowPeek
dotnet run --project RowPeek.csproj
```

Build a release folder:

```bash
dotnet publish RowPeek.csproj -c Release -o bin/Release/RowPeek
# Windows: bin/Release/RowPeek/RowPeek.exe
```

Or a self-contained build that does not need .NET on the target machine:

```bash
dotnet publish RowPeek.csproj -c Release -r win-x64 --self-contained true
```

Use `osx-arm64`, `osx-x64` or `linux-x64` instead of `win-x64` for other platforms.

## Keyboard shortcuts

| Shortcut | Action |
|---|---|
| Ctrl+Enter | Run the statement under the cursor or the selection |
| Ctrl+Shift+Enter | Run the whole console |
| Ctrl+Space | SQL completion |
| Ctrl+Alt+L | Format SQL |
| Ctrl+S | Review and save staged changes |
| Ctrl+Shift+Enter (grid) | Open the row as a form |
| Shift+Enter (grid) | Value panel |
| Ctrl+B | Go to the referenced row |
| Ctrl+W, middle click | Close the tab |

## Tests

RowPeek has over 600 tests: unit tests, headless UI tests built on Avalonia.Headless, SQLite scenarios, guards for themes and translations, and screenshot tests in dark and light themes.

```bash
dotnet test tests/RowPeek.Tests                      # everything that needs no server
ROWPEEK_ENGINES=1 dotnet test tests/RowPeek.Tests    # plus live MySQL and PostgreSQL
```

Live tests connect to `root@127.0.0.1:3306` and `postgres@127.0.0.1:5432` by default (override with `ROWPEEK_MYSQL_*` / `ROWPEEK_PG_*`) and create and drop a `rowpeek_check` database. Tests use an isolated data folder, so your real profiles are never touched. Screenshots are written to `TestResults/screens`.

For optional mutual TLS tests, follow the [Docker setup and cleanup instructions](docs/specs/23-tls-client-certificates.md#live-тести-в-docker). They use separate servers on ports 3316 and 5442.

## Roadmap

Upcoming features include `EXPLAIN` plans and schema comparison. See [`SPEC.md`](SPEC.md) and [`docs/specs`](docs/specs/README.md) for details.

Known gaps: MariaDB and Percona have not yet run through the live test suite, and clean-machine packages for macOS and Linux have not been verified.

## Built with

[.NET 10](https://dotnet.microsoft.com/) · [Avalonia UI](https://avaloniaui.net/) · [AvaloniaEdit](https://github.com/AvaloniaUI/AvaloniaEdit) · [Npgsql](https://www.npgsql.org/) · [MySqlConnector](https://mysqlconnector.net/) · [Microsoft.Data.Sqlite](https://learn.microsoft.com/dotnet/standard/data/sqlite/) · [SSH.NET](https://github.com/sshnet/SSH.NET)

## Code signing policy

Windows releases are to be signed with free code signing provided by [SignPath.io](https://about.signpath.io), with a certificate by the [SignPath Foundation](https://signpath.org). Until signing is set up, the release files are unsigned.

- Only files built by the [release workflow](.github/workflows/release.yml) on GitHub Actions from this repository's source are signed. Nothing built on a personal machine is signed.
- Every release comes from a version tag on `main`. Before it is published, the workflow runs `RowPeek --self-check` on clean Windows and Linux systems.
- Committers and reviewers: [sliusardev](https://github.com/sliusardev).
- Approver of each release signing request: [sliusardev](https://github.com/sliusardev).

### Privacy

RowPeek doesn't send data anywhere on its own. It has no telemetry, no analytics, no crash reports and no update checks. The only network connections it makes are the ones you configure: to your database servers and, if a profile uses one, to its SSH host. Connection profiles, query history and settings stay in local files on your computer. Saved passwords go to the operating system's credential store: Windows Credential Manager on Windows, Secret Service on Linux.

## Contributing

Read [`AGENTS.md`](AGENTS.md) for the code rules (theme keys only, translated UI strings, parameters for every value) and the code map, then pick the first open item in [`docs/specs/README.md`](docs/specs/README.md).
