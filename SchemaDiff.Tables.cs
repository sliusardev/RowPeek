namespace RowPeek;

internal static partial class SchemaDiff
{
    private static ObjectDiff Table(Profile p, string source, TableName t, TableStructure? a, TableStructure? b, CompareOptions options)
    {
        bool lite = p.Engine == Engine.SQLite, mysql = p.Engine == Engine.MySQL;
        string name = SchemaOps.Name(p, t);
        string Q(string s) => p.Quote(s);
        var ddl = new TableDdl(p, t);
        var old = b?.Columns.ToDictionary(c => c.Name) ?? [];
        var positions = old.Keys.Select((key, i) => (key, i)).ToDictionary(pair => pair.key, pair => pair.i);
        var keepIndexes = b?.Indexes.Where(k => k.Sql != null).ToList() ?? [];
        ColumnInfo Column(ColumnInfo c)
        {
            old.TryGetValue(c.Name, out var before);
            return c with
            {
                OriginalName = before?.Name,
                ForeignKey = false,
                Comment = options.IgnoreComments ? before?.Comment : c.Comment,
                Collation = options.IgnoreCollations ? before?.Collation ?? "" : c.Collation,
                Default = !mysql && !lite && c.AutoIncrement ? null : c.Default,
                Expression = c.Expression && !(!mysql && !lite && c.AutoIncrement)
            };
        }
        TableStructure Prepare(TableStructure s, string schema)
        {
            var cols = s.Columns.Select(Column);
            if (options.IgnoreOrder) cols = cols.OrderBy(c => positions.GetValueOrDefault(c.Name, int.MaxValue));
            return s with
            {
                Columns = cols.ToList(),
                ForeignKeys = !options.ForeignKeys ? [] : s.ForeignKeys.Select(k => k.Target is { } r && r.Schema == schema
                    ? k with { Target = new(t.Schema, r.Table) } : k).ToList(),
                Indexes = !options.Indexes ? [] : s.Indexes.Where(k => lite ? k.Sql != null :
                    !s.Keys.Any(key => key.Name == k.Name && (!mysql || key.Kind == KeyKind.Primary))).ToList()
            };
        }
        if (a != null) a = Prepare(a, source);
        if (b != null) b = Prepare(b, t.Schema);
        string Index(KeyInfo k, TableStructure s) => lite ? SqliteDefinition.InSchema(k.Sql!, Q(t.Schema), "INDEX") : ddl.Index(k, false, s);
        Dictionary<string, string> Constraints(TableStructure? s)
        {
            var result = new Dictionary<string, string>();
            if (s == null || lite) return result;
            if (options.Checks)
                for (int i = 0; i < s.Checks.Length; i++)
                    result[s.CheckNames[i]] = mysql ? $"CHECK ({s.Checks[i]})" : s.Checks[i];
            if (!mysql)
                foreach (var key in s.Keys.Where(k => k.Kind == KeyKind.Unique))
                    result[key.Name] = "UNIQUE (" + string.Join(", ", key.Columns.Select(Q)) + ")";
            return result;
        }
        var checks = Constraints(a);
        var previous = Constraints(b);
        string? Display(TableStructure? s, Dictionary<string, string> constraints, TableName display)
        {
            if (s == null) return null;
            var model = s with
            {
                Indexes = [],
                ForeignKeys = s.ForeignKeys.Select(k => k.Target is { } r && r.Schema == t.Schema
                ? k with { Target = new(display.Schema, r.Table) } : k).ToList()
            };
            var sql = lite ? new List<string> { s.Source! } : TableDdl.Create(p, display, model).ToList();
            sql.AddRange(constraints.Select(k => $"ALTER TABLE {SchemaOps.Name(p, display)} ADD CONSTRAINT {Q(k.Key)} {k.Value}"));
            var renderer = new TableDdl(p, display);
            sql.AddRange(s.Indexes.Select(k => lite ? k.Sql! : renderer.Index(k, false, s)));
            return string.Join(";\n", sql) + ";";
        }
        var row = new ObjectDiff("tables", t.Table, Display(a, checks, new(source, t.Table)), Display(b, previous, t));
        string Foreign(KeyInfo k) => ddl.Foreign(options.ByDefinition ? k with { Name = "_" } : k);
        var remove = b?.ForeignKeys.Where(k => a == null || !a.ForeignKeys.Any(f => Foreign(f) == Foreign(k))).ToList() ?? [];
        var add = a?.ForeignKeys.Where(k => b == null || !b.ForeignKeys.Any(f => Foreign(f) == Foreign(k))).ToList() ?? [];
        if (!lite)
        {
            foreach (var k in remove)
                row.Add(MigrationStep.DropForeign, $"ALTER TABLE {name} DROP {(mysql ? "FOREIGN KEY" : "CONSTRAINT")} {Q(k.Name)}");
            foreach (var k in add) row.Add(MigrationStep.Foreign, $"ALTER TABLE {name} ADD {ddl.Foreign(k)}");
        }
        if (a == null)
        {
            row.Add(MigrationStep.DropTable, "DROP TABLE " + name, true);
            return row;
        }
        bool danger = b != null && b.Columns.Any(c => !a.Columns.Any(n => n.Name == c.Name && n.Type == c.Type));
        bool rebuild = false;
        if (lite)
        {
            string[] Unique(TableStructure s) => s.Keys.Where(k => k.Kind == KeyKind.Unique)
                .Select(k => string.Join(",", k.Columns.Select(Q))).Order().ToArray();
            rebuild = b != null && (remove.Count + add.Count > 0 || !a.Columns.SequenceEqual(b.Columns) ||
                !Unique(a).SequenceEqual(Unique(b)) || options.Checks && !a.Checks.Order().SequenceEqual(b.Checks.Order()));
            if (b == null) row.Add(MigrationStep.Table, SqliteCreate(p, t, a, null, options));
            else if (rebuild) Rebuild(row, p, t, a, b, danger, SqliteCreate(p, t, a, b, options));
        }
        else
        {
            bool Matches(KeyValuePair<string, string> item, Dictionary<string, string> other) =>
                options.ByDefinition ? other.ContainsValue(item.Value) : other.GetValueOrDefault(item.Key) == item.Value;
            foreach (var k in previous.Where(k => !Matches(k, checks)))
                row.Add(MigrationStep.DropIndex, $"ALTER TABLE {name} DROP {(mysql ? "CHECK" : "CONSTRAINT")} {Q(k.Key)}");
            var model = a with { Indexes = [], ForeignKeys = [] };
            var statements = b == null ? TableDdl.Create(p, t, model) :
                TableDdl.Alter(p, t, b with { Indexes = [], ForeignKeys = [] }, model);
            foreach (var sql in statements) row.Add(MigrationStep.Table, sql, danger && sql.StartsWith("ALTER TABLE"));
            foreach (var k in checks.Where(k => !Matches(k, previous)))
                row.Add(MigrationStep.Index, $"ALTER TABLE {name} ADD CONSTRAINT {Q(k.Key)} {k.Value}");
            if (!mysql)
            {
                var pk = a.Keys.FirstOrDefault(k => k.Kind == KeyKind.Primary);
                var prior = b?.Keys.FirstOrDefault(k => k.Kind == KeyKind.Primary);
                string generated = PostgresGeneratedName(t.Table, "pkey");
                string from = prior != null && pk != null && prior.Columns.SequenceEqual(pk.Columns) ? prior.Name : generated;
                if (!options.ByDefinition && pk != null && pk.Name != from)
                    row.Add(MigrationStep.Table, $"ALTER TABLE {name} RENAME CONSTRAINT {Q(from)} TO {Q(pk.Name)}");
                if (!options.IgnoreOrder && b != null && !a.Columns.Select(c => c.Name).SequenceEqual(
                    b.Columns.Where(c => a.Columns.Any(n => n.Name == c.Name)).Select(c => c.Name).Concat(a.Columns.Where(c => c.OriginalName == null).Select(c => c.Name))))
                    row.Add(MigrationStep.Table, "-- PostgreSQL: manual table rebuild required to reorder columns");
            }
        }
        var indexes = a.Indexes.Select(k => Index(k, a)).ToList();
        if (rebuild && !options.Indexes) indexes.AddRange(keepIndexes.Select(k => Index(k, a)));
        if (!rebuild && b != null)
            foreach (var k in b.Indexes)
                if (!indexes.Remove(Index(k, b)))
                    row.Add(MigrationStep.DropIndex, mysql ? $"ALTER TABLE {name} DROP INDEX {Q(k.Name)}" : $"DROP INDEX {Q(t.Schema)}.{Q(k.Name)}");
        foreach (var sql in indexes) row.Add(MigrationStep.Index, sql);
        return row;
    }

