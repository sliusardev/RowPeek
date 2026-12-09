using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

internal enum SqlStatementKind { Sql, Copy, Meta }

/// One statement of a script: text without the delimiter and comments, the line it starts on, and its kind.
internal sealed record SqlStatement(string Text, long Line, SqlStatementKind Kind = SqlStatementKind.Sql,
    long Start = 0, long End = 0, int CustomDelimiterLength = 0);

/// Splits an SQL script into statements while streaming it; only the current statement is held in memory.
internal sealed partial class SqlScriptReader : IDisposable
{
    private const int BufferSize = 1 << 20, Lookahead = 128;
    private readonly TextReader reader;
    private readonly Engine engine;
    private readonly char[] buf;
    private readonly bool includeDirectives;
    private long bufferStart;
    private long Offset => bufferStart + pos;

    public SqlScriptReader(Stream stream, Engine engine, bool leaveOpen = false)
    {
        this.engine = engine;
        reader = new StreamReader(stream, new UTF8Encoding(false), true, BufferSize, leaveOpen);
        buf = new char[BufferSize];
    }

    internal SqlScriptReader(string text, Engine engine)
    {
        this.engine = engine;
        includeDirectives = true;
        reader = new StringReader(text);
        buf = new char[Math.Clamp(text.Length, Lookahead, BufferSize)];
    }
    private int pos, len;
    private bool eof, copying, lineStart = true;
    private string delimiter = ";";

    public long Line { get; private set; } = 1;

    public void Dispose() => reader.Dispose();

