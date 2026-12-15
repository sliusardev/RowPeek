using System.Text.RegularExpressions;

namespace RowPeek;

// Separate outer CREATE TABLE clauses without splitting strings, CHECKs or type parameters.
internal static class SqliteDefinition
{
    private static readonly Regex Tokens = new("""'(?:''|[^'])*'|"(?:""|[^"])*"|`(?:``|[^`])*`|\[[^\]]*\]|--[^\n]*|/\*[\s\S]*?\*/|\w+|[(),]""");
    internal static IEnumerable<Match> Words(string sql)
    {
        int depth = 0;
        foreach (Match m in Tokens.Matches(sql))
        {
            if (m.Value == ")") depth--;
            if (depth == 0) yield return m;
            if (m.Value == "(") depth++;
        }
    }

    public static string[] Parts(string sql)
    {
        var bounds = Words(sql).Where(m => m.Value is "(" or ")").Take(2).ToArray();
        if (bounds.Length != 2) return [];
        string body = sql[(bounds[0].Index + 1)..bounds[1].Index];
        var parts = new List<string>();
        int start = 0;
        foreach (var comma in Words(body).Where(m => m.Value == ","))
        {
            parts.Add(body[start..comma.Index].Trim());
            start = comma.Index + 1;
        }
        parts.Add(body[start..].Trim());
        return parts.ToArray();
    }