    /// The name PostgreSQL gives an unnamed constraint: the table name cut so that "_label" still fits in 63 bytes.
    internal static string PostgresGeneratedName(string table, string label)
    {
        int room = 63 - label.Length - 1;
        var text = new System.Text.StringBuilder();
        int bytes = 0;
        foreach (var rune in table.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > room) break;
            bytes += rune.Utf8SequenceLength;
            text.Append(rune.ToString());
        }
        return text + "_" + label;
    }

    private static void Rebuild(ObjectDiff row, Profile p, TableName t, TableStructure a, TableStructure b, bool danger, string create)
    {
        string name = SchemaOps.Name(p, t);
        string temp = SchemaOps.Name(p, new(t.Schema, "__rowpeek_" + Guid.NewGuid().ToString("N")));
        string cols = string.Join(", ", a.Columns.Where(c => c.OriginalName != null && !c.Generated).Select(c => p.Quote(c.Name)));
        if (cols == "") throw new FormatException(Lang.T("Invalid table definition."));
        // Create under the final name so existing views remain valid without a rename.
        row.Add(MigrationStep.Table, $"CREATE TABLE {temp} AS SELECT {cols} FROM {name}");
        row.Add(MigrationStep.Table, $"DROP TABLE {name}", danger);
        row.Add(MigrationStep.Table, create);
        row.Add(MigrationStep.Table, $"INSERT INTO {name} ({cols}) SELECT {cols} FROM {temp}");
        row.Add(MigrationStep.Table, $"DROP TABLE {temp}");
        foreach (var trigger in b.Triggers)
        {
            var token = SqliteDefinition.Words(trigger).SkipWhile(m => !m.Value.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase)).Skip(1).First().Value;
            string triggerName = token[0] is '"' or '\'' or '`' or '[' ? token[1..^1].Replace(new string(token[0], 2), token[0].ToString()) : token;
            row.RestoreTriggers[SchemaObjects.DropSql(p, new("triggers", t.Schema, triggerName))] =
                SqliteDefinition.InSchema(trigger, p.Quote(t.Schema), "TRIGGER");
        }
    }
}
