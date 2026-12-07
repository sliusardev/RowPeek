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
    private TimeSpan reported;

    public static string LogFileFor(string dump) => dump + ".log";

    public async Task<ImportResult> Run(string path, ImportOptions o, CancellationToken token)
    {
        if (o.Mode == ImportMode.DataOnly && (o.SourceTable == null || o.TargetTable == null))
            throw new ArgumentException("Data-only import needs a source and a target table.", nameof(o));
        total = Math.Max(1, new FileInfo(path).Length);
        string target = o.TargetTable is { } tt ? SchemaOps.Name(profile, tt) : "";
        clock.Restart();
        reported = TimeSpan.Zero;
        bool? keys = null;
        // A chosen schema in a full import: the file's own search_path and schema names are reported once.
        bool chosen = o.Mode == ImportMode.Full && o.Schema != null && profile.Engine != Engine.SQLite;
        bool pathWarned = false, schemaWarned = false;
        using var stream = SqlScriptReader.OpenFile(path, out raw);
        using var reader = new SqlScriptReader(stream, profile.Engine);
        file = o.WriteLogFile ? new StreamWriter(LogFileFor(path), false, new UTF8Encoding(false)) : null;
        try
        {
            if (o.Mode == ImportMode.Full && o.Schema != null && profile.Engine != Engine.SQLite)
                await Exec(profile.Engine == Engine.MySQL ? $"USE {profile.Quote(o.Schema)}" : $"SET search_path TO {profile.Quote(o.Schema)}", null, token);
            if (o.DisableForeignKeys) keys = await KeysOff(token);
            while (await reader.NextAsync(token) is { } s)
            {
                token.ThrowIfCancellationRequested();
                MaybeReport();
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
            if (keys is { } restore) await KeysOn(restore);
            op.Report(1, Lang.T("{0:N0} executed · {1:N0} skipped · {2:N0} errors in {3}", executed, skipped, failed, Duration(clock.Elapsed)));
            if (file != null) await file.DisposeAsync();
            file = null;
        }
        return new ImportResult(executed, skipped, failed);
    }

    /// Reports progress at most every 250 ms; called by the main loop, Exec and the COPY loop.
    private void MaybeReport()
    {
        if (raw == null) return;
        var elapsed = clock.Elapsed;
        if (elapsed - reported <= TimeSpan.FromMilliseconds(250)) return;
        reported = elapsed;
        Progress(Math.Min(1, (double)raw.Count / total), elapsed);
    }

    private void Progress(double fraction, TimeSpan elapsed)
    {
        double rate = executed / Math.Max(0.001, elapsed.TotalSeconds);
        string left = fraction > 0.001 ? Duration(TimeSpan.FromSeconds(elapsed.TotalSeconds * (1 - fraction) / fraction)) : "…";
        op.Report(fraction, Lang.T("{0:P0} · {1:N0} executed · {2:N0} skipped · {3:N0} errors · {4:N0}/s · {5} left",
            fraction, executed, skipped, failed, rate, left));
    }

    internal static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    private async Task Exec(string sql, long? line, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        var timer = Stopwatch.StartNew();
        int rows = await cmd.ExecuteNonQueryAsync(token);
        op.Statement(sql, timer.Elapsed, rows >= 0 ? rows : null, line);
        file?.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\tline {line}\t{timer.ElapsedMilliseconds} ms\t{LogOperation.OneLine(sql, 1000)}");
        MaybeReport();
    }

    private async Task Copy(string sql, SqlScriptReader reader, long line, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        long rows = 0;
        var writer = (NpgsqlCopyTextWriter)await ((NpgsqlConnection)db).BeginTextImportAsync(sql, token);
        try
        {
            while (await reader.NextCopyLineAsync(token) is { } data)
            {
                await writer.WriteAsync(data);
                await writer.WriteAsync('\n');
                AfterCopyRow?.Invoke(++rows);
                if ((rows & 255) == 0)
                {
                    token.ThrowIfCancellationRequested();
                    MaybeReport();
                }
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
