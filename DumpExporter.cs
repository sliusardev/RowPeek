using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using MySqlConnector;

namespace RowPeek;

internal enum ExportContent { StructureAndData, StructureOnly, DataOnly }

internal sealed record ExportOptions(IReadOnlyList<TableName> Tables, ExportContent Content = ExportContent.StructureAndData,
    bool DropTables = true, InsertStyle Insert = InsertStyle.Plain, int RowsPerInsert = 1000, bool FilePerTable = false,
    bool Compress = false, IReadOnlyList<string>? ExtrasSchemas = null, bool ForConsole = false);

/// Writes tables (structure and/or rows) and schema objects as an SQL dump that DumpImporter reads back.
/// Streams: one row in memory at a time. No Avalonia here: it runs in Task.Run on its own connection.
internal sealed class DumpExporter(Profile profile, DbConnection db, LogOperation op)
{
    internal Action<long>? AfterRow { get; init; }

    private readonly Engine engine = profile.Engine;
    private readonly Stopwatch clock = new();
    private TimeSpan reported;
    private long rows, closedBytes;
    private int tablesDone, tablesTotal;
    private FileStream? currentFile;
    private bool qualify;
    private List<string> schemas = [];
    private ExportOptions options = new([]);

    private sealed class Output(string path, FileStream file, StreamWriter writer) : IDisposable
    {
        public string Path { get; } = path;
        public FileStream File { get; } = file;
        public StreamWriter Writer { get; } = writer;
        public void Dispose() => Writer.Dispose();
    }

