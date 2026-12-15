using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RowPeek;

internal sealed record PlanNode(string Operation, List<PlanNode> Children, string Details = "",
    double? StartupCost = null, double? TotalCost = null, double? Rows = null, double? ActualRows = null,
    double? ActualMs = null, long? Loops = null, bool FullScan = false)
{
    public double? ErrorFactor
    {
        get
        {
            if (Rows is not double estimate || ActualRows is not double actual || estimate == actual) return null;
            double ratio = Math.Max(estimate, actual) / Math.Min(estimate, actual);
            return ratio >= 10 ? ratio : null;
        }
    }

    public string Render(string indent = "")
    {
        string metrics = TotalCost == null ? "" : FormattableString.Invariant($"  (cost={StartupCost}..{TotalCost} rows={Rows})");
        if (ActualRows != null) metrics += FormattableString.Invariant($" (actual time={ActualMs} rows={ActualRows} loops={Loops})");
        return indent + "-> " + Operation + metrics + "\n" +
            (Details.Length == 0 ? "" : indent + "   " + Details.Replace("\n", "\n" + indent + "   ") + "\n") +
            string.Concat(Children.Select(n => n.Render(indent + "  ")));
    }
}

internal static class QueryPlan
{
    internal static async Task<string> Single(string sql, Engine engine, CancellationToken token)
    {
        using var script = new SqlScriptReader(sql, engine);
        if (await script.NextAsync(token) is not { Kind: SqlStatementKind.Sql, CustomDelimiterLength: 0 } one ||
            await script.NextAsync(token) != null || ConsoleGuard.Scan(one.Text, engine).Code.Contains(';'))
            throw new InvalidOperationException(Lang.T("Select one statement to explain."));
        return one.Text;
    }

