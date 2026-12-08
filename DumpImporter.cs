using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using MySqlConnector;
using Npgsql;

namespace RowPeek;

internal enum ImportMode { Full, DataOnly }

internal sealed record ImportOptions(ImportMode Mode = ImportMode.Full, string? Schema = null, bool IgnoreUse = true,
    bool ContinueOnError = false, bool DisableForeignKeys = true, bool WriteLogFile = false,
    string? SourceTable = null, TableName? TargetTable = null);

internal sealed record ImportResult(long Executed, long Skipped, long Failed);

/// Runs an SQL dump on its own connection, statement by statement, logging each one. No Avalonia here: it runs in Task.Run.
internal sealed class DumpImporter(Profile profile, DbConnection db, LogOperation op)
{
    internal Action<long>? AfterStatement { get; init; }
    internal Action<long>? AfterCopyRow { get; init; }
    private long executed, skipped, failed, total = 1;
    private TextWriter? file;
    private CountingStream? raw;
    private readonly Stopwatch clock = new();
    // The statement being executed now (set and cleared by the import thread, read by the progress timer).
    private volatile string? current;
    private long currentLine;
    private TimeSpan currentStart;

    public static string LogFileFor(string dump) => dump + ".log";

    private void Refuse(string schema, SqlStatement s)
    {
        failed++;
        string message = Lang.T("{0} is read-only.", schema);
        op.Error(message, s.Text, s.Line);
        file?.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\tline {s.Line}\tERROR\t{message}\t{LogOperation.OneLine(s.Text, 1000)}");
        throw new InvalidOperationException(message);
    }

