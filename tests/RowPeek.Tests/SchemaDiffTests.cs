using System.Data.Common;
using Microsoft.Data.Sqlite;
using Xunit;

namespace RowPeek.Tests;

public class SchemaDiffTests
{
    internal static readonly Profile P = new(Guid.NewGuid(), "test", Engine.PostgreSQL, "", 0, "", "", false);
    internal static List<ObjectDiff> Sample(CompareOptions? options = null)
    {
        var a = new SchemaSnapshot(P, "dev");
        var b = new SchemaSnapshot(P, "prod");
        ColumnInfo id = new("id", "integer", false, null, true, false, null);
        ColumnInfo name = new("name", "text", true, null, false, false, "Customer");
        a.Tables["customers"] = new([id, name], [], [], []);
        b.Tables["customers"] = new([name with { Comment = null }, id], [], [], []);
        a.Tables["orders"] = new([id], [], [new("customer_fk", KeyKind.Foreign, ["id"], new("dev", "customers"), ["id"])],
            [new("orders_idx", KeyKind.Index, ["id"])]);
        b.Tables["archive"] = new([id], [], [], []);
        a.Objects[new("views", "dev", "active")] = "CREATE VIEW dev.active AS SELECT 'dev.x'";
        return SchemaDiff.Compare(a, b, options ?? new());
    }

