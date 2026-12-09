using Xunit;

namespace RowPeek.Tests;

public class SqlFormatterTests
{
    private static string Ok(string sql, Engine engine)
    {
        var formatted = SqlFormatter.Format(sql, engine);
        Assert.NotNull(formatted);
        Assert.Equal(formatted, SqlFormatter.Format(formatted, engine)); // idempotent
        return formatted;
    }

    [Theory]
    [InlineData("SQLite", "select id,name from users where id=1", "SELECT id, name\nFROM users\nWHERE id = 1")]
    [InlineData("SQLite", "select u.id, u.first_name, u.last_name, u.email_address, o.total_amount, o.created_at from users u left join orders o on o.user_id=u.id and o.total>10 inner join items i on i.order_id=o.id where u.active=1 and (o.total>100 or o.status='x') and u.created_at between '2020-01-01' and '2021-01-01' order by o.created_at desc, u.id limit 10 offset 5",
        "SELECT\n    u.id,\n    u.first_name,\n    u.last_name,\n    u.email_address,\n    o.total_amount,\n    o.created_at\nFROM users u\n"
        + "    LEFT JOIN orders o ON o.user_id = u.id AND o.total > 10\n    INNER JOIN items i ON i.order_id = o.id\n"
        + "WHERE u.active = 1\n    AND (o.total > 100 OR o.status = 'x')\n    AND u.created_at BETWEEN '2020-01-01' AND '2021-01-01'\n"
        + "ORDER BY o.created_at DESC, u.id\nLIMIT 10\nOFFSET 5")]
    [InlineData("SQLite", "select * from t where id in (select id from other where x>1) and name like 'a;b'",
        "SELECT *\nFROM t\nWHERE id IN (\n    SELECT id\n    FROM other\n    WHERE x > 1\n)\n    AND name LIKE 'a;b'")]
    [InlineData("SQLite", "select a, case when a>1 then 'big' else 'small' end as size, case when x=1 then 'one' when x=2 then 'two' when x=3 then 'three' else 'many many many many many many many' end c from t",
        "SELECT\n    a,\n    CASE WHEN a > 1 THEN 'big' ELSE 'small' END AS size,\n    CASE\n        WHEN x = 1 THEN 'one'\n        WHEN x = 2 THEN 'two'\n        WHEN x = 3 THEN 'three'\n"
        + "        ELSE 'many many many many many many many'\n    END c\nFROM t")]
    [InlineData("SQLite", "insert into t(a,b) values (1,'x'),(2,'y');update t set a=1,b=-2 where id=3;delete from t where a=1",
        "INSERT INTO t (a, b)\nVALUES (1, 'x'), (2, 'y');\n\nUPDATE t\nSET a = 1, b = -2\nWHERE id = 3;\n\nDELETE FROM t\nWHERE a = 1")]
    [InlineData("PostgreSQL", "with recent as (select * from orders where created_at>now()-interval '1 day'), totals as (select user_id,sum(total) s from recent group by user_id) select u.name,t.s::numeric(10,2) from users u join totals t on t.user_id=u.id",
        "WITH recent AS (\n    SELECT *\n    FROM orders\n    WHERE created_at > now() - interval '1 day'\n),\ntotals AS (\n    SELECT user_id, sum(total) s\n    FROM recent\n    GROUP BY user_id\n)\n"
        + "SELECT u.name, t.s::numeric(10, 2)\nFROM users u\n    JOIN totals t ON t.user_id = u.id")]
    [InlineData("PostgreSQL", "insert into t(a,b) values (1,2) on conflict (a) do update set b=excluded.b returning id",
        "INSERT INTO t (a, b)\nVALUES (1, 2)\nON CONFLICT (a) DO UPDATE\nSET b = excluded.b\nRETURNING id")]
    [InlineData("MySQL", "insert into t(a,b) values (1,2) on duplicate key update b=values(b), c=c+1",
        "INSERT INTO t (a, b)\nVALUES (1, 2)\nON DUPLICATE KEY UPDATE b = values(b), c = c + 1")]
    [InlineData("SQLite", "select count(*), t.*, a*-1, x||'y' from (select 1 a) t union all select 2,3,4,5",
        "SELECT count(*), t.*, a * -1, x || 'y'\nFROM (\n    SELECT 1 a\n) t\nUNION ALL\nSELECT 2, 3, 4, 5")]
    [InlineData("SQLite", "select a, -- first\n b from t", "SELECT\n    a,\n    -- first\n    b\nFROM t")]
    [InlineData("SQLite", "select 1 -- done\n;", "SELECT 1 -- done\n;")]
    [InlineData("SQLite", "\n  select 1  \n", "\n  SELECT 1  \n")]
    public void Lays_out_golden_examples(string engine, string input, string expected) => Assert.Equal(expected, Ok(input, Enum.Parse<Engine>(engine)));