    public static Stream OpenFile(string path, out CountingStream raw)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        raw = new CountingStream(file);
        return path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(raw, CompressionMode.Decompress) : raw;
    }

    [GeneratedRegex(@"^COPY\s.*\sFROM\s+STDIN\b", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CopyFromStdin();
    [GeneratedRegex(@"^CREATE\s+(?:TEMP\s+|TEMPORARY\s+)?TRIGGER\b", RegexOptions.IgnoreCase)]
    private static partial Regex TriggerStart();
    private const string Sandbox = @"/*M!999999\-";

    public async Task<SqlStatement?> NextAsync(CancellationToken token)
    {
        while (copying) await NextCopyLineAsync(token);
        var sb = new StringBuilder();
        bool code = false;
        long start = Line;
        long firstOffset = Offset;
        void Mark() { if (!code) { code = true; start = Line; firstOffset = Offset; } }

        while (await Fill(token))
        {
            char c = buf[pos];
            if (Offset == 0 && c == '\uFEFF') { pos++; continue; }
            if (lineStart && !code)
            {
                if (engine == Engine.MySQL && MatchesWord("DELIMITER"))
                {
                    long directive = Offset, lineNumber = Line;
                    string line = (await ReadLine(token))!.Trim();
                    string arg = line.Length > 9 ? line[9..].Trim() : "";
                    if (arg.Length > 0) delimiter = arg;
                    sb.Clear();
                    if (includeDirectives) return new(line, lineNumber, SqlStatementKind.Meta, directive, Offset);
                    continue;
                }
                if (engine == Engine.PostgreSQL && c == '\\')
                {
                    long at = Line, directive = Offset;
                    return new SqlStatement((await ReadLine(token))!.Trim(), at, SqlStatementKind.Meta, directive, Offset);
                }
            }
            if (Matches(delimiter) && !(engine == Engine.SQLite && code && InsideTrigger(sb)))
            {
                pos += delimiter.Length;
                lineStart = false;
                if (!code) { sb.Clear(); continue; }
                string text = Text(sb);
                long end = Offset;
                if (engine == Engine.PostgreSQL && CopyFromStdin().IsMatch(text))
                {
                    await ReadLine(token); // the rest of the COPY line; data starts on the next one
                    copying = true;
                    return new SqlStatement(text, start, SqlStatementKind.Copy, firstOffset, end);
                }
                return new SqlStatement(text, start, SqlStatementKind.Sql, firstOffset, end, delimiter == ";" ? 0 : delimiter.Length);
            }
            switch (c)
            {
                case '\'':
                    Mark();
                    await Quoted(sb, '\'', engine == Engine.MySQL || IsEString(sb), token);
                    continue;
                case '"':
                    Mark();
                    await Quoted(sb, '"', engine == Engine.MySQL, token);
                    continue;
                case '`' when engine is Engine.MySQL or Engine.SQLite:
                    Mark();
                    await Quoted(sb, '`', false, token);
                    continue;
                case '[' when engine == Engine.SQLite:
                    Mark();
                    await Until(sb, "]", token);
                    continue;
                case '-' when At(1) == '-' && (engine != Engine.MySQL || At(2) is '\0' or ' ' or '\t' or '\r' or '\n'):
                case '#' when engine == Engine.MySQL:
                    while (await Fill(token) && buf[pos] != '\n') Take(null);
                    continue;
                case '/' when At(1) == '*':
                    if (engine == Engine.MySQL && (At(2) is '!' or '+' || At(2) == 'M' && At(3) == '!'))
                    {
                        bool first = !code;
                        Mark();
                        await Until(sb, "*/", token);
                        // MariaDB's sandbox line has no ';' and must not swallow the next statement.
                        if (first && StartsWith(sb, Sandbox) && await RestOfLineBlank(sb, token))
                            return new SqlStatement(Text(sb), start, SqlStatementKind.Meta, firstOffset, Offset);
                        continue;
                    }
                    await SkipBlockComment(token);
                    if (sb.Length > 0 && !char.IsWhiteSpace(sb[^1])) sb.Append(' ');
                    continue;
                case '$' when engine == Engine.PostgreSQL && DollarTag(sb) is { } tag:
                    Mark();
                    for (int i = 0; i < tag.Length; i++) Take(sb);
                    await Until(sb, tag, token, openTaken: true);
                    continue;
            }
            if (!char.IsWhiteSpace(c)) Mark();
            Take(code ? sb : null); // whitespace before the first code char is not kept
        }
        return code ? new SqlStatement(Text(sb), start, SqlStatementKind.Sql, firstOffset, Offset) : null;
    }

    public async Task<string?> NextCopyLineAsync(CancellationToken token)
    {
        if (!copying) return null;
        string? line = await ReadLine(token);
        if (line == null || line == "\\.") { copying = false; return null; }
        return line;
    }

    /// Keeps at least Lookahead chars buffered unless the input ends; false when nothing is left.
    private async ValueTask<bool> Fill(CancellationToken token)
    {
        if (len - pos >= Lookahead || eof) return pos < len;
        token.ThrowIfCancellationRequested();
        if (pos > 0)
        {
            bufferStart += pos;
            Array.Copy(buf, pos, buf, 0, len - pos);
            len -= pos;
            pos = 0;
        }
        while (!eof && len < Lookahead)
        {
            int n = await reader.ReadAsync(buf.AsMemory(len), token);
            if (n == 0) eof = true; else len += n;
        }
        return pos < len;
    }

    private char At(int k) => pos + k < len ? buf[pos + k] : '\0';

    private bool Matches(string s)
    {
        if (pos + s.Length > len) return false;
        for (int i = 0; i < s.Length; i++) if (buf[pos + i] != s[i]) return false;
        return true;
    }

    private bool MatchesWord(string upper)
    {
        if (pos + upper.Length > len) return false;
        for (int i = 0; i < upper.Length; i++) if (char.ToUpperInvariant(buf[pos + i]) != upper[i]) return false;
        char next = At(upper.Length);
        return next == '\0' || char.IsWhiteSpace(next);
    }

    /// Moves past one char, appending it to <paramref name="sb"/> unless null; tracks lines and line starts.
    private void Take(StringBuilder? sb)
    {
        char c = buf[pos++];
        if (c == '\n') { Line++; lineStart = true; }
        else if (c is not (' ' or '\t' or '\r')) lineStart = false;
        sb?.Append(c);
    }

    private async Task<string?> ReadLine(CancellationToken token)
    {
        if (!await Fill(token)) return null;
        var sb = new StringBuilder();
        while (await Fill(token))
        {
            char c = buf[pos++];
            if (c == '\n') { Line++; lineStart = true; break; }
            sb.Append(c);
        }
        if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
        return sb.ToString();
    }

    private async Task Quoted(StringBuilder sb, char quote, bool backslash, CancellationToken token)
    {
        Take(sb);
        while (await Fill(token))
        {
            char c = buf[pos];
            if (backslash && c == '\\')
            {
                Take(sb);
                if (await Fill(token)) Take(sb);
                continue;
            }
            Take(sb);
            if (c != quote) continue;
            if (At(0) == quote) { Take(sb); continue; }
            return;
        }
    }

    /// Copies up to and including <paramref name="end"/>; the opening char is taken first unless already taken.
    private async Task Until(StringBuilder sb, string end, CancellationToken token, bool openTaken = false)
    {
        if (!openTaken) Take(sb);
        while (await Fill(token))
        {
            if (Matches(end))
            {
                for (int i = 0; i < end.Length; i++) Take(sb);
                return;
            }
            Take(sb);
        }
    }

    /// Drops a block comment; PostgreSQL comments nest.
    private async Task SkipBlockComment(CancellationToken token)
    {
        int depth = 0;
        while (await Fill(token))
        {
            if (At(0) == '/' && At(1) == '*') { depth++; Take(null); Take(null); continue; }
            if (At(0) == '*' && At(1) == '/')
            {
                Take(null); Take(null);
                if (--depth == 0 || engine != Engine.PostgreSQL) return;
                continue;
            }
            Take(null);
        }
    }

    /// "$$" or "$tag$" opening a PostgreSQL dollar-quoted string; null for "$1" or a "$" inside an identifier.
    private string? DollarTag(StringBuilder sb)
    {
        if (sb.Length > 0 && (char.IsLetterOrDigit(sb[^1]) || sb[^1] is '_' or '$')) return null;
        int i = 1;
        while (i < Lookahead && pos + i < len && (char.IsLetterOrDigit(buf[pos + i]) || buf[pos + i] == '_')) i++;
        if (pos + i >= len || buf[pos + i] != '$') return null;
        if (i > 1 && char.IsDigit(buf[pos + 1])) return null;
        return new string(buf, pos, i + 1);
    }

    private static bool IsEString(StringBuilder sb) =>
        sb.Length > 0 && sb[^1] is 'E' or 'e' && (sb.Length == 1 || !(char.IsLetterOrDigit(sb[^2]) || sb[^2] == '_'));

    /// The statement text: it starts with code already, so only trailing whitespace may need cutting.
    private static string Text(StringBuilder sb)
    {
        int n = sb.Length;
        while (n > 0 && char.IsWhiteSpace(sb[n - 1])) n--;
        return sb.ToString(0, n);
    }

    private static bool StartsWith(StringBuilder sb, string prefix)
    {
        if (sb.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++) if (sb[i] != prefix[i]) return false;
        return true;
    }

    /// Takes spaces and tabs into <paramref name="sb"/>; true when the line (or the input) ends after them.
    private async Task<bool> RestOfLineBlank(StringBuilder sb, CancellationToken token)
    {
        while (await Fill(token) && buf[pos] is ' ' or '\t' or '\r') Take(sb);
        return !await Fill(token) || buf[pos] == '\n';
    }

    /// SQLite: inside "CREATE TRIGGER … BEGIN … END" a ';' ends the statement only where SQLite itself says the
    /// statement is complete (sqlite3_complete), so "CASE … END;" inside the body does not end it.
    private static bool InsideTrigger(StringBuilder sb)
    {
        if (sb.Length == 0 || char.ToUpperInvariant(sb[0]) != 'C') return false;
        if (!TriggerStart().IsMatch(sb.ToString(0, Math.Min(sb.Length, 64)))) return false;
        _ = SqliteReady.Value;
        return SQLitePCL.raw.sqlite3_complete(sb + ";") == 0;
    }

    private static readonly Lazy<bool> SqliteReady = new(() => { SQLitePCL.Batteries_V2.Init(); return true; });
}

/// Read-only stream wrapper that counts the bytes read from the underlying stream (progress of a file import).
internal sealed class CountingStream(Stream inner) : Stream
{
    private long count;
    public long Count => Interlocked.Read(ref count);

    public override int Read(byte[] buffer, int offset, int length)
    {
        int n = inner.Read(buffer, offset, length);
        Interlocked.Add(ref count, n);
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        int n = await inner.ReadAsync(buffer, token);
        Interlocked.Add(ref count, n);
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int length, CancellationToken token) =>
        ReadAsync(buffer.AsMemory(offset, length), token).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => Count; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int length) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
