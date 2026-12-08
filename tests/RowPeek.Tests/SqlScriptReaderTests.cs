using System.IO.Compression;
using System.Text;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class SqlScriptReaderTests
{
    internal static async Task<List<SqlStatement>> Parse(string sql, Engine engine)
    {
        using var reader = new SqlScriptReader(new MemoryStream(Encoding.UTF8.GetBytes(sql)), engine);
        var result = new List<SqlStatement>();
        while (await reader.NextAsync(default) is { } s) result.Add(s);
        return result;
    }

    private static async Task<List<string>> Texts(string sql, Engine engine) => (await Parse(sql, engine)).Select(s => s.Text).ToList();

    [Fact]
    public async Task Splits_statements_and_records_their_first_line()
    {
        var list = await Parse("-- header\n\nSELECT 1;\n\n  INSERT INTO t\n  VALUES (2);;\n;\n", Engine.MySQL);
        Assert.Equal(["SELECT 1", "INSERT INTO t\n  VALUES (2)"], list.Select(s => s.Text));
        Assert.Equal([3L, 5L], list.Select(s => s.Line));
    }

    [Fact]
    public async Task SQLite_backticks_quote_delimiters()
    {
        Assert.Equal(["SELECT `a``b;c`", "SELECT 2"], await Texts("SELECT `a``b;c`; SELECT 2;", Engine.SQLite));
    }

    [Fact]
    public async Task Last_statement_without_delimiter_is_returned()
    {
        Assert.Equal(["SELECT 1", "SELECT 2"], await Texts("SELECT 1; SELECT 2", Engine.PostgreSQL));
    }

    [Fact]
    public async Task MySql_strings_use_backslash_escapes()
    {
        Assert.Equal(["INSERT INTO t VALUES ('it\\'s; ok', \"a\\\"b;\", 'x''y;')", "SELECT `a;b`, `c``;d`"],
            await Texts("INSERT INTO t VALUES ('it\\'s; ok', \"a\\\"b;\", 'x''y;'); SELECT `a;b`, `c``;d`;", Engine.MySQL));
    }

    [Fact]
    public async Task PostgreSql_backslash_is_literal_except_in_E_strings()
    {
        Assert.Equal(["SELECT 'C:\\'", "SELECT E'a\\'b;'", "SELECT \"we;ird\"\"name\""],
            await Texts("SELECT 'C:\\'; SELECT E'a\\'b;'; SELECT \"we;ird\"\"name\";", Engine.PostgreSQL));
    }

    [Fact]
    public async Task Comments_are_dropped_per_engine()
    {
        Assert.Equal(["SELECT 1", "SELECT 1--1", "SELECT  2"],
            await Texts("SELECT 1; -- c;\n# c;\nSELECT 1--1; SELECT /* ; */ 2;", Engine.MySQL));
        Assert.Equal(["SELECT 5 # 3", "SELECT  4"],
            await Texts("SELECT 5 # 3; SELECT /* a /* nested ; */ b; */ 4;", Engine.PostgreSQL));
    }

    [Fact]
    public async Task MySql_executable_comments_are_kept_as_code()
    {
        Assert.Equal(["/*!40101 SET NAMES utf8mb4 */", "/*M!100616 SET NOTE_VERBOSITY=1 */", "SELECT /*+ NO_INDEX(t) */ 1"],
            await Texts("/*!40101 SET NAMES utf8mb4 */;\n/*M!100616 SET NOTE_VERBOSITY=1 */;\nSELECT /*+ NO_INDEX(t) */ 1;", Engine.MySQL));
    }

    [Fact]
    public async Task Delimiter_command_changes_the_delimiter()
    {
        string sql = "DELIMITER ;;\nCREATE TRIGGER tr BEFORE INSERT ON t FOR EACH ROW BEGIN SET NEW.a = 1; SET NEW.b = 2; END ;;\nDELIMITER ;\nSELECT 1;\n";
        var list = await Parse(sql, Engine.MySQL);
        Assert.Equal(2, list.Count);
        Assert.Equal("CREATE TRIGGER tr BEFORE INSERT ON t FOR EACH ROW BEGIN SET NEW.a = 1; SET NEW.b = 2; END", list[0].Text);
        Assert.Equal(2, list[0].Line);
        Assert.Equal(("SELECT 1", 4L), (list[1].Text, list[1].Line));
    }

    [Fact]
    public async Task Dollar_quotes_hide_delimiters_but_parameters_do_not()
    {
        string fn = "CREATE FUNCTION f() RETURNS int AS $body$ BEGIN RETURN $$;$$::int; END; $body$ LANGUAGE plpgsql";
        Assert.Equal([fn, "SELECT $1", "SELECT a$b$c"], await Texts(fn + "; SELECT $1; SELECT a$b$c;", Engine.PostgreSQL));
    }

    [Fact]
    public async Task Copy_data_is_streamed_line_by_line()
    {
        string sql = "SET x = 1;\nCOPY public.t (a, b) FROM stdin;\n1\tone\n2\t\\N\n\\.\nSELECT 2;\n";
        using var reader = new SqlScriptReader(new MemoryStream(Encoding.UTF8.GetBytes(sql)), Engine.PostgreSQL);
        Assert.Equal("SET x = 1", (await reader.NextAsync(default))!.Text);
        var copy = (await reader.NextAsync(default))!;
        Assert.Equal((SqlStatementKind.Copy, "COPY public.t (a, b) FROM stdin", 2L), (copy.Kind, copy.Text, copy.Line));
        Assert.Equal("1\tone", await reader.NextCopyLineAsync(default));
        Assert.Equal("2\t\\N", await reader.NextCopyLineAsync(default));
        Assert.Null(await reader.NextCopyLineAsync(default));
        var next = (await reader.NextAsync(default))!;
        Assert.Equal(("SELECT 2", 6L), (next.Text, next.Line));
    }

    [Fact]
    public async Task Unread_copy_data_is_skipped()
    {
        var list = await Parse("COPY t FROM stdin;\n1;x\n2\n\\.\nSELECT 3;", Engine.PostgreSQL);
        Assert.Equal(["COPY t FROM stdin", "SELECT 3"], list.Select(s => s.Text));
    }

    [Fact]
    public async Task Psql_meta_commands_are_their_own_statements()
    {
        var list = await Parse("\\restrict abc\nSELECT 1;\n\\connect other\nSELECT 2;\n", Engine.PostgreSQL);
        Assert.Equal([SqlStatementKind.Meta, SqlStatementKind.Sql, SqlStatementKind.Meta, SqlStatementKind.Sql], list.Select(s => s.Kind));
        Assert.Equal(["\\restrict abc", "SELECT 1", "\\connect other", "SELECT 2"], list.Select(s => s.Text));
    }

    [Fact]
    public async Task Sqlite_trigger_bodies_and_bracket_names_stay_whole()
    {
        string trigger = "CREATE TRIGGER tr AFTER INSERT ON [my;table] BEGIN UPDATE t SET a = 1; DELETE FROM u; END";
        Assert.Equal([trigger, "SELECT [a;b]"], await Texts(trigger + ";\nSELECT [a;b];", Engine.SQLite));
    }

    [Fact]
    public async Task Sqlite_trigger_with_case_end_stays_whole()
    {
        string trigger = "CREATE TRIGGER tr AFTER INSERT ON t BEGIN UPDATE t SET a = CASE WHEN new.x THEN 1 ELSE 0 END; INSERT INTO u VALUES(1); END";
        Assert.Equal([trigger, "SELECT 'END;'"], await Texts(trigger + ";\nSELECT 'END;';", Engine.SQLite));
        string temp = "CREATE TEMP TRIGGER IF NOT EXISTS t2 BEFORE DELETE ON t BEGIN SELECT CASE WHEN old.a THEN RAISE(ABORT, 'no; END') END; END";
        Assert.Equal([temp, "SELECT 2"], await Texts(temp + ";\nSELECT 2;", Engine.SQLite));
    }

    [Fact]
    public async Task MariaDb_sandbox_line_is_its_own_meta_statement()
    {
        var list = await Parse("/*M!999999\\- enable the sandbox mode */ \n-- MariaDB dump 10.19\nCREATE TABLE t (a int);\n/*M!100616 SET NOTE_VERBOSITY=1 */;\n", Engine.MySQL);
        Assert.Equal([(SqlStatementKind.Meta, "/*M!999999\\- enable the sandbox mode */", 1L), (SqlStatementKind.Sql, "CREATE TABLE t (a int)", 3L),
            (SqlStatementKind.Sql, "/*M!100616 SET NOTE_VERBOSITY=1 */", 4L)], list.Select(s => (s.Kind, s.Text, s.Line)));
    }

    [Fact]
    public async Task Statement_text_has_no_surrounding_whitespace()
    {
        Assert.Equal(["SELECT 1", "SELECT  2", "SELECT 3"],
            await Texts("  \n\t /* c */ \n  SELECT 1 \t\n ;\n\n  SELECT /* x */ 2\n;   SELECT 3  \n", Engine.PostgreSQL));
    }

    [Fact]
    public async Task Byte_order_mark_is_skipped()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("SELECT 'ї';")).ToArray();
        using var reader = new SqlScriptReader(new MemoryStream(bytes), Engine.MySQL);
        Assert.Equal("SELECT 'ї'", (await reader.NextAsync(default))!.Text);
    }

    [Fact]
    public async Task Statements_larger_than_the_buffer_are_whole()
    {
        string big = new string('a', 3_000_000) + ";" + new string('b', 1000);
        var list = await Parse($"INSERT INTO t VALUES ('{big}');\nSELECT 1;", Engine.MySQL);
        Assert.Equal(2, list.Count);
        Assert.Equal(big.Length + 25, list[0].Text.Length);
        Assert.Equal(2, list[1].Line);
    }

    [Fact]
    public async Task Unterminated_string_ends_with_the_file()
    {
        Assert.Equal(["SELECT 'open; still"], await Texts("SELECT 'open; still", Engine.MySQL));
    }

    [Fact]
    public async Task Gzip_files_are_read_and_compressed_bytes_counted()
    {
        string file = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.sql.gz");
        try
        {
            using (var gz = new GZipStream(File.Create(file), CompressionLevel.Optimal))
                gz.Write(Encoding.UTF8.GetBytes("SELECT 1;\nSELECT 2;\n"));
            using var stream = SqlScriptReader.OpenFile(file, out var raw);
            using var reader = new SqlScriptReader(stream, Engine.SQLite);
            Assert.Equal("SELECT 1", (await reader.NextAsync(default))!.Text);
            Assert.Equal("SELECT 2", (await reader.NextAsync(default))!.Text);
            Assert.Null(await reader.NextAsync(default));
            Assert.Equal(new FileInfo(file).Length, raw.Count);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Cancellation_stops_reading()
    {
        using var reader = new SqlScriptReader(new SyntheticDump(64L << 20), Engine.MySQL);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { while (await reader.NextAsync(cts.Token) != null) { } });
    }

    /// Memory stays flat however large the input: only the current statement is kept.
    [Fact]
    public async Task Memory_does_not_grow_with_the_input()
    {
        long size = Environment.GetEnvironmentVariable("ROWPEEK_LONG") == "1" ? 2L << 30 : 256L << 20;
        using var reader = new SqlScriptReader(new SyntheticDump(size), Engine.MySQL);
        long baseline = GC.GetTotalMemory(true), peak = 0, count = 0;
        while (await reader.NextAsync(default) is { } s)
            if (++count % 200_000 == 0) peak = Math.Max(peak, GC.GetTotalMemory(true) - baseline);
        Assert.True(count > 1_000_000, $"only {count} statements");
        Assert.True(peak < 32L << 20, $"retained {peak >> 20} MB");
    }

    /// Endless "INSERT …;" lines generated on the fly, so the test needs no disk space.
    internal sealed class SyntheticDump(long size) : Stream
    {
        private static readonly byte[] Chunk = Encoding.UTF8.GetBytes("INSERT INTO `t` VALUES (1,'abc;def'),(2,'x\\'y -- z');\n");
        private long produced;
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, size - produced);
            for (int i = 0; i < n; i++) buffer[offset + i] = Chunk[(produced + i) % Chunk.Length];
            produced += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => size;
        public override long Position { get => produced; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