    public static bool Has(string sql, string word) => Words(sql).Any(m => m.Value.Equals(word, StringComparison.OrdinalIgnoreCase));
    public static string? ForeignName(string clause)
    {
        var words = Words(clause).ToArray();
        int i = Array.FindIndex(words, m => m.Value.Equals("CONSTRAINT", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 2 >= words.Length || words[i + 2].Value.ToUpperInvariant() is not ("FOREIGN" or "REFERENCES")) return null;
        string name = words[i + 1].Value;
        if (name[0] == '[') return name[1..^1];
        return name[0] is '"' or '`' or '\'' ? name[1..^1].Replace(new string(name[0], 2), name[0].ToString()) : name;
    }

    public static bool HasCheck(string sql) => Has(sql, "CHECK");
    public static string Collation(string sql) => Words(sql).SkipWhile(m => !m.Value.Equals("COLLATE", StringComparison.OrdinalIgnoreCase))
        .Skip(1).FirstOrDefault()?.Value.Trim('"', '[', ']', '`') ?? "";
    public static string Where(string? sql) => sql != null && Words(sql).FirstOrDefault(m => m.Value.Equals("WHERE", StringComparison.OrdinalIgnoreCase)) is { } w
        ? sql[(w.Index + w.Length)..].Trim() : "";

    public static string InSchema(string sql, string schema, string kind)
    {
        var name = Words(sql).SkipWhile(m => !m.Value.Equals(kind, StringComparison.OrdinalIgnoreCase)).Skip(1).First();
        return sql.Insert(name.Index, schema + ".");
    }
}

internal sealed partial class TableDdl
{
    private List<string> Rebuild(TableStructure b, TableStructure a)
    {
        string source = b.Source ?? CreateTable(b);
        var parts = SqliteDefinition.Parts(source);
        var raw = b.Columns.Select((c, i) => (c.Name, Sql: parts.ElementAtOrDefault(i))).ToDictionary(x => x.Name, x => x.Sql);
        bool pk = !b.Columns.Where(c => c.PrimaryKey).Select(c => c.Name).SequenceEqual(a.Columns.Where(c => c.PrimaryKey).Select(c => c.OriginalName))
            || a.Columns.Any(c => c.OriginalName != null && b.Columns.First(o => o.Name == c.OriginalName).AutoIncrement != c.AutoIncrement);
        bool fk = !b.ForeignKeys.SequenceEqual(a.ForeignKeys);
        bool Has(string text, string word) => SqliteDefinition.Has(text, word);
        var fields = new List<string>();
        var copy = new List<string>();
        var rename = new List<string>();
        var newPk = new List<string>();
        foreach (var c in a.Columns)
        {
            if (c.OriginalName == null)
            {
                fields.Add(Definition(c));
                if (c.PrimaryKey) newPk.Add(c.Name);
                continue;
            }
            string name = c.OriginalName;
            var old = b.Columns.First(o => o.Name == name);
            if (!old.Generated) copy.Add(name);
            if (name != c.Name) rename.Add($"ALTER TABLE {Target} RENAME COLUMN {Q(name)} TO {Q(c.Name)}");
            if (c.PrimaryKey) newPk.Add(name);
            string part = raw[name] ?? throw Invalid();
            var sameName = c with { Name = name };
            if (sameName == old && !(pk && old.PrimaryKey) && !(fk && Has(part, "REFERENCES")))
            {
                fields.Add(part);
                continue;
            }
            if (Has(part, "CONFLICT") || Has(part, "CONSTRAINT") || Has(part, "GENERATED") || Has(part, "AS")) throw Invalid();
            bool untyped = sameName.Type == "ANY" && old.Type == "ANY" &&
                !SqliteDefinition.Words(part).Skip(1).Any(m => m.Value.Equals("ANY", StringComparison.OrdinalIgnoreCase));
            string definition = Definition(untyped ? sameName with { Type = "" } : sameName);
            if (Has(part, "UNIQUE")) definition += " UNIQUE";
            if (!pk && Has(part, "PRIMARY") && !c.AutoIncrement)
            {
                if (Has(part, "DESC")) throw Invalid();
                definition += " PRIMARY KEY";
            }
            var tail = SqliteDefinition.Words(part).FirstOrDefault(m => m.Value.ToUpperInvariant() is "CHECK" or "REFERENCES");
            if (tail != null)
            {
                if (fk && Has(part, "REFERENCES"))
                {
                    if (Has(part, "CHECK")) throw Invalid();
                }
                else
                {
                    string suffix = part[tail.Index..];
                    if (Has(suffix, "DEFAULT") || Has(suffix, "PRIMARY") || Has(suffix, "UNIQUE") || Has(suffix, "COLLATE") ||
                        Regex.IsMatch(suffix, @"\bNOT\s+NULL\b", RegexOptions.IgnoreCase)) throw Invalid();
                    definition += " " + suffix;
                }
            }
            fields.Add(definition);
        }
        if (copy.Count == 0) throw Invalid();
        bool inline = a.Columns.Any(c => c.AutoIncrement);
        if (inline && newPk.Count != 1) throw Invalid();
        foreach (var part in parts.Skip(b.Columns.Count))
        {
            if (pk && Has(part, "PRIMARY") || fk && Has(part, "FOREIGN")) continue;
            fields.Add(part);
        }
        if (pk && newPk.Count > 0 && !inline) fields.Add("PRIMARY KEY " + Names(newPk));
        if (fk)
        {
            // The copy uses the old names. SQLite updates references on the subsequent native rename.
            string OldName(string name) => a.Columns.FirstOrDefault(c => c.Name == name)?.OriginalName ?? name;
            foreach (var key in a.ForeignKeys)
            {
                bool edited = !b.ForeignKeys.Contains(key);
                fields.Add(Foreign(edited ? key with
                {
                    Columns = key.Columns.Select(OldName).ToArray(),
                    TargetColumns = key.Target == table ? key.TargetColumns?.Select(OldName).ToArray() : key.TargetColumns
                } : key));
            }
        }

        string schema = Q(table.Schema);
        string temporaryName = "rowpeek_" + Guid.NewGuid().ToString("N");
        string temp = schema + "." + Q(temporaryName);

        if (Has(source, "VIRTUAL")) throw Invalid();
        string options = source[(source.LastIndexOf(')') + 1)..];
        bool sequence = parts.Any(part => Has(part, "AUTOINCREMENT")) && fields.Any(part => Has(part, "AUTOINCREMENT"));
        var sql = new List<string>
        {
            Off, "BEGIN", $"CREATE TABLE {temp} (\n  {string.Join(",\n  ",fields)}\n){options}",
            $"INSERT INTO {temp} {Names(copy)} SELECT {string.Join(", ",copy.Select(Q))} FROM {Target}"
        };
        if (sequence)
        {
            string tmpName = Literal(temporaryName);
            sql.Add($"UPDATE {schema}.sqlite_sequence SET seq=max(seq,coalesce((SELECT seq FROM {schema}.sqlite_sequence WHERE name={Literal(table.Table)}),0)) WHERE name={tmpName}");
        }
        sql.Add($"DROP TABLE {Target}");
        // Views and triggers that name the dropped table would fail the schema check of a modern RENAME TO.
        sql.Add(Legacy);
        sql.Add($"ALTER TABLE {temp} RENAME TO {Q(table.Table)}");
        sql.Add(Modern);
        foreach (var k in a.Indexes.Intersect(b.Indexes))
            if (k.Sql != null) sql.Add(SqliteDefinition.InSchema(k.Sql, schema, "INDEX"));
        sql.AddRange(b.Triggers.Select(t => SqliteDefinition.InSchema(t, schema, "TRIGGER")));
        sql.AddRange(rename);
        sql.AddRange(a.Indexes.Except(b.Indexes).Select(k => Index(k, false, a)));
        // Only this table and the tables that reference it can break: a violation elsewhere in the file is not this edit's.
        string self = Literal(table.Table), file = Literal(table.Schema);
        sql.Add($"""
            SELECT 1 FROM pragma_foreign_key_check({self}, {file})
            UNION ALL
            SELECT 1 FROM {schema}.sqlite_schema m JOIN pragma_foreign_key_check(m.name, {file}) c
            WHERE m.type = 'table' AND c.parent = {self} COLLATE NOCASE
              AND EXISTS (SELECT 1 FROM pragma_foreign_key_list(m.name, {file}) f WHERE f."table" = {self} COLLATE NOCASE)
            LIMIT 1
            """);
        sql.Add("COMMIT");
        sql.Add(On);
        return sql;
    }
}
