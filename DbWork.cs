using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace RowPeek;

/// Microsoft.Data.Sqlite runs its "async" calls synchronously, so on SQLite a query would hold the UI thread and the
/// Stop button could never be clicked. These helpers move SQLite work to a pool thread and let Stop interrupt it;
/// for MySQL and PostgreSQL, whose drivers are truly asynchronous, they run the work as it is.
internal static class DbWork
{
    public static async Task<T> Run<T>(DbConnection db, Func<Task<T>> work, CancellationToken token)
    {
        if (db is not SqliteConnection sqlite) return await work();
        token.ThrowIfCancellationRequested();
        using var stop = token.Register(() =>
        {
            try { if (sqlite.Handle is { } handle) SQLitePCL.raw.sqlite3_interrupt(handle); }
            catch { /* closed meanwhile: nothing left to stop */ }
        });
        try { return await Task.Run(work, CancellationToken.None); }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }

    public static Task Run(DbConnection db, Func<Task> work, CancellationToken token) =>
        Run(db, async () => { await work(); return true; }, token);
}