    internal static async Task<(PlanNode Root, string Text)> Explain(DbConnection db, Profile profile, string statement,
        bool analyze, CancellationToken token)
    {
        var engine = profile.Engine;
        string sql = await Single(statement, engine, token);
        bool maria = engine == Engine.MySQL && db.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
        string prefix = engine switch
        {
            Engine.SQLite when analyze => throw new NotSupportedException(),
            Engine.SQLite => "EXPLAIN QUERY PLAN ",
            Engine.PostgreSQL => analyze ? "EXPLAIN (FORMAT JSON, ANALYZE, BUFFERS) " : "EXPLAIN (FORMAT JSON) ",
            _ when analyze => maria ? "ANALYZE FORMAT=JSON " : "EXPLAIN ANALYZE ",
            _ => "EXPLAIN FORMAT=JSON "
        };
        await using var tx = analyze ? await Begin(db, engine, token) : null;
        try
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = prefix + sql;
            using var reader = await cmd.ExecuteReaderAsync(token);
            if (engine == Engine.SQLite)
            {
                var rows = new List<(int Id, int Parent, string Detail)>();
                while (await reader.ReadAsync(token)) rows.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(3)));
                return (FromSqlite(rows), string.Join("\n", rows.Select(r => $"{r.Id}|{r.Parent}|0|{r.Detail}")));
            }
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException(Lang.T("No plan returned."));
            string text = reader.GetString(0);
            if (engine == Engine.PostgreSQL)
            {
                var root = FromPostgresJson(text);
                return (root, root.Render());
            }
            return (analyze && !maria ? FromMySqlAnalyzeText(text) : FromMySqlJson(text), text);
        }
        finally
        {
            if (tx != null) await tx.RollbackAsync(CancellationToken.None);
        }
    }

    // ANALYZE runs inside our own transaction, which must not meet one the user opened in the console: MySQL would
    // commit theirs on START TRANSACTION and our ROLLBACK would discard it on PostgreSQL.
    private static async Task<DbTransaction> Begin(DbConnection db, Engine engine, CancellationToken token)
    {
        string busy = Lang.T("Finish the open transaction (COMMIT or ROLLBACK) before EXPLAIN ANALYZE.");
        if (engine == Engine.MySQL)
        {
            // Setting the next transaction's characteristics fails with 1568 while a transaction is in progress.
            using var probe = db.CreateCommand();
            probe.CommandText = "SET TRANSACTION ISOLATION LEVEL REPEATABLE READ";
            try { await probe.ExecuteNonQueryAsync(token); }
            catch (MySqlConnector.MySqlException ex) when (ex.Number == 1568) { throw new InvalidOperationException(busy); }
        }
        try { return await db.BeginTransactionAsync(token); }
        catch (InvalidOperationException) when (engine == Engine.PostgreSQL && db.State == System.Data.ConnectionState.Open)
        {
            throw new InvalidOperationException(busy);
        }
    }

    private static double? Number(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string? Field(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ToString() : null;

    internal static PlanNode FromPostgresJson(string text)
    {
        using var doc = JsonDocument.Parse(text, new() { MaxDepth = 512 });
        return Parse(doc.RootElement[0].GetProperty("Plan"));

        static PlanNode Parse(JsonElement e)
        {
            string? Get(string name) => Field(e, name);
            string type = Get("Node Type")!;
            string op = type;
            if (Get("Index Name") is string index) op += " using " + index;
            if (Get("Relation Name") is string table) op += " on " + table;
            if (Get("Alias") is string alias && alias != Get("Relation Name")) op += " " + alias;
            double? rows = Number(Get("Plan Rows"));
            var details = e.EnumerateObject().Where(p => p.Name != "Plans")
                .OrderBy(p => p.Name is "Filter" or "Index Cond" or "Hash Cond" or "Sort Key" or "Join Filter" or "Index Name" ? 0 : 1);
            return new(op, e.TryGetProperty("Plans", out var plans) ? plans.EnumerateArray().Select(Parse).ToList() : [],
                string.Join("\n", details.Select(p => $"{p.Name}: {p.Value}")), Number(Get("Startup Cost")),
                Number(Get("Total Cost")), rows, Number(Get("Actual Rows")), Number(Get("Actual Total Time")),
                (long?)Number(Get("Actual Loops")), type == "Seq Scan" && rows > 1000);
        }
    }

    internal static PlanNode FromMySqlJson(string text)
    {
        using var doc = JsonDocument.Parse(text, new() { MaxDepth = 512 });
        return Parse("query_block", doc.RootElement.GetProperty("query_block"));

        static PlanNode Parse(string label, JsonElement e)
        {
            string? Get(string name) => Field(e, name);
            var children = new List<PlanNode>();
            var details = new List<string>();
            e.TryGetProperty("cost_info", out var cost);
            foreach (var p in e.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Object && p.Name != "cost_info") children.Add(Parse(p.Name, p.Value));
                else if (p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() > 0 && p.Value[0].ValueKind == JsonValueKind.Object)
                {
                    foreach (var item in p.Value.EnumerateArray())
                    {
                        if (item.TryGetProperty("table", out var table)) children.Add(Parse("table", table));
                        else children.Add(Parse(p.Name, item));
                    }
                }
                else details.Add($"{p.Name}: {p.Value}");
            }
            string? access = Get("access_type");
            string op = Get("table_name") is string name ? $"{access} on {name}" : label;
            if (Get("key") is string key) op += " using " + key;
            return new(op, children, string.Join("\n", details), null,
                Number(Field(cost, "query_cost") ?? Field(cost, "prefix_cost") ?? Field(cost, "read_cost")),
                Number(Get("rows_examined_per_scan") ?? Get("rows")), Number(Get("r_rows")),
                Number(Get("r_total_time_ms")), (long?)Number(Get("r_loops")), access == "ALL");
        }
    }

    internal static PlanNode FromMySqlAnalyzeText(string text)
    {
        var root = new PlanNode("EXPLAIN", []);
        var stack = new Stack<(int Depth, PlanNode Node)>();
        stack.Push((-1, root));
        foreach (string line in text.Split('\n'))
        {
            int depth = line.IndexOf("-> ", StringComparison.Ordinal);
            if (depth < 0) continue;
            string body = line[(depth + 3)..].Trim();
            string op = Regex.Split(body, @"\s+\((?:cost=|actual time=|never executed)")[0];
            double? Metric(string pattern) => Number(Regex.Match(body, pattern + @"([\d.eE+-]+)").Groups[1].Value);
            var node = new PlanNode(op, [], body, null, Metric(@"\(cost="), Metric(@"\(cost=[^)]*?rows="),
                Metric(@"\(actual time=[^)]*?rows="), Metric(@"\(actual time=[\d.eE+-]+?\.\."), (long?)Metric("loops="),
                op.StartsWith("Table scan on ", StringComparison.OrdinalIgnoreCase));
            while (stack.Peek().Depth >= depth) stack.Pop();
            stack.Peek().Node.Children.Add(node);
            stack.Push((depth, node));
        }
        return root.Children.Count == 1 ? root.Children[0] : root;
    }

    internal static PlanNode FromSqlite(IEnumerable<(int Id, int Parent, string Detail)> rows)
    {
        var groups = rows.ToLookup(r => r.Parent);
        List<PlanNode> Build(int parent) => groups[parent].Select(r =>
            new PlanNode(r.Detail, Build(r.Id), r.Detail, FullScan: r.Detail.StartsWith("SCAN ") &&
                !r.Detail.Contains(" USING ") && !r.Detail.StartsWith("SCAN CONSTANT "))).ToList();
        var roots = Build(0);
        return roots.Count == 1 ? roots[0] : new("QUERY PLAN", roots);
    }
}
