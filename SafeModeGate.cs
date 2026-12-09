using System.Text.Json.Serialization;

namespace RowPeek;

[JsonConverter(typeof(JsonStringEnumConverter<DeploymentTier>))]
internal enum DeploymentTier { None, Local, Development, Staging, Production }
[JsonConverter(typeof(JsonStringEnumConverter<SafeMode>))]
internal enum SafeMode { Off, ConfirmChanges, ConfirmAll }

internal sealed record SafeModeRequest(string Sql, string Banner, string? Warning, string Summary);

internal static class SafeModeGate
{
    internal static string Banner(Profile p, string? database) => string.Join(" · ", new[] {
        p.Tier == DeploymentTier.None ? null : Lang.T(p.Tier.ToString()), p.Name, database }.Where(s => !string.IsNullOrEmpty(s)));

    internal static SafeModeRequest? Check(Profile p, string sql, string? database)
    {
        if (p.EffectiveSafety == SafeMode.Off || p.ReadOnly) return null;
        using var reader = new SqlScriptReader(sql, p.Engine);
        List<string> shown = [], warnings = [];
        int hidden = 0;
        while (reader.NextAsync(default).GetAwaiter().GetResult() is { } statement)
        {
            if (statement.Kind == SqlStatementKind.Meta) continue;
            var tokens = SqlFormatter.Tokens(statement.Text, p.Engine)?.Where(t => !t.IsComment).ToArray() ?? [];
            string first = tokens.FirstOrDefault().Text?.ToUpperInvariant() ?? "";
            bool session = first is "BEGIN" or "COMMIT" or "ROLLBACK" or "END" or "USE" or "SET" or "RESET" or "SAVEPOINT" or "RELEASE" or "START";
            if (session || p.EffectiveSafety == SafeMode.ConfirmChanges && !ConsoleGuard.Changes(statement.Text, p.Engine))
            { hidden++; continue; }
            shown.Add(statement.Text);
            if (UnboundedWarning(tokens) is { } warning) warnings.Add(warning);
        }
        return shown.Count == 0 ? null : new(string.Join(";\n\n", shown), Banner(p, database ?? ConsoleGuard.DefaultSchema(p)),
            warnings.Count == 0 ? null : string.Join("\n", warnings), hidden > 0 ? Lang.T("+ {0} read-only statements", hidden) : "");
    }

    private static string? UnboundedWarning(SqlToken[] tokens)
    {
        var top = new List<SqlToken>();
        int depth = 0;
        foreach (var t in tokens)
        {
            if (t.Is("(")) depth++;
            else if (t.Is(")")) depth--;
            else if (depth == 0) top.Add(t);
        }
        int verb = 0;
        if (top.FirstOrDefault().Text?.ToUpperInvariant() == "WITH")
            verb = top.FindIndex(t => t.Kind == SqlTokenKind.Word && t.Text.ToUpperInvariant() is "UPDATE" or "DELETE" or "SELECT" or "INSERT");
        if (verb < 0 || verb >= top.Count) return null;
        string kind = top[verb].Text.ToUpperInvariant();
        if (kind is not ("UPDATE" or "DELETE" or "TRUNCATE") || top.Any(t => t.Kind == SqlTokenKind.Word && t.Text.Equals("WHERE", StringComparison.OrdinalIgnoreCase))) return null;
        int i = verb + 1;
        while (i < top.Count && top[i].Kind == SqlTokenKind.Word && top[i].Text.ToUpperInvariant() is "FROM" or "ONLY" or "TABLE" or "LOW_PRIORITY" or "IGNORE" or "QUICK") i++;
        if (i >= top.Count) return null;
        string table = top[i].Text;
        while (i + 2 < top.Count && top[i + 1].Is(".")) { table += "." + top[i + 2].Text; i += 2; }
        return kind switch {
            "UPDATE" => Lang.T("UPDATE without WHERE changes every row of {0}.", table),
            "DELETE" => Lang.T("DELETE without WHERE deletes every row of {0}.", table),
            _ => Lang.T("TRUNCATE removes every row of {0}.", table)
        };
    }
}