    [Fact]
    public void Dollar_bodies_and_routine_bodies_stay_as_they_are()
    {
        string pg = "select 1; create function f() returns int as $$ select 1;  select   2 $$ language sql; select 2";
        Assert.Equal("SELECT 1;\n\nCREATE function f() returns int AS $$ select 1;  select   2 $$ language sql;\n\nSELECT 2", Ok(pg, Engine.PostgreSQL));
        string my = "DELIMITER //\ncreate procedure p() begin  select 1; select   2; end//\nDELIMITER ;\nselect `select` from t";
        Assert.Equal("DELIMITER //\ncreate procedure p() begin  select 1; select   2; end//\nDELIMITER ;\nSELECT `select`\nFROM t", Ok(my, Engine.MySQL));
        string lite = "create trigger tr after insert on t begin update t set a=case when 1 then 2 end;  select 1; end; select 1";
        Assert.Equal("CREATE trigger tr after INSERT ON t begin update t set a=case when 1 then 2 end;  select 1; end;\n\nSELECT 1", Ok(lite, Engine.SQLite));
    }

    [Theory]
    [InlineData("SQLite", "select 'abc from t")]
    [InlineData("SQLite", "select 1 /* never closed")]
    [InlineData("SQLite", "select [open from t")]
    [InlineData("PostgreSQL", "select $$ open")]
    [InlineData("MySQL", "select `open from t")]
    [InlineData("SQLite", "select (1 from t")]
    public void Unreadable_text_is_not_formatted(string engine, string sql) => Assert.Null(SqlFormatter.Format(sql, Enum.Parse<Engine>(engine)));

    public static IEnumerable<object[]> Tricky() =>
    [
        ["SQLite", "select 'a;b', \"c--d\" from t where x='it''s' -- note; here\n and [select]=1 /* block ; */ or y>=-1"],
        ["PostgreSQL", "select E'a\\'b;', $tag$ x; -- y $tag$, \"Select\" , $1, a::int[], arr[1], '{1,2}'::int[], x->>'k' from t where a ? 'z' /* c */"],
        ["PostgreSQL", "do $$ begin perform 1; end $$; select $$;$$ as x"],
        ["MySQL", "select `select`, 'a\\'b', \"x\\\"y\", @v, @@global.x, _utf8'q', X'FF', 1e-3, .5, 0x1F from t # hash\n where a<=>b -- c\n order by 1"],
        ["MySQL", "/*!40101 SET NAMES utf8 */; /*+ hint */ select 1 from dual limit 1,2"],
        ["SQLite", "select a from t where b=:name and c=?1 and d=@e and f=$g"],
        ["SQLite", "select * from a natural join b cross join c, d where exists (select 1) and not x is null"]
    ];

    [Theory]
    [MemberData(nameof(Tricky))]
    public void Values_comments_and_names_are_kept_byte_for_byte(string name, string input)
    {
        var engine = Enum.Parse<Engine>(name);
        string formatted = Ok(input, engine);
        var before = SqlFormatter.Tokens(input, engine)!;
        var after = SqlFormatter.Tokens(formatted, engine)!;
        Assert.Equal(before.Count, after.Count);
        for (int i = 0; i < before.Count; i++)
        {
            string a = before[i].Text, b = after[i].Text;
            if (a == b) continue;
            // only a keyword outside quotes may change, and only its case
            Assert.True(before[i].Kind == SqlTokenKind.Word && string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
                && b == b.ToUpperInvariant() && SqlFormatter.IsKeyword(b), $"token {i}: {a} became {b}");
        }
    }

    [Fact]
    public void Long_conditions_and_short_ones_follow_the_width_rule()
    {
        Assert.Equal("SELECT *\nFROM t\nWHERE a = 1 AND b = 2", Ok("select * from t where a=1 and b=2", Engine.SQLite));
        string wide = Ok("select * from t where first_name = 'Alexander' and last_name = 'Hamilton' and city = 'New York' or age between 1 and 99", Engine.SQLite);
        Assert.Equal("SELECT *\nFROM t\nWHERE first_name = 'Alexander'\n    AND last_name = 'Hamilton'\n    AND city = 'New York'\n    OR age BETWEEN 1 AND 99", wide);
        Assert.Equal("SELECT a, b\nFROM t\nGROUP BY a, b\nHAVING count(*) > 1", Ok("select a,b from t group by a,b having count(*)>1", Engine.SQLite));
    }

    [Fact]
    public void Function_like_keywords_and_qualified_names_keep_their_case()
    {
        Assert.Equal("SELECT replace(a, 'x', 'y'), left(b, 2), t.key, t.index\nFROM t", Ok("select replace(a,'x','y'), left(b,2), t.key, t.index from t", Engine.PostgreSQL));
    }
}
