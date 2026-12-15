using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

internal enum MigrationStep
{
    DropForeign, DropTrigger, DropView, DropRoutine, DropSequence, Sequence,
    DropIndex, Table, DropTable, Index, Foreign, View, Routine, Trigger
}

internal sealed record ObjectDiff(string Kind, string Name, string? Source, string? Target)
{
    internal List<(MigrationStep Step, string Sql)> Changes { get; } = [];
    internal Dictionary<string, string> RestoreTriggers { get; } = [];
    internal string? Schema { get; set; }
    internal bool Identical => Changes.Count == 0;
    internal void Add(MigrationStep step, string sql, bool danger = false) =>
        Changes.Add((step, (danger ? "-- WARNING: drops data\n" : "") + sql.TrimEnd().TrimEnd(';') + ";"));
}

internal static partial class SchemaDiff
{
    internal static List<ObjectDiff> Compare(SchemaSnapshot source, SchemaSnapshot target, CompareOptions options)
    {
        var p = target.Profile;
        if (source.Profile.Engine != p.Engine)
            throw new InvalidOperationException(Lang.T("Only schemas of the same engine can be compared."));
        var result = new List<ObjectDiff>();
        var visited = new HashSet<string>();
        void Visit(string name)
        {
            if (!visited.Add(name)) return;
            source.Tables.TryGetValue(name, out var a);
            target.Tables.TryGetValue(name, out var b);
            if (a != null)
                foreach (var fk in a.ForeignKeys)
                    if (fk.Target is { } t && t.Schema == source.Schema && source.Tables.ContainsKey(t.Table)) Visit(t.Table);
            try { result.Add(Table(p, source.Schema, new(target.Schema, name), a, b, options)); }
            catch (FormatException)
            {
                // A definition outside TableDdl's supported grammar must not hide the rest of the schema.
                string? Describe(TableStructure? s) => s == null ? null : s.Source ??
                    string.Join("\n", s.Columns.Select(c => c.ToString()).Concat(s.Checks)
                        .Concat(s.Keys.Concat(s.Indexes).Concat(s.ForeignKeys).Select(k =>
                            $"{k.Kind} {k.Name} ({string.Join(", ", k.Columns)}) {k.Target?.Table} {k.Where}")));
                var manual = new ObjectDiff("tables", name, Describe(a), Describe(b));
                if (manual.Source != manual.Target)
                    manual.Add(MigrationStep.Table, "-- WARNING: manual migration required for " + p.Quote(name).ReplaceLineEndings(" "));
                result.Add(manual);
            }
        }
        foreach (var name in source.Tables.Keys.Union(target.Tables.Keys)) Visit(name);

        var left = source.Objects.Where(x => options.Includes(x.Key.Kind))
            .ToDictionary(x => x.Key with { Schema = target.Schema }, x => x.Value);
        foreach (var o in left.Keys.Union(target.Objects.Keys).Where(o => options.Includes(o.Kind)))
        {
            left.TryGetValue(o, out var a);
            target.Objects.TryGetValue(o, out var b);
            var row = new ObjectDiff(o.Kind, o.Label, a, b);
            result.Add(row);
            var create = a == null ? null : Rewrite(p, o, a, source.Schema);
            if (create != null && b != null && Normalize(p, create, target.Schema) == Normalize(p, Rewrite(p, o, b, target.Schema), target.Schema)) continue;
            var (drop, add) = o.Kind switch
            {
                "triggers" => (MigrationStep.DropTrigger, MigrationStep.Trigger),
                "sequences" => (MigrationStep.DropSequence, MigrationStep.Sequence),
                _ when o.View => (MigrationStep.DropView, MigrationStep.View),
                _ => (MigrationStep.DropRoutine, MigrationStep.Routine)
            };
            if (b != null && create != null && o.Kind == "sequences")
            {
                row.Add(add, "ALTER" + create["CREATE".Length..]);
                continue;
            }
            if (b != null) row.Add(drop, SchemaObjects.DropSql(p, o));
            if (create != null) row.Add(add, create);
        }
        foreach (var d in result) d.Schema = target.Schema;
        return result;
    }

