using System.Data.Common;
using System.Diagnostics;

namespace RowPeek;

internal sealed record CsvMapping(string Column, int FileIndex);
internal sealed record CsvImportOptions(CsvFormat Format, IReadOnlyList<CsvMapping> Mapping, bool EmptyIsNull,
    string? NullText, bool Trim, int? BatchSize, bool SkipBadRows);
internal sealed record CsvImportResult(long Imported, long Skipped);
internal sealed record CsvImportRequest(string Path, CsvImportOptions Options);

internal sealed class CsvImporter(Profile profile, DbConnection db, LogOperation op)
{
    public async Task<CsvImportResult> Run(string path, TableName table, CsvImportOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (profile.IsReadOnly(table.Schema)) throw new InvalidOperationException(Lang.T("{0} is read-only.", table.Schema));
        if (options.Mapping.Count is < 1 or > 30000 || options.BatchSize is <= 0 || options.SkipBadRows && options.BatchSize == null)
            throw new ArgumentException(nameof(options));
        string target = profile.Quote(table.Schema) + "." + profile.Quote(table.Table);
        string columns = string.Join(", ", options.Mapping.Select(m => profile.Quote(m.Column)));
        string prefix = $"INSERT INTO {target} ({columns}) VALUES ";
        bool transactional = await TableSql.Transactional(db, profile, table, token);
        if (!transactional) op.Add(LogKind.Warning, Lang.T("No transactions · changes cannot be rolled back"));
        int capacity = transactional ? Math.Min(500, 30000 / options.Mapping.Count) : 1;
        var pending = new List<CsvRecord>(capacity);
        var timer = Stopwatch.StartNew();
        long committed = 0, inTransaction = 0, skipped = 0, lastUpdate = 0;
        int batchRows = 0;
        using var file = SqlScriptReader.OpenFile(path, out var raw);
        using var reader = new CsvReader(file, options.Format, token);
        int expected = reader.Header?.Length ?? 0;
        int required = options.Mapping.Max(m => m.FileIndex) + 1;
        DbTransaction? transaction = null;
        try
        {
            while (reader.Next(token) is { } row)
            {
                if (expected == 0) expected = row.Fields.Length;
                if (row.Fields.Length < required)
                {
                    string message = Lang.T("Line {0}: expected {1} fields, found {2}.", row.Line, Math.Max(required, expected), row.Fields.Length);
                    if (!options.SkipBadRows) throw new InvalidDataException(message);
                    op.Error(message, line: row.Line);
                    skipped++;
                }
                else pending.Add(row);
                batchRows++;
                bool boundary = batchRows == options.BatchSize;
                if (boundary || pending.Count == capacity) await Flush();
                if (boundary) await Commit();
                if (timer.ElapsedMilliseconds - lastUpdate >= 250)
                {
                    lastUpdate = timer.ElapsedMilliseconds;
                    op.Report(raw.Count / (double)Math.Max(1, raw.Length), Lang.T("Imported {0} rows into {1}", committed + inTransaction, target));
                }
            }
            await Flush();
            await Commit();
        }
        catch (Exception ex)
        {
            string count = Lang.T("Imported {0} rows into {1}", committed, target);
            if (token.IsCancellationRequested || ex is OperationCanceledException)
            {
                op.Add(LogKind.Warning, count);
                throw new OperationCanceledException(token);
            }
            throw new InvalidDataException($"{ex.Message} · {count}", ex);
        }
        finally { if (transaction != null) await transaction.DisposeAsync(); }

        string summary = Lang.T("Imported {0} rows into {1} in {2:N1} s", committed, target, timer.Elapsed.TotalSeconds);
        op.Add(LogKind.Success, summary);
        if (skipped > 0) op.Add(LogKind.Warning, Lang.T("skipped {0}", skipped));
        op.Report(1, summary);
        return new(committed, skipped);

        async Task Commit()
        {
            token.ThrowIfCancellationRequested();
            if (transaction != null)
            {
                await transaction.CommitAsync(token);
                await transaction.DisposeAsync();
                transaction = null;
                committed += inTransaction;
                inTransaction = 0;
            }
            batchRows = 0;
        }

        async Task Execute(IReadOnlyList<CsvRecord> rows)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            var groups = new List<string>(rows.Count);
            foreach (var row in rows)
            {
                var args = new List<string>(options.Mapping.Count);
                foreach (var mapping in options.Mapping)
                {
                    var field = row.Fields[mapping.FileIndex];
                    string value = options.Trim ? field.Text.Trim() : field.Text;
                    bool isNull = !field.Quoted && (options.EmptyIsNull && value.Length == 0 ||
                        !string.IsNullOrEmpty(options.NullText) && value == options.NullText);
                    args.Add(TableSql.Parameter(cmd, isNull ? DBNull.Value : value).ParameterName);
                }
                groups.Add("(" + string.Join(",", args) + ")");
            }
            cmd.CommandText = prefix + string.Join(",", groups);
            await cmd.ExecuteNonQueryAsync(token);
            if (transactional) inTransaction += rows.Count;
            else committed += rows.Count;
        }

        async Task Savepoint(string action)
        {
            if (!transactional) return;
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = action + " csv_rows";
            await cmd.ExecuteNonQueryAsync(token);
        }

        async Task Flush()
        {
            if (pending.Count == 0) return;
            if (transactional) transaction ??= await db.BeginTransactionAsync(token);
            await Savepoint("SAVEPOINT");
            try { await Execute(pending); }
            catch (DbException error) when (!token.IsCancellationRequested)
            {
                if (!transactional)
                {
                    long line = pending[0].Line;
                    string message = Lang.T("Line {0}: {1}", line, error.Message);
                    op.Error(message, line: line);
                    if (!options.SkipBadRows) throw new InvalidDataException(message, error);
                    skipped++;
                    pending.Clear();
                    return;
                }
                // Retry under savepoints to locate the failing file line, also on PostgreSQL.
                await Savepoint("ROLLBACK TO SAVEPOINT");
                foreach (var row in pending)
                {
                    try { await Execute([row]); }
                    catch (DbException ex) when (!token.IsCancellationRequested)
                    {
                        string message = Lang.T("Line {0}: {1}", row.Line, ex.Message);
                        op.Error(message, line: row.Line);
                        if (!options.SkipBadRows) throw new InvalidDataException(message, ex);
                        await Savepoint("ROLLBACK TO SAVEPOINT");
                        skipped++;
                        continue;
                    }
                    // Keep successful retries when a later row fails.
                    await Savepoint("RELEASE SAVEPOINT");
                    await Savepoint("SAVEPOINT");
                }
            }
            await Savepoint("RELEASE SAVEPOINT");
            pending.Clear();
        }
    }
}