    [Fact]
    public void Postgres_generated_names_are_cut_to_63_bytes_on_a_letter_boundary()
    {
        Assert.Equal("orders_pkey", SchemaDiff.PostgresGeneratedName("orders", "pkey"));
        Assert.Equal(new string('a', 58) + "_pkey", SchemaDiff.PostgresGeneratedName(new string('a', 70), "pkey"));
        string cut = SchemaDiff.PostgresGeneratedName(new string('a', 57) + "ключ", "pkey");
        Assert.Equal(new string('a', 57) + "_pkey", cut);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(cut) <= 63);
    }

    [Fact]
    public void Options_order_and_warnings()
    {
        var rows = Sample();
        Assert.Equal(4, rows.Count(x => !x.Identical));
        Assert.True(Sample(new(IgnoreComments: true)).Single(x => x.Name == "customers").Identical);
        Assert.False(Sample(new(IgnoreComments: true, IgnoreOrder: false)).Single(x => x.Name == "customers").Identical);
        var sql = SchemaDiff.Script(rows, P);
        Assert.Contains("-- WARNING: drops data\nDROP TABLE", sql);
        Assert.Contains("'dev.x'", sql);
        Assert.True(sql.IndexOf("CREATE INDEX") < sql.IndexOf("FOREIGN KEY"));
        Assert.True(sql.IndexOf("FOREIGN KEY") < sql.IndexOf("CREATE VIEW"));
        Assert.DoesNotContain("FOREIGN KEY", SchemaDiff.Script(Sample(new(ForeignKeys: false)), P));
    }

    [Fact]
    public void Unsupported_generated_column_does_not_hide_other_tables()
    {
        var a = new SchemaSnapshot(P, "a");
        a.Tables["generated"] = new([new("g", "int", true, "1", false, false, null, Generated: true)], [], [], []);
        a.Tables["normal"] = new([new("n", "int", true, null, false, false, null)], [], [], []);
        var script = SchemaDiff.Script(SchemaDiff.Compare(a, new(P, "b"), new()), P);
        Assert.Contains("manual", script);
        Assert.Contains("CREATE TABLE \"b\".\"normal\"", script);
    }

    [Fact]
    public void Constraint_matching_and_collation_are_optional()
    {
        var a = new SchemaSnapshot(P, "dev");
        var b = new SchemaSnapshot(P, "prod");
        ColumnInfo col = new("name", "text", true, null, false, false, null);
        KeyInfo fk = new("f1", KeyKind.Foreign, ["name"], new("dev", "base"), ["name"]);
        a.Tables["t"] = new([col with { Collation = "C" }], [], [fk], []) { Checks = ["CHECK (name <> '')"], CheckNames = ["ck1"] };
        b.Tables["t"] = new([col], [], [fk with { Name = "f2", Target = new("prod", "base") }], []) { Checks = ["CHECK (name <> '')"], CheckNames = ["ck2"] };
        var sql = SchemaDiff.Script(SchemaDiff.Compare(a, b, new()), P);
        Assert.Contains("DROP CONSTRAINT \"f2\"", sql);
        Assert.Contains("DROP CONSTRAINT \"ck2\"", sql);
        Assert.Contains("COLLATE", sql);
        Assert.True(SchemaDiff.Compare(a, b, new(ByDefinition: true, IgnoreCollations: true)).Single().Identical);
        Assert.Throws<InvalidOperationException>(() => SchemaDiff.Compare(a, new(P with { Engine = Engine.MySQL }, "b"), new()));
    }

    [Fact]
    public void MySql_view_ignores_account_and_algorithm()
    {
        var p = P with { Engine = Engine.MySQL };
        var a = new SchemaSnapshot(p, "dev");
        var b = new SchemaSnapshot(p, "prod");
        a.Objects[new("views", "dev", "v")] = "CREATE ALGORITHM=MERGE DEFINER=`a`@`%` VIEW `v` AS select * from `dev`.`t`";
        b.Objects[new("views", "prod", "v")] = "CREATE DEFINER=`b`@`localhost` VIEW `v` AS SELECT * FROM `prod`.`t`";
        Assert.True(SchemaDiff.Compare(a, b, new()).Single().Identical);
        Assert.Empty(SchemaDiff.Compare(a, b, new(Views: false)));
    }

    [Fact]
    public void MariaDb_view_in_the_current_database_matches_a_qualified_one()
    {
        var p = P with { Engine = Engine.MySQL };
        var a = new SchemaSnapshot(p, "dev");
        var b = new SchemaSnapshot(p, "prod");
        // MariaDB drops the qualifier for the connection's current database only.
        a.Objects[new("views", "dev", "v")] = "CREATE VIEW `v` AS select `t`.`x` AS `x` from `t`";
        b.Objects[new("views", "prod", "v")] = "CREATE VIEW `prod`.`v` AS select `prod`.`t`.`x` AS `x` from `prod`.`t`";
        Assert.True(SchemaDiff.Compare(a, b, new()).Single().Identical);
        b.Objects[new("views", "prod", "v")] = "CREATE VIEW `prod`.`v` AS select `dev`.`t`.`x` AS `x` from `dev`.`t`";
        var script = SchemaDiff.Script(SchemaDiff.Compare(a, b, new()), p);
        // The unqualified source body must resolve in the target, whatever database the script is run from.
        Assert.StartsWith("USE `prod`;", script);
    }

    [Fact]
    public async Task SQLite_rebuild_preserves_excluded_objects()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            ATTACH ':memory:' AS dest;
            CREATE TABLE main.t (id int CHECK(id > 0), value text REFERENCES t(id));
            CREATE TABLE dest.t (id int CHECK(id < 100));
            CREATE INDEX dest.ix ON t(id);
            CREATE TRIGGER dest.tr AFTER INSERT ON t BEGIN SELECT 1; END;
            CREATE VIEW dest.v AS SELECT id FROM t;
            """;
        cmd.ExecuteNonQuery();
        var p = P with { Engine = Engine.SQLite };
        var options = new CompareOptions(Indexes: false, Triggers: false, Views: false, Checks: false, ForeignKeys: false);
        Task<SchemaSnapshot> Read(string s) => SchemaSnapshot.Read(db, p, s, options, default);
        cmd.CommandText = SchemaDiff.Script(SchemaDiff.Compare(await Read("main"), await Read("dest"), options), p);
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT count(*) FROM dest.sqlite_schema WHERE name IN ('ix','tr','v')";
        Assert.Equal(3L, cmd.ExecuteScalar());
        var after = (await Read("dest")).Tables["t"];
        Assert.Empty(after.ForeignKeys);
        Assert.Contains("id < 100", Assert.Single(after.Checks));
    }

    [Fact]
    public async Task SQLite_round_trip()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "ATTACH ':memory:' AS dest";
        cmd.ExecuteNonQuery();
        await RoundTrip(db, P with { Engine = Engine.SQLite }, "main", "dest");
    }

    internal static async Task RoundTrip(DbConnection db, Profile p, string a, string b)
    {
        void Exec(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        Exec($"CREATE TABLE {a}.parent (id int PRIMARY KEY, label varchar(30), CONSTRAINT positive CHECK (id > 0))");
        Exec($"CREATE TABLE {b}.parent (id int PRIMARY KEY, old_col int)");
        Exec($"INSERT INTO {b}.parent VALUES (1,2)");
        string counter = p.Engine switch
        {
            Engine.PostgreSQL => "id serial PRIMARY KEY", Engine.MySQL => "id int AUTO_INCREMENT PRIMARY KEY",
            _ => "id INTEGER PRIMARY KEY AUTOINCREMENT"
        };
        Exec($"CREATE TABLE {a}.counter ({counter}, n bigint NOT NULL DEFAULT 0)");
        Exec($"CREATE TABLE {b}.counter (id int PRIMARY KEY, n int)");
        Exec($"INSERT INTO {b}.counter VALUES (1,5)");
        Exec($"CREATE TABLE {a}.fresh ({counter}, note varchar(10))");
        Exec($"CREATE TABLE {a}.child (id int, CONSTRAINT fk FOREIGN KEY (id) REFERENCES {(p.Engine == Engine.SQLite ? "" : a + ".")}parent(id))");
        string prefix = p.Engine == Engine.SQLite ? a + "." : "";
        Exec($"CREATE INDEX {prefix}ix_label ON {(p.Engine == Engine.SQLite ? "" : a + ".")}parent(label)");
        Exec($"CREATE VIEW {a}.labels AS SELECT label FROM {(p.Engine == Engine.SQLite ? "" : a + ".")}parent");
        if (p.Engine == Engine.PostgreSQL)
        {
            Exec($"CREATE SEQUENCE {a}.seq START WITH 42");
            Exec($"CREATE SEQUENCE {b}.seq");
            Exec($"CREATE FUNCTION {a}.f() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$");
            Exec($"CREATE TRIGGER tr BEFORE INSERT ON {a}.parent FOR EACH ROW EXECUTE FUNCTION {a}.f()");
            Exec($"CREATE PROCEDURE {a}.pr() LANGUAGE sql AS $$ SELECT 1 $$");
            Exec($"CREATE MATERIALIZED VIEW {a}.mv AS SELECT 1 AS id");
        }
        else if (p.Engine == Engine.MySQL)
        {
            Exec($"CREATE FUNCTION {a}.f(a int) RETURNS int DETERMINISTIC RETURN a");
            Exec($"CREATE PROCEDURE {a}.pr() SELECT 1");
            Exec($"CREATE TRIGGER {a}.tr BEFORE INSERT ON {a}.parent FOR EACH ROW SET NEW.id = 1");
        }
        else
        {
            Exec($"CREATE TRIGGER {a}.tr AFTER INSERT ON parent BEGIN SELECT 1; END");
            Exec($"CREATE TRIGGER {b}.tr AFTER INSERT ON parent BEGIN SELECT 2; END");
        }
        Task<SchemaSnapshot> Read(string schema) => SchemaSnapshot.Read(db, p, schema, new(), default);
        var source = await Read(a);
        var sql = SchemaDiff.Script(SchemaDiff.Compare(source, await Read(b), new()), p);
        Assert.Contains("WARNING", sql);
        Exec(sql);
        Assert.All(SchemaDiff.Compare(source, await Read(b), new()), d => Assert.True(d.Identical, d.Name + "\n" + d.Source + "\n" + d.Target + "\n" + sql));
        using var check = db.CreateCommand();
        check.CommandText = $"SELECT id FROM {b}.parent";
        Assert.Equal(1, Convert.ToInt32(check.ExecuteScalar()));
        check.CommandText = $"SELECT n FROM {b}.counter WHERE id = 1";
        Assert.Equal(5, Convert.ToInt32(check.ExecuteScalar()));
    }
}

public partial class EngineTests
{
    [EngineTheory, InlineData("mysql"), InlineData("postgresql")]
    public async Task Compare_round_trip(string engine)
    {
        using var s = new Server(engine);
        const string dest = "rowpeek_check_b";
        s.Exec($"CREATE SCHEMA {dest}");
        try { await SchemaDiffTests.RoundTrip(s.Db, s.Profile with { Database = "" }, Scratch, dest); }
        finally { s.Exec($"DROP SCHEMA {dest}" + (s.MySql ? "" : " CASCADE")); }
    }

    [EngineTheory, InlineData("postgresql")]
    public async Task Compare_reads_views_alike_whether_or_not_their_schema_is_on_the_search_path(string engine)
    {
        using var s = new Server(engine);
        const string dest = "rowpeek_check_b";
        s.Exec($"CREATE SCHEMA {dest}");
        try
        {
            foreach (string schema in new[] { Scratch, dest })
            {
                s.Exec($"CREATE TABLE {schema}.items(id int PRIMARY KEY)");
                s.Exec($"CREATE VIEW {schema}.listed AS SELECT id FROM {schema}.items");
            }
            s.Exec($"SET search_path TO {Scratch}, public");
            var p = s.Profile with { Database = "" };
            Task<SchemaSnapshot> Read(string schema) => SchemaSnapshot.Read(s.Db, p, schema, new(), default);
            var source = await Read(Scratch);
            Assert.All(SchemaDiff.Compare(source, await Read(dest), new()), d => Assert.True(d.Identical, d.Name + "\n" + d.Source + "\n" + d.Target));
            Assert.Equal($"{Scratch}, public", s.Scalar("SHOW search_path"));
            s.Exec($"DROP VIEW {dest}.listed");
            string script = SchemaDiff.Script(SchemaDiff.Compare(source, await Read(dest), new()), p);
            Assert.Contains($"{p.Quote(dest)}.items", script);
            s.Exec(script);
            Assert.Equal(dest, s.Scalar($"SELECT n.nspname FROM pg_depend d JOIN pg_rewrite r ON r.oid = d.objid JOIN pg_class c ON c.oid = d.refobjid " +
                $"JOIN pg_namespace n ON n.oid = c.relnamespace WHERE r.ev_class = '{dest}.listed'::regclass AND c.relname = 'items' LIMIT 1"));
        }
        finally { s.Exec("SET search_path TO DEFAULT"); s.Exec($"DROP SCHEMA {dest} CASCADE"); }
    }

    [EngineTheory, InlineData("postgresql")]
    public async Task Compare_renames_the_primary_key_of_a_long_table_name(string engine)
    {
        using var s = new Server(engine);
        const string dest = "rowpeek_check_b";
        // 63 bytes, the most PostgreSQL keeps; "_pkey" makes PostgreSQL cut the name, here inside a two-byte letter.
        string table = new string('t', 54) + "_ключ";
        s.Exec($"CREATE SCHEMA {dest}");
        try
        {
            s.Exec($"CREATE TABLE {Scratch}.\"{table}\"(id int CONSTRAINT custom_pk PRIMARY KEY)");
            s.Exec($"CREATE TABLE {dest}.\"{table}\"(id int PRIMARY KEY)");
            Assert.Equal(SchemaDiff.PostgresGeneratedName(table, "pkey"),
                s.Scalar($"SELECT conname FROM pg_constraint WHERE contype = 'p' AND connamespace = '{dest}'::regnamespace"));
            s.Exec($"DROP TABLE {dest}.\"{table}\"");
            var p = s.Profile with { Database = "" };
            Task<SchemaSnapshot> Read(string schema) => SchemaSnapshot.Read(s.Db, p, schema, new(), default);
            var source = await Read(Scratch);
            s.Exec(SchemaDiff.Script(SchemaDiff.Compare(source, await Read(dest), new()), p));
            Assert.All(SchemaDiff.Compare(source, await Read(dest), new()), d => Assert.True(d.Identical, d.Name));
        }
        finally { s.Exec($"DROP SCHEMA {dest} CASCADE"); }
    }
}
