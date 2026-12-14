using System.Data.Common;
using System.Runtime.CompilerServices;

namespace RowPeek;

/// The rows of one result read from an open reader one at a time; disposing closes the reader.
internal sealed class RowStream : IAsyncDisposable
{
    private readonly DbCommand? command;
    private readonly DbDataReader reader;

    public string[] Names { get; }
    public bool[] Numeric { get; }
    public Func<object, string>[] Formats { get; }

    public RowStream(DbCommand? command, DbDataReader reader)
    {
        this.command = command;
        this.reader = reader;
        Names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        Formats = Enumerable.Range(0, Names.Length).Select(i => TableSql.FormatterFor(reader.GetDataTypeName(i))).ToArray();
        Numeric = Enumerable.Range(0, Names.Length).Select(i => TableSql.IsNumeric(reader.GetFieldType(i))).ToArray();
    }

    /// Raw cells as TableSql.ReadCell gives them; NULL is null.
    public async IAsyncEnumerable<object?[]> Rows([EnumeratorCancellation] CancellationToken token = default)
    {
        while (await reader.ReadAsync(token))
        {
            var row = new object?[Names.Length];
            for (int i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : TableSql.ReadCell(reader, i);
            yield return row;
        }
    }

    /// Closes the reader and command; a stream made without a command leaves the reader to its owner.
    public async ValueTask DisposeAsync()
    {
        if (command == null) return;
        await reader.DisposeAsync();
        await command.DisposeAsync();
    }
}

/// The SELECT behind a table page, with and without paging: the page and a full export read the same rows in the same order.
internal static class TableExport
{
    /// ORDER BY items: the chosen column first, then the key (or a physical row id), so every read of the table agrees.
    internal static async Task<List<string>> Order(DbConnection db, Profile profile, string target, string[] keys, string? sortBy,
        bool descending, CancellationToken token, bool view = false)
    {
        var order = new List<string>();
        if (sortBy != null) order.Add(profile.Quote(sortBy) + (descending ? " DESC" : " ASC"));
        order.AddRange(keys.Where(k => k != sortBy).Select(profile.Quote));
        // Views have no physical row identifiers. Some projected types also have no ordering operator.
        if (view || keys.Length > 0) return order;
        if (profile.Engine == Engine.PostgreSQL) order.AddRange(["tableoid", "ctid"]);
        else
        {
            using var schema = db.CreateCommand();
            schema.CommandText = $"SELECT * FROM {target} LIMIT 0";
            using var fields = await schema.ExecuteReaderAsync(token);
            var namesInTable = Enumerable.Range(0, fields.FieldCount).Select(fields.GetName).ToList();
            var rowid = profile.Engine == Engine.SQLite
                ? new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(n => !namesInTable.Contains(n, StringComparer.OrdinalIgnoreCase))
                : null;
            if (rowid != null) order.Add(rowid);
            else order.AddRange(namesInTable.Where(n => n != sortBy).Select(profile.Quote));
        }
        return order;
    }

    /// SELECT * with the condition and order, without paging.
    internal static string SelectText(string target, string condition, IReadOnlyList<string> order) =>
        $"SELECT * FROM {target}" + (condition.Length == 0 ? "" : " WHERE (" + condition + ")")
        + (order.Count == 0 ? "" : " ORDER BY " + string.Join(", ", order));

    /// Every row of the table that matches the filter, in the order the page shows. The command has no timeout:
    /// a big table may take as long as it takes.
    internal static async Task<RowStream> Open(DbConnection db, Profile profile, TableName table, string predicate, string? sortBy,
        bool descending, CancellationToken token, bool view = false)
    {
        string target = $"{profile.Quote(table.Schema)}.{profile.Quote(table.Table)}";
        var keys = await TableSql.Keys(db, profile, table, token);
        string[] known;
        using (var probe = db.CreateCommand())
        {
            probe.CommandText = $"SELECT * FROM {target} LIMIT 0";
            using var fields = await probe.ExecuteReaderAsync(token);
            known = Enumerable.Range(0, fields.FieldCount).Select(fields.GetName).ToArray();
        }
        var cmd = db.CreateCommand();
        try
        {
            cmd.CommandTimeout = 0;
            string condition = TableSql.Predicate(cmd, profile, predicate, known);
            cmd.CommandText = SelectText(target, condition, await Order(db, profile, target, keys, sortBy, descending, token, view));
            return new RowStream(cmd, await cmd.ExecuteReaderAsync(token));
        }
        catch
        {
            cmd.Dispose();
            throw;
        }
    }
}