    public async Task<IReadOnlyList<string>> Run(string target, ExportOptions o, CancellationToken token)
    {
        options = o;
        var files = new List<(string Temp, string Target)>();
        Output? open = null;
        clock.Restart();
        reported = TimeSpan.Zero;
        rows = closedBytes = 0;
        tablesDone = 0;
        tablesTotal = o.Tables.Count;
        try
        {
            await Export(target, files, out_ => open = out_, token);
            token.ThrowIfCancellationRequested();
            foreach (var file in files) File.Move(file.Temp, file.Target, overwrite: true);
        }
        catch
        {
            try { open?.Dispose(); } catch { /* the original error is the one to report */ }
            foreach (var file in files)
                try { File.Delete(file.Temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        op.Report(1, Lang.T("{0:N0} tables · {1:N0} rows · {2}", tablesDone, rows, Size(closedBytes)));
        return files.Select(f => f.Target).ToList();
    }

    private async Task Export(string target, List<(string Temp, string Target)> files, Action<Output?> opened, CancellationToken token)
    {
        var comparer = SchemaOps.SchemaComparer(engine);
        if (engine == Engine.SQLite)
        {
            var kept = new List<TableName>();
            foreach (var group in options.Tables.GroupBy(t => t.Schema, comparer))
            {
                var shadow = await DumpStructure.SqliteShadowTables(db, profile, group.Key, token);
                kept.AddRange(group.Where(t => !shadow.Contains(t.Table)));
            }
            options = options with { Tables = options.Tables.Where(kept.Contains).ToList() };
            tablesTotal = options.Tables.Count;
        }
        var o = options;
        schemas = o.Tables.Select(t => t.Schema).Concat(o.ExtrasSchemas ?? []).Distinct(comparer).ToList();
        if (engine == Engine.SQLite && o.Tables.GroupBy(t => t.Table, StringComparer.OrdinalIgnoreCase)
                .Any(g => g.Select(t => t.Schema).Distinct(comparer).Count() > 1))
            throw new InvalidOperationException(Lang.T("Tables from different SQLite schemas share a name; export them separately."));
        qualify = schemas.Count > 1 && engine != Engine.SQLite;
        await DumpStructure.Prepare(db, profile, qualify ? null : schemas.FirstOrDefault(), token);
        options = o = o with { Tables = await DumpStructure.ParentsFirst(db, profile, o.Tables, token) };

        bool structure = o.Content != ExportContent.DataOnly;
        var extras = new List<(string Schema, DumpExtras Extras)>();
        if (structure)
            foreach (string schema in o.ExtrasSchemas ?? [])
            {
                var e = await DumpStructure.Extras(db, profile, schema, qualify, token);
                if (o.ForConsole) e = await SchemaObjects.ForConsole(db, profile, schema, e, token);
                foreach (string skipped in e.Skipped)
                    op.Add(LogKind.Warning, Lang.T("{0} in {1} skipped: the server does not show its definition to this user.", skipped, schema));
                extras.Add((schema, e));
            }
        var types = extras.SelectMany(e => e.Extras.Types).ToList();
        var foreignKeys = new List<string>();

        Output Open(string path)
        {
            string temp = Path.Combine(Path.GetDirectoryName(path) ?? "", Guid.NewGuid().ToString("N") + ".tmp");
            var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
            files.Add((temp, path));
            Stream stream = o.Compress ? new GZipStream(file, CompressionLevel.Fastest) : file;
            var output = new Output(temp, file, new StreamWriter(stream, new UTF8Encoding(false), 1 << 20) { NewLine = "\n" });
            currentFile = file;
            opened(output);
            Prologue(output.Writer);
            return output;
        }
        void Close(Output output)
        {
            Epilogue(output.Writer);
            output.Writer.Flush();
            output.Dispose();
            closedBytes += new FileInfo(output.Path).Length;
            currentFile = null;
            opened(null);
        }

        string ext = o.Compress ? ".sql.gz" : ".sql";
        if (!o.FilePerTable)
        {
            string path = o.Compress && !target.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? target + ".gz" : target;
            var output = Open(path);
            WriteAll(output.Writer, types.Select(t => t.Sql));
            foreach (var t in o.Tables) foreignKeys.AddRange(await Table(output.Writer, t, token));
            Objects(output.Writer, extras);
            WriteAll(output.Writer, foreignKeys);
            Close(output);
            return;
        }

        Directory.CreateDirectory(target);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in o.Tables)
        {
            var output = Open(Path.Combine(target, UniqueName(names, SafeFileName($"{t.Schema}.{t.Table}"), ext)));
            WriteAll(output.Writer, types.Select(x => x.Sql)); // idempotent, so every table file stands alone
            foreignKeys.AddRange(await Table(output.Writer, t, token));
            Close(output);
        }
        if (foreignKeys.Count > 0 || extras.Any(e => e.Extras.Views.Count + e.Extras.Routines.Count + e.Extras.Triggers.Count > 0))
        {
            var output = Open(Path.Combine(target, UniqueName(names, "_objects", ext)));
            Objects(output.Writer, extras);
            WriteAll(output.Writer, foreignKeys);
            Close(output);
        }
    }

    private void Prologue(StreamWriter w)
    {
        string version = typeof(DumpExporter).Assembly.GetName().Version?.ToString(3) ?? "";
        string database = engine == Engine.SQLite ? Path.GetFileName(profile.Database)
            : profile.Database.Length > 0 ? profile.Database : string.Join(", ", schemas);
        w.Write($"-- RowPeek {version} SQL dump\n");
        w.Write($"-- Engine: {engine} · Database: {database} · {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}\n\n");
        bool structure = options.Content != ExportContent.DataOnly;
        switch (engine)
        {
            case Engine.MySQL:
                // As mysqldump: utf8mb4, UTC, no key/unique checks (foreign keys live inside CREATE TABLE), and a SQL mode
                // that keeps explicit zero ids and reads backslash escapes (no NO_BACKSLASH_ESCAPES). Restored at the end.
                w.Write("/*!40101 SET @OLD_CHARACTER_SET_CLIENT=@@CHARACTER_SET_CLIENT */;\n");
                w.Write("/*!40101 SET @OLD_CHARACTER_SET_RESULTS=@@CHARACTER_SET_RESULTS */;\n");
                w.Write("/*!40101 SET @OLD_COLLATION_CONNECTION=@@COLLATION_CONNECTION */;\n");
                w.Write("/*!40101 SET NAMES utf8mb4 */;\n");
                w.Write("/*!40103 SET @OLD_TIME_ZONE=@@TIME_ZONE */;\n");
                w.Write("/*!40103 SET TIME_ZONE='+00:00' */;\n");
                w.Write("/*!40014 SET @OLD_UNIQUE_CHECKS=@@UNIQUE_CHECKS, UNIQUE_CHECKS=0 */;\n");
                w.Write("/*!40014 SET @OLD_FOREIGN_KEY_CHECKS=@@FOREIGN_KEY_CHECKS, FOREIGN_KEY_CHECKS=0 */;\n");
                w.Write("/*!40101 SET @OLD_SQL_MODE=@@SQL_MODE, SQL_MODE='NO_AUTO_VALUE_ON_ZERO' */;\n");
                if (qualify && structure)
                    foreach (string s in schemas) w.Write($"CREATE DATABASE IF NOT EXISTS {profile.Quote(s)};\n");
                break;
            case Engine.PostgreSQL:
                w.Write("SET client_encoding = 'UTF8';\n");
                w.Write("SET standard_conforming_strings = on;\n");
                if (qualify && structure)
                    foreach (string s in schemas) w.Write($"CREATE SCHEMA IF NOT EXISTS {profile.Quote(s)};\n");
                break;
            default:
                w.Write("PRAGMA foreign_keys=OFF;\n");
                w.Write("BEGIN TRANSACTION;\n");
                break;
        }
        w.Write('\n');
    }

    private void Epilogue(StreamWriter w)
    {
        w.Write('\n');
        switch (engine)
        {
            case Engine.MySQL:
                w.Write("/*!40101 SET SQL_MODE=@OLD_SQL_MODE */;\n");
                w.Write("/*!40014 SET FOREIGN_KEY_CHECKS=@OLD_FOREIGN_KEY_CHECKS */;\n");
                w.Write("/*!40014 SET UNIQUE_CHECKS=@OLD_UNIQUE_CHECKS */;\n");
                w.Write("/*!40103 SET TIME_ZONE=@OLD_TIME_ZONE */;\n");
                w.Write("/*!40101 SET CHARACTER_SET_CLIENT=@OLD_CHARACTER_SET_CLIENT */;\n");
                w.Write("/*!40101 SET CHARACTER_SET_RESULTS=@OLD_CHARACTER_SET_RESULTS */;\n");
                w.Write("/*!40101 SET COLLATION_CONNECTION=@OLD_COLLATION_CONNECTION */;\n");
                break;
            case Engine.SQLite:
                w.Write("COMMIT;\n");
                break;
        }
    }

    /// Writes one table; returns its foreign keys, which go at the end once every table exists.
    private async Task<IReadOnlyList<string>> Table(StreamWriter w, TableName t, CancellationToken token)
    {
        var o = options;
        var table = await DumpStructure.Table(db, profile, t, qualify, token, o.Tables);
        string name = DumpStructure.NameFor(profile, t, qualify);
        bool structure = o.Content != ExportContent.DataOnly, data = o.Content != ExportContent.StructureOnly;
        if (data && table.Partitions.Where(x => !o.Tables.Contains(x)).ToList() is { Count: > 0 } missing)
            op.Add(LogKind.Warning, Lang.T("{0} is partitioned; its rows are in partitions that are not exported: {1}.", Display(t),
                string.Join(", ", missing.Select(Display))));
        w.Write($"\n-- Table {t.Schema}.{t.Table}\n");
        if (structure)
        {
            if (o.DropTables) Write(w, DumpStructure.Drop(profile, name));
            WriteAll(w, table.Create);
        }
        long count = data && !table.Partitioned ? await Data(w, table, name, token) : 0;
        if (structure) WriteAll(w, table.AfterData);
        if (data) WriteAll(w, table.SyncSequences);
        tablesDone++;
        op.Add(LogKind.Info, Lang.T("{0}: {1:N0} rows", Display(t), count));
        MaybeReport(t);
        return structure ? table.ForeignKeys : [];
    }

    private string Display(TableName t) => qualify ? $"{t.Schema}.{t.Table}" : t.Table;

    private async Task<long> Data(StreamWriter w, DumpTable table, string name, CancellationToken token)
    {
        var columns = table.Columns.Where(c => !c.Generated).ToList();
        if (columns.Count == 0) return 0;
        bool pg = engine == Engine.PostgreSQL;
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {string.Join(", ", columns.Select(c => pg ? profile.Quote(c.Name) + "::text" : profile.Quote(c.Name)))} "
                          + $"FROM {(pg ? "ONLY " : "")}{SchemaOps.Name(profile, table.Name)}"; // ONLY: rows of child tables are theirs
        cmd.CommandTimeout = 0;
        using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        var decimals = columns.Select((_, i) => engine == Engine.MySQL && reader.GetDataTypeName(i).Contains("DECIMAL", StringComparison.OrdinalIgnoreCase)).ToArray();
        var batch = new InsertBatch(
            InsertBatch.Head(profile, name, columns.Select(c => c.Name), options.Insert, pg && columns.Any(c => c.IdentityAlways)),
            InsertBatch.Tail(profile, options.Insert), options.RowsPerInsert);
        var values = new string[columns.Count];
        long count = 0;
        while (await reader.ReadAsync(token))
        {
            for (int i = 0; i < values.Length; i++)
                values[i] = reader.IsDBNull(i) ? "NULL"
                    : pg ? SqlLiteral.Postgres(reader.GetString(i), columns[i].Numeric)
                    : decimals[i] ? ((MySqlDataReader)reader).GetMySqlDecimal(i).ToString()
                    : SqlLiteral.Format(engine, reader.GetValue(i));
            if (batch.Add(values) is { } sql) w.Write(sql);
            count++;
            rows++;
            AfterRow?.Invoke(rows);
            token.ThrowIfCancellationRequested();
            if ((count & 255) == 0) MaybeReport(table.Name);
        }
        if (batch.Flush() is { } rest) w.Write(rest);
        return count;
    }

    /// Routines (a view may call them; their bodies are not checked when created), then views, then triggers
    /// (SQLite triggers on views need the views). MySQL objects of several databases are named with their database.
    private void Objects(StreamWriter w, List<(string Schema, DumpExtras Extras)> extras)
    {
        var comparer = SchemaOps.SchemaComparer(engine);
        foreach (var (schema, e) in extras)
        {
            // A trigger of a table this export does not create would fail on import.
            var triggers = e.Triggers.Where(r => r.Table == null || options.Tables.Any(t =>
                comparer.Equals(t.Schema, schema) && string.Equals(t.Table, r.Table, StringComparison.OrdinalIgnoreCase))).ToList();
            if (e.Views.Count + e.Routines.Count + triggers.Count == 0) continue;
            w.Write($"\n-- Objects of {schema}\n");
            Programs(w, e.Routines);
            foreach (var v in e.Views)
            {
                if (options.DropTables) Write(w, $"DROP {v.Kind} IF EXISTS {v.Name}" + (engine == Engine.PostgreSQL ? " CASCADE" : ""));
                Write(w, v.Sql);
            }
            Programs(w, triggers);
        }
    }

    /// MySQL: inside DELIMITER ;; and under the sql_mode each one was created with (as mysqldump).
    private void Programs(StreamWriter w, IReadOnlyList<DumpObject> list)
    {
        if (list.Count == 0) return;
        if (engine != Engine.MySQL)
        {
            foreach (var r in list)
            {
                if (options.DropTables) Write(w, $"DROP {r.Kind} IF EXISTS {r.Name}");
                Write(w, r.Sql);
            }
            return;
        }
        w.Write("DELIMITER ;;\n");
        w.Write("SET @OLD_ROWPEEK_SQL_MODE=@@SQL_MODE;;\n");
        foreach (var r in list)
        {
            if (r.SqlMode != null) w.Write($"SET SQL_MODE={SqlLiteral.Text(Engine.MySQL, r.SqlMode)};;\n");
            if (options.DropTables) w.Write($"DROP {r.Kind} IF EXISTS {r.Name};;\n");
            w.Write(r.Sql.TrimEnd());
            w.Write(";;\n");
        }
        w.Write("SET SQL_MODE=@OLD_ROWPEEK_SQL_MODE;;\n");
        w.Write("DELIMITER ;\n");
    }

    private static void Write(StreamWriter w, string sql)
    {
        w.Write(sql.TrimEnd().TrimEnd(';'));
        w.Write(";\n");
    }

    private static void WriteAll(StreamWriter w, IEnumerable<string> statements)
    {
        foreach (string sql in statements) Write(w, sql);
    }

    private void MaybeReport(TableName t)
    {
        var elapsed = clock.Elapsed;
        if (elapsed - reported <= TimeSpan.FromMilliseconds(250)) return;
        reported = elapsed;
        long bytes = closedBytes + (currentFile is { } f ? f.Position : 0);
        op.Report((double)tablesDone / Math.Max(1, tablesTotal),
            Lang.T("{0} · {1:N0} rows · {2} · {3:N0} rows/s", Display(t), rows, Size(bytes), rows / Math.Max(0.001, elapsed.TotalSeconds)));
    }

    private static string Size(long bytes) => Lang.T("{0:0.0} MB", bytes / 1048576.0);

    /// A file name that is valid on every desktop system: reserved characters become '_'.
    internal static string SafeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat("\\/:*?\"<>|").ToHashSet();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name) sb.Append(bad.Contains(c) || char.IsControl(c) ? '_' : c);
        string safe = sb.ToString().TrimEnd('.', ' ');
        return safe.Length == 0 ? "_" : safe;
    }

    private static string UniqueName(HashSet<string> used, string stem, string ext)
    {
        string name = stem + ext;
        for (int i = 2; !used.Add(name); i++) name = $"{stem}_{i}{ext}";
        return name;
    }

}
