namespace RowPeek;

internal static partial class SchemaDiff
{
    // A SQLite rebuild replaces the entire definition. Carry excluded clauses over from the target.
    private static string SqliteCreate(Profile p, TableName t, TableStructure source, TableStructure? target, CompareOptions options)
    {
        var sql = source.Source!;
        if (!options.ForeignKeys || !options.Checks || options.IgnoreCollations || options.IgnoreOrder)
        {
            var before = target == null ? [] : SqliteDefinition.Parts(target.Source!);
            var after = SqliteDefinition.Parts(sql);
            var bounds = SqliteDefinition.Words(sql).Where(w => w.Value is "(" or ")").Take(2).ToArray();
            if (bounds.Length != 2 || after.Length < source.Columns.Count) throw new FormatException(Lang.T("Invalid table definition."));
            var fields = new List<string>();
            var old = target?.Columns.Select((c, i) => (c.Name, i)).ToDictionary(x => x.Name, x => before[x.i]) ?? [];
            foreach (var c in source.Columns)
            {
                var part = after.First(s => Identifier(s) == c.Name);
                var prior = old.GetValueOrDefault(c.Name, "");
                foreach (var kind in new[] { "CHECK", "REFERENCES", "COLLATE" })
                {
                    if (!Excluded(kind)) continue;
                    foreach (var clause in Clauses(part, kind).Reverse())
                        part = part.Remove(clause.Start, clause.Length);
                    foreach (var clause in Clauses(prior, kind))
                        part += " " + prior.Substring(clause.Start, clause.Length);
                }
                fields.Add(part.Trim());
            }
            bool Keep(string part) => !(!options.ForeignKeys && SqliteDefinition.Has(part, "REFERENCES") ||
                !options.Checks && SqliteDefinition.HasCheck(part));
            fields.AddRange(after.Skip(source.Columns.Count).Where(Keep));
            fields.AddRange(before.Skip(old.Count).Where(s => !Keep(s)));
            sql = sql[..(bounds[0].Index + 1)] + string.Join(",\n", fields) + sql[bounds[1].Index..];
        }
        return SqliteDefinition.InSchema(sql, p.Quote(t.Schema), "TABLE");

        bool Excluded(string kind) => kind switch
        {
            "CHECK" => !options.Checks,
            "REFERENCES" => !options.ForeignKeys,
            _ => options.IgnoreCollations
        };
    }

    private static string Identifier(string part)
    {
        string token = SqliteDefinition.Words(part).First().Value;
        return token[0] is '"' or '\'' or '`' or '[' ? token[1..^1].Replace(new string(token[0], 2), token[0].ToString()) : token;
    }

    private static IEnumerable<(int Start, int Length)> Clauses(string field, string kind)
    {
        var words = SqliteDefinition.Words(field).ToArray();
        for (int i = 1; i < words.Length; i++)
        {
            if (!words[i].Value.Equals(kind, StringComparison.OrdinalIgnoreCase)) continue;
            int start = words[i >= 2 && words[i - 2].Value.Equals("CONSTRAINT", StringComparison.OrdinalIgnoreCase) ? i - 2 : i].Index;
            int end = i + 2;
            if (kind == "CHECK") end++;
            if (kind == "REFERENCES")
                while (end < words.Length)
                {
                    string word = words[end].Value.ToUpperInvariant();
                    string prior = words[end - 1].Value.ToUpperInvariant();
                    if (word is "CHECK" or "CONSTRAINT" or "COLLATE" or "PRIMARY" or "UNIQUE" or "GENERATED" ||
                        word is "DEFAULT" or "NULL" && prior != "SET" ||
                        word == "NOT" && words.ElementAtOrDefault(end + 1)?.Value.ToUpperInvariant() == "NULL") break;
                    end++;
                }
            yield return (start, (end < words.Length ? words[end].Index : field.Length) - start);
        }
    }
}