    internal static string Script(IEnumerable<ObjectDiff> chosen, Profile target)
    {
        var objects = chosen.ToList();
        var list = objects.SelectMany(d => d.Changes).OrderBy(c => c.Step).ToList();
        foreach (var trigger in objects.SelectMany(d => d.RestoreTriggers))
            if (!list.Contains((MigrationStep.DropTrigger, trigger.Key + ";")))
                list.Add((MigrationStep.Trigger, trigger.Value.TrimEnd(';') + ";"));
        string sql = string.Join("\n\n", list.Select(c => target.Engine == Engine.MySQL &&
            c.Step is MigrationStep.Routine or MigrationStep.Trigger && c.Sql[..^1].Contains(';')
            ? "DELIMITER ;;\n" + c.Sql + ";\nDELIMITER ;" : c.Sql));
        // Unqualified names in MariaDB view and routine bodies resolve in the current database, which must be the target.
        if (target.Engine == Engine.MySQL && sql.Length > 0 && objects.FirstOrDefault(d => !d.Identical)?.Schema is { } schema)
            sql = $"USE {target.Quote(schema)};\n\n" + sql;
        if (target.Engine == Engine.SQLite && list.Any(c => c.Step is MigrationStep.Table or MigrationStep.DropTable))
            return "PRAGMA foreign_keys=OFF;\nBEGIN IMMEDIATE;\n\n" + sql + "\n\nCOMMIT;\nPRAGMA foreign_keys=ON;";
        return sql;
    }

    private static string Normalize(Profile p, string sql, string schema)
    {
        if (p.Engine == Engine.SQLite) return sql;
        var tokens = SqlFormatter.Tokens(sql.TrimEnd().TrimEnd(';'), p.Engine);
        if (tokens == null) return sql;
        // MariaDB leaves names in the current database unqualified, so a schema read as the current one must
        // match the same schema read from elsewhere.
        if (p.Engine == Engine.MySQL)
            tokens = tokens.Where((t, i) => !(i + 1 < tokens.Count && tokens[i + 1].Text == "." && Own(t) ||
                t.Text == "." && i > 0 && Own(tokens[i - 1]))).ToList();
        return string.Join("\u001f", tokens.Select(t =>
            t.Kind == SqlTokenKind.Word && SqlFormatter.IsKeyword(t.Text.ToUpperInvariant()) ? t.Text.ToUpperInvariant() : t.Text));
        bool Own(SqlToken t) => t.Text.Equals(p.Quote(schema), StringComparison.OrdinalIgnoreCase) ||
            t.Kind == SqlTokenKind.Word && t.Text.Equals(schema, StringComparison.OrdinalIgnoreCase);
    }

    private static string Rewrite(Profile p, SchemaObject o, string sql, string source)
    {
        string kind = o.Kind[..^1].ToUpperInvariant();
        if (p.Engine == Engine.SQLite) return SqliteDefinition.InSchema(sql, p.Quote(o.Schema), kind);
        if (p.Engine == Engine.MySQL)
        {
            sql = Regex.Replace(sql, @"^CREATE\s+(?:ALGORITHM\s*=\s*\w+\s+)?(?:DEFINER\s*=\s*(?:\x60(?:\x60\x60|[^\x60])*\x60|\w+)@(?:\x60(?:\x60\x60|[^\x60])*\x60|[\w%]+)\s+)?", "CREATE ", RegexOptions.IgnoreCase);
        }
        var tokens = SqlFormatter.Tokens(sql, p.Engine) ?? throw new FormatException(Lang.T("Invalid table definition."));
        var text = new StringBuilder(sql);
        int declaration = tokens.FindIndex(t => t.Kind == SqlTokenKind.Word && t.Text.Equals(kind, StringComparison.OrdinalIgnoreCase)) + 1;
        for (int i = tokens.Count - 1; i >= 0; i--)
        {
            var t = tokens[i];
            bool qualified = i + 1 < tokens.Count && tokens[i + 1].Text == ".";
            if (qualified && (t.Text == p.Quote(source) || t.Kind == SqlTokenKind.Word && t.Text == source))
                text.Remove(t.Start, t.Text.Length).Insert(t.Start, p.Quote(o.Schema));
            else if (p.Engine == Engine.MySQL && !qualified && (i == declaration ||
                o.Table != null && i > 0 && tokens[i - 1].Text.Equals("ON", StringComparison.OrdinalIgnoreCase)
                && t.Text == p.Quote(o.Table)))
                text.Insert(t.Start, p.Quote(o.Schema) + ".");
        }
        return text.ToString();
    }
}