    public async Task<ImportResult> Run(string path, ImportOptions o, CancellationToken token)
    {
        if (o.Mode == ImportMode.DataOnly && (o.SourceTable == null || o.TargetTable == null))
            throw new ArgumentException("Data-only import needs a source and a target table.", nameof(o));
        total = Math.Max(1, new FileInfo(path).Length);
        string target = o.TargetTable is { } tt ? SchemaOps.Name(profile, tt) : "";
        clock.Restart();
        current = null;
        bool? keys = null;
        // A chosen schema in a full import: the file's own search_path and schema names are reported once.
        bool chosen = o.Mode == ImportMode.Full && o.Schema != null && profile.Engine != Engine.SQLite;
        bool pathWarned = false, schemaWarned = false;
        // Where unqualified names go, as far as the importer can tell; null when unknown.
        string? writing = o.Schema ?? (profile.Engine == Engine.MySQL && profile.Database.Length > 0 ? profile.Database : null);
        using var stream = SqlScriptReader.OpenFile(path, out raw);
        using var reader = new SqlScriptReader(stream, profile.Engine);
        file = o.WriteLogFile ? new StreamWriter(LogFileFor(path), false, new UTF8Encoding(false)) : null;
        // Progress comes from a timer, so a long statement (an index build at the end of a dump) still shows that it runs.
        var ticker = new Timer(_ => Tick(), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
        try
        {
            if (o.Mode == ImportMode.Full && o.Schema != null && profile.Engine != Engine.SQLite)
                await Exec(profile.Engine == Engine.MySQL ? $"USE {profile.Quote(o.Schema)}" : $"SET search_path TO {profile.Quote(o.Schema)}", null, token);
            if (o.DisableForeignKeys) keys = await KeysOff(token);
            while (await reader.NextAsync(token) is { } s)
            {
                token.ThrowIfCancellationRequested();
                if (s.Kind == SqlStatementKind.Meta)
                {
                    skipped++;
                    if (DumpSql.IsConnect(s) && !o.IgnoreUse)
                        op.Add(LogKind.Warning, Lang.T("Line {0}: psql command skipped: {1}", s.Line, s.Text));
                    continue;
                }
                if (o.IgnoreUse && DumpSql.IsUse(s)) { skipped++; continue; }
                if (DumpSql.DeclaredEncoding(s, profile.Engine) is { } encoding && !DumpSql.IsUtf8(encoding, profile.Engine))
                    throw new InvalidDataException(Lang.T("The file is encoded in {0}; RowPeek imports UTF-8 dumps only. Convert it to UTF-8 first.", encoding));
                if (chosen && DumpSql.SetsSearchPath(s, profile.Engine))
                {
                    skipped++;
                    if (!pathWarned)
                        op.Add(LogKind.Warning, Lang.T("The file sets its own search_path; objects named with a schema in the file go to that schema."));
                    pathWarned = true;
                    continue;
                }
                if (chosen && !schemaWarned && DumpSql.Target(s, profile.Engine) is { Schema: { } named }
                    && !SchemaOps.SameSchema(profile.Engine, named, o.Schema!))
                {
                    op.Add(LogKind.Warning, Lang.T("The file names schema {0}; its objects are created there, not in {1}.", named, o.Schema!));
                    schemaWarned = true;
                }
                // A read-only database is never written, whatever the file says; stop rather than write somewhere else.
                foreach (var switched in DumpSql.SwitchedSchemas(s, profile.Engine))
                    if (profile.IsReadOnly(switched)) Refuse(switched, s);
                if (DumpSql.Target(s, profile.Engine) is { } written && (written.Schema ?? writing) is { } into && profile.IsReadOnly(into))
                    Refuse(into, s);
                if (DumpSql.SwitchedSchemas(s, profile.Engine) is [var first, ..]) writing = first;
                string sql = s.Text;
                if (o.Mode == ImportMode.DataOnly && !DumpSql.IsSessionSet(s, profile.Engine))
                {
                    if (DumpSql.Target(s, profile.Engine) is not { } t || !SchemaOps.SameSchema(profile.Engine, t.Display, o.SourceTable!))
                    {
                        skipped++;
                        continue;
                    }
                    sql = DumpSql.Retarget(s, t, target);
                }
                try
                {
                    if (s.Kind == SqlStatementKind.Copy) await Copy(sql, reader, s.Line, token);
                    else await Exec(sql, s.Line, token);
                    executed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested)
                {
                    failed++;
                    string message = Hint(ex) is { } hint ? $"{ex.Message} {hint}" : ex.Message;
                    op.Error(message, sql, s.Line);
                    file?.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\tline {s.Line}\tERROR\t{LogOperation.OneLine(message, 1000)}\t{LogOperation.OneLine(sql, 1000)}");
                    if (!o.ContinueOnError || db.State != ConnectionState.Open) throw; // no use going on over a dead connection
                }
                AfterStatement?.Invoke(executed);
            }
        }
        finally
        {
            await ticker.DisposeAsync(); // waits for a running tick, so it cannot overwrite the final summary
            current = null;
            if (keys is { } restore) await KeysOn(restore);
            op.Report(1, Lang.T("{0:N0} executed · {1:N0} skipped · {2:N0} errors in {3}", executed, skipped, failed, Duration(clock.Elapsed)));
            if (file != null) await file.DisposeAsync();
            file = null;
        }
        return new ImportResult(executed, skipped, failed);
    }

    private void Tick()
    {
        if (raw == null) return;
        var elapsed = clock.Elapsed;
        double read = Math.Min(1, (double)raw.Count / total);
        string? sql = current;
        var running = sql == null ? TimeSpan.Zero : elapsed - currentStart;
        // Bytes read run ahead of the statements executed; the operation is not done until the last one finishes.
        op.Report(Math.Min(read, 0.99), Summary(read, executed, skipped, failed, elapsed, sql, currentLine, running));
    }

    /// The progress line: share of the file read, counters, rate and time left; once the whole file is read the
    /// time left is unknown (the last statements, often index builds, can take long), and a statement running for
    /// over two seconds is named with its line and time.
    internal static string Summary(double read, long executed, long skipped, long failed, TimeSpan elapsed,
        string? sql, long line, TimeSpan running)
    {
        double rate = executed / Math.Max(0.001, elapsed.TotalSeconds);
        string text = read >= 1
            ? Lang.T("File read · finishing the last statements · {0:N0} executed · {1:N0} skipped · {2:N0} errors · {3} elapsed",
                executed, skipped, failed, Duration(elapsed))
            : Lang.T("{0:P0} · {1:N0} executed · {2:N0} skipped · {3:N0} errors · {4:N0}/s · {5} left",
                read, executed, skipped, failed, rate,
                read > 0.001 ? Duration(TimeSpan.FromSeconds(elapsed.TotalSeconds * (1 - read) / read)) : "…");
        if (sql != null && running >= TimeSpan.FromSeconds(2))
            text += " · " + Lang.T("line {0}: {1} — {2} s", line, LogOperation.OneLine(sql, 60), (int)running.TotalSeconds);
        return text;
    }

    internal static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    private async Task Exec(string sql, long? line, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        var timer = Stopwatch.StartNew();
        Running(sql, line);
        int rows;
        try { rows = await cmd.ExecuteNonQueryAsync(token); }
        finally { current = null; }
        op.Statement(sql, timer.Elapsed, rows >= 0 ? rows : null, line);
        file?.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\tline {line}\t{timer.ElapsedMilliseconds} ms\t{LogOperation.OneLine(sql, 1000)}");
    }

    private void Running(string sql, long? line)
    {
        currentLine = line ?? 0;
        currentStart = clock.Elapsed;
        current = sql;
    }

    private async Task Copy(string sql, SqlScriptReader reader, long line, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        long rows = 0;
        var writer = (NpgsqlCopyTextWriter)await ((NpgsqlConnection)db).BeginTextImportAsync(sql, token);
        Running(sql, line);
        try
        {
            while (await reader.NextCopyLineAsync(token) is { } data)
            {
                await writer.WriteAsync(data);
                await writer.WriteAsync('\n');
                AfterCopyRow?.Invoke(++rows);
                if ((rows & 255) == 0) token.ThrowIfCancellationRequested();
            }
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            // Disposing the writer would commit the rows sent so far: cancel the COPY instead.
            try { await writer.CancelAsync(); } catch { /* the original error is the one to report */ }
            try { await writer.DisposeAsync(); } catch { /* already cancelled */ }
            throw;
        }
        finally { current = null; }
        await writer.DisposeAsync();
        op.Statement(sql, timer.Elapsed, rows, line);
        file?.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\tline {line}\t{timer.ElapsedMilliseconds} ms\t{LogOperation.OneLine(sql, 1000)} ({rows} rows)");
    }

    /// Turns foreign key checks off; returns what KeysOn needs, or null when nothing was changed.
    private async Task<bool?> KeysOff(CancellationToken token)
    {
        switch (profile.Engine)
        {
            case Engine.MySQL:
                await Exec("SET FOREIGN_KEY_CHECKS=0", null, token);
                return true;
            case Engine.SQLite:
                bool on;
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA foreign_keys";
                    on = Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) == 1;
                }
                await Exec("PRAGMA foreign_keys=OFF", null, token);
                return on;
            default:
                try
                {
                    await Exec("SET session_replication_role = replica", null, token);
                    return true;
                }
                catch (DbException ex)
                {
                    op.Add(LogKind.Warning, Lang.T("Foreign key checks stay on: {0}", ex.Message));
                    return null;
                }
        }
    }

    private async Task KeysOn(bool restore)
    {
        string sql = profile.Engine switch
        {
            Engine.MySQL => "SET FOREIGN_KEY_CHECKS=1",
            Engine.SQLite => restore ? "PRAGMA foreign_keys=ON" : "",
            _ => "SET session_replication_role = DEFAULT"
        };
        if (sql.Length == 0) return;
        try { await Exec(sql, null, CancellationToken.None); }
        catch (Exception ex) { op.Add(LogKind.Warning, Lang.T("Could not restore foreign key checks: {0}", ex.Message)); }
    }

    internal static string? Hint(Exception ex)
    {
        if (ex.Message.Contains("max_allowed_packet", StringComparison.OrdinalIgnoreCase) || ex is MySqlException { Number: 1153 })
            return Lang.T("Hint: raise max_allowed_packet on the server, for example SET GLOBAL max_allowed_packet = 1073741824, and run the import again.");
        if (ex is MySqlException && ex.Message.Contains("0000-00-00", StringComparison.Ordinal))
            return Lang.T("Hint: strict SQL mode rejects zero dates; add SET SQL_MODE = '' at the top of the file or relax the server's SQL mode.");
        return null;
    }
}
