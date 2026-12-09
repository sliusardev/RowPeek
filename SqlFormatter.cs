using System.Text;
using System.Text.RegularExpressions;

namespace RowPeek;

internal enum SqlTokenKind { Word, Quoted, String, Number, Param, Operator, Punct, LineComment, BlockComment }

internal readonly record struct SqlToken(SqlTokenKind Kind, string Text, int Start, int End)
{
    public bool IsComment => Kind is SqlTokenKind.LineComment or SqlTokenKind.BlockComment;
    public bool Is(string punct) => Kind is SqlTokenKind.Punct or SqlTokenKind.Operator && Text == punct;
}

/// Lays out SQL: keywords in capitals, one clause per line, long lists and conditions broken at 80 columns. Only
/// whitespace and the case of keywords change; strings, quoted names, comments and procedure bodies stay byte for byte.
/// The result depends on the tokens alone, so formatting twice gives the same text.
internal static partial class SqlFormatter
{
    private const int Width = 80, Step = 4;

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "IS", "NULL", "LIKE", "ILIKE", "BETWEEN", "EXISTS", "AS", "ON", "USING",
        "JOIN", "LEFT", "RIGHT", "FULL", "INNER", "OUTER", "CROSS", "NATURAL", "GROUP", "BY", "ORDER", "HAVING", "LIMIT", "OFFSET",
        "FETCH", "FIRST", "NEXT", "ROWS", "ONLY", "UNION", "ALL", "INTERSECT", "EXCEPT", "DISTINCT", "INSERT", "INTO", "VALUES",
        "UPDATE", "SET", "DELETE", "RETURNING", "WITH", "RECURSIVE", "CASE", "WHEN", "THEN", "ELSE", "END", "ASC", "DESC", "NULLS",
        "LAST", "CREATE", "ALTER", "DROP", "TABLE", "VIEW", "INDEX", "UNIQUE", "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "DEFAULT",
        "CONSTRAINT", "CHECK", "IF", "TRUNCATE", "CASCADE", "CONFLICT", "DO", "NOTHING", "DUPLICATE", "REPLACE", "IGNORE", "OVER",
        "PARTITION", "WINDOW", "TRUE", "FALSE"
    };

    /// Keywords that are also function names: they stay as written when a parenthesis follows.
    private static readonly HashSet<string> FunctionLike = new(StringComparer.Ordinal) { "REPLACE", "LEFT", "RIGHT", "IF", "TRUNCATE", "VALUES" };
    private static readonly HashSet<string> JoinWords = new(StringComparer.Ordinal) { "NATURAL", "LEFT", "RIGHT", "FULL", "INNER", "OUTER", "CROSS" };
    private static readonly string[] Operators =
        ["->>", "#>>", "!~*", "<=>", "::", ":=", "<=", ">=", "<>", "!=", "||", "->", "#>", "<<", ">>", "&&", "@>", "<@", "?|", "?&", "=>", "!~", "~*", "~~"];

    internal static bool IsKeyword(string upper) => Keywords.Contains(upper);

    /// Formatted text; null when the text cannot be read safely (an unterminated string or comment, unbalanced brackets).
    public static string? Format(string sql, Engine engine)
    {
        int lead = 0, trail = sql.Length;
        while (lead < trail && char.IsWhiteSpace(sql[lead])) lead++;
        while (trail > lead && char.IsWhiteSpace(sql[trail - 1])) trail--;
        if (lead == trail) return sql;
        string body = sql[lead..trail];
        string? formatted = engine == Engine.MySQL && DelimiterLine().IsMatch(body) ? WithDelimiters(body) : Script(body, engine);
        return formatted == null ? null : sql[..lead] + formatted + sql[trail..];
    }

    [GeneratedRegex(@"^[ \t]*DELIMITER[ \t]+(\S+)[ \t]*\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex DelimiterLine();

    /// MySQL clients switch the delimiter with DELIMITER lines; what runs under another delimiter (procedure bodies) is kept.
    private static string? WithDelimiters(string body)
    {
        var outputs = new List<string>();
        var chunk = new StringBuilder();
        string delimiter = ";";
        bool Flush()
        {
            string text = chunk.ToString().Trim();
            chunk.Clear();
            if (text.Length == 0) return true;
            if (delimiter != ";") { outputs.Add(text); return true; }
            if (Script(text, Engine.MySQL) is not { } formatted) return false;
            outputs.Add(formatted);
            return true;
        }
        foreach (var line in body.Split('\n'))
        {
            if (DelimiterLine().Match(line) is { Success: true } m)
            {
                if (!Flush()) return null;
                outputs.Add(line.Trim());
                delimiter = m.Groups[1].Value;
            }
            else chunk.Append(line).Append('\n');
        }
        return Flush() ? string.Join("\n", outputs) : null;
    }

    private sealed record Statement(List<SqlToken> Tokens, bool Terminated);

    private static string? Script(string text, Engine engine)
    {
        if (Lex(text, engine) is not { } tokens) return null;
        var statements = Split(tokens);
        var parts = new List<string>();
        foreach (var statement in statements)
        {
            if (Render(text, statement, engine) is not { } part) return null;
            parts.Add(part);
        }
        return string.Join("\n\n", parts);
    }

    /// Cuts the tokens at ';'. A trigger or routine body between BEGIN and its END may hold ';' of its own.
    private static List<Statement> Split(List<SqlToken> tokens)
    {
        var result = new List<Statement>();
        var current = new List<SqlToken>();
        int block = 0;
        foreach (var token in tokens)
        {
            if (token.Is(";") && block == 0)
            {
                result.Add(new Statement(current, true));
                current = [];
                continue;
            }
            if (token.Kind == SqlTokenKind.Word && !Qualified(current, token))
            {
                string word = token.Text.ToUpperInvariant();
                if (block > 0 && word is "BEGIN" or "CASE") block++;
                else if (block > 0 && word == "END") block--;
                else if (block == 0 && word == "BEGIN" && IsRoutine(current)) block = 1;
            }
            current.Add(token);
        }
        if (current.Count > 0) result.Add(new Statement(current, false));
        return result;
    }

    private static bool Qualified(List<SqlToken> before, SqlToken _) => before.Count > 0 && before[^1].Is(".");

    private static bool IsRoutine(List<SqlToken> head)
    {
        var words = head.Where(t => !t.IsComment).Take(12).Select(t => t.Text.ToUpperInvariant()).ToList();
        return words.Count > 0 && words[0] == "CREATE" && words.Any(w => w is "TRIGGER" or "PROCEDURE" or "FUNCTION" or "EVENT");
    }

    private static string? Render(string source, Statement statement, Engine engine)
    {
        var tokens = statement.Tokens;
        int first = tokens.FindIndex(t => !t.IsComment);
        string tail = statement.Terminated ? ";" : "";
        if (first < 0)
            return tokens.Count == 0 ? tail : string.Join("\n", tokens.Select(t => t.Text)) + (statement.Terminated ? "\n;" : "");
        string word = tokens[first].Kind == SqlTokenKind.Word ? tokens[first].Text.ToUpperInvariant() : tokens[first].Text;
        bool isDml = word is "SELECT" or "WITH" or "INSERT" or "REPLACE" or "UPDATE" or "DELETE" or "VALUES" or "(";
        if (isDml && !IsRoutine(tokens))
        {
            var nodes = BuildTree(tokens, first);
            if (nodes == null) return null;
            if (word != "(" || nodes is [Group { IsCase: false } g, ..] && IsSubquery(g))
            {
                string head = string.Concat(tokens.Take(first).Select(t => t.Text + "\n"));
                string text = Block(nodes, 0);
                return head + text + (statement.Terminated ? (EndsWithLineComment(nodes) ? "\n;" : ";") : "");
            }
        }
        return Verbatim(source, tokens) + (statement.Terminated && tokens[^1].Kind == SqlTokenKind.LineComment ? "\n;" : tail);
    }

    /// Unknown or non-query statements keep their own layout; only keywords change case, and a routine body none at all.
    private static string Verbatim(string source, List<SqlToken> tokens)
    {
        var sb = new StringBuilder();
        bool inBody = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (i > 0) sb.Append(source, tokens[i - 1].End, t.Start - tokens[i - 1].End);
            if (!inBody && t.Kind == SqlTokenKind.Word && t.Text.Equals("BEGIN", StringComparison.OrdinalIgnoreCase)
                && IsRoutine(tokens.GetRange(0, i)) && !(i > 0 && tokens[i - 1].Is("."))) inBody = true;
            string text = t.Text;
            if (!inBody && t.Kind == SqlTokenKind.Word && IsKeyword(text.ToUpperInvariant())
                && !(i > 0 && tokens[i - 1].Is(".")) && !(i + 1 < tokens.Count && tokens[i + 1].Is("."))
                && !(i + 1 < tokens.Count && tokens[i + 1].Is("(") && FunctionLike.Contains(text.ToUpperInvariant())))
                text = text.ToUpperInvariant();
            sb.Append(text);
        }
        return sb.ToString();
    }

    // ---- lexer ----

    internal static List<SqlToken>? Tokens(string text, Engine engine) => Lex(text, engine);

    private static bool WordStart(char c) => char.IsLetter(c) || c == '_';
    private static bool WordPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    private static List<SqlToken>? Lex(string text, Engine engine)
    {
        var tokens = new List<SqlToken>();
        int n = text.Length, i = 0;
        char At(int k) => k < n ? text[k] : '\0';
        void Add(SqlTokenKind kind, int start, int end) => tokens.Add(new SqlToken(kind, text[start..end], start, end));
        while (i < n)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            int start = i;
            if (c == '-' && At(i + 1) == '-' && (engine != Engine.MySQL || At(i + 2) is '\0' or ' ' or '\t' or '\r' or '\n') || c == '#' && engine == Engine.MySQL)
            {
                while (i < n && text[i] != '\n') i++;
                int end = i;
                if (end > start && text[end - 1] == '\r') end--;
                Add(SqlTokenKind.LineComment, start, end);
                continue;
            }
            if (c == '/' && At(i + 1) == '*')
            {
                int depth = 0, j = i;
                bool closed = false;
                while (j < n)
                {
                    if (text[j] == '/' && At(j + 1) == '*' && (depth == 0 || engine == Engine.PostgreSQL)) { depth++; j += 2; }
                    else if (text[j] == '*' && At(j + 1) == '/') { j += 2; if (--depth == 0) { closed = true; break; } }
                    else j++;
                }
                if (!closed) return null;
                i = j;
                Add(SqlTokenKind.BlockComment, start, i);
                continue;
            }
            if (c == '\'' || c == '"' || c == '`' && engine != Engine.PostgreSQL)
            {
                i = Quoted(text, i, c, c == '\'' && engine == Engine.MySQL || c == '"' && engine == Engine.MySQL);
                if (i < 0) return null;
                Add(c == '\'' ? SqlTokenKind.String : SqlTokenKind.Quoted, start, i);
                continue;
            }
            if (c == '[' && engine == Engine.SQLite)
            {
                int close = text.IndexOf(']', i + 1);
                if (close < 0) return null;
                i = close + 1;
                Add(SqlTokenKind.Quoted, start, i);
                continue;
            }
            if (c == '$' && engine == Engine.PostgreSQL)
            {
                int j = i + 1;
                while (j < n && (char.IsLetterOrDigit(text[j]) || text[j] == '_') && !(j == i + 1 && char.IsDigit(text[j]))) j++;
                if (j < n && text[j] == '$' && !(j > i + 1 && char.IsDigit(text[i + 1])))
                {
                    string tag = text[i..(j + 1)];
                    int close = text.IndexOf(tag, j + 1, StringComparison.Ordinal);
                    if (close < 0) return null;
                    i = close + tag.Length;
                    Add(SqlTokenKind.String, start, i);
                    continue;
                }
                if (char.IsDigit(At(i + 1)))
                {
                    i++;
                    while (char.IsDigit(At(i))) i++;
                    Add(SqlTokenKind.Param, start, i);
                    continue;
                }
            }
            if (char.IsDigit(c) || c == '.' && char.IsDigit(At(i + 1)) && !(tokens.Count > 0 && tokens[^1].End == i && tokens[^1].Kind is SqlTokenKind.Word or SqlTokenKind.Quoted))
            {
                i++;
                while (i < n && (WordPart(text[i]) && text[i] != '$' || text[i] == '.' && char.IsDigit(At(i + 1))
                    || text[i] is '+' or '-' && text[i - 1] is 'e' or 'E' && char.IsDigit(At(i + 1)) && !text[start..i].StartsWith("0x", StringComparison.OrdinalIgnoreCase))) i++;
                Add(SqlTokenKind.Number, start, i);
                continue;
            }
            if (WordStart(c))
            {
                while (i < n && WordPart(text[i])) i++;
                string w = text[start..i];
                // X'..', B'..', E'..', N'..' and _charset'..' belong to their string
                if (At(i) == '\'' && (w.Length == 1 && "xXbBnNeE".Contains(w[0]) || w[0] == '_'))
                {
                    i = Quoted(text, i, '\'', engine == Engine.MySQL || engine == Engine.PostgreSQL && w is "e" or "E");
                    if (i < 0) return null;
                    Add(SqlTokenKind.String, start, i);
                    continue;
                }
                Add(SqlTokenKind.Word, start, i);
                continue;
            }
            if (c == '@' && (WordStart(At(i + 1)) || At(i + 1) == '@'))
            {
                i++;
                while (i < n && text[i] == '@') i++;
                while (i < n && WordPart(text[i])) i++;
                Add(SqlTokenKind.Param, start, i);
                continue;
            }
            if (c == ':' && At(i + 1) != ':' && WordStart(At(i + 1)) && !(tokens.Count > 0 && tokens[^1].End == i && tokens[^1].Kind is SqlTokenKind.Word or SqlTokenKind.Number))
            {
                i++;
                while (i < n && WordPart(text[i])) i++;
                Add(SqlTokenKind.Param, start, i);
                continue;
            }
            if (c == '%' && At(i + 1) is 's' or 'd' && !WordPart(At(i + 2)))
            {
                i += 2;
                Add(SqlTokenKind.Param, start, i);
                continue;
            }
            string? op = Operators.FirstOrDefault(o => string.CompareOrdinal(text, i, o, 0, o.Length) == 0);
            if (op != null) { i += op.Length; Add(SqlTokenKind.Operator, start, i); continue; }
            i++;
            if (c == '?') { Add(SqlTokenKind.Param, start, i); continue; }
            Add(c is '(' or ')' or ',' or ';' or '.' or '[' or ']' ? SqlTokenKind.Punct : SqlTokenKind.Operator, start, i);
        }
        return tokens;
    }

    /// The index after the closing quote of the literal at <paramref name="i"/>; -1 when it never closes.
    private static int Quoted(string text, int i, char quote, bool backslash)
    {
        int j = i + 1;
        while (j < text.Length)
        {
            if (backslash && text[j] == '\\') { j += 2; continue; }
            if (text[j] == quote)
            {
                if (j + 1 < text.Length && text[j + 1] == quote) { j += 2; continue; }
                return j + 1;
            }
            j++;
        }
        return -1;
    }

    // ---- tree: parentheses and CASE ... END become groups ----

    private abstract class Node;
    private sealed class Leaf(SqlToken token) : Node
    {
        public SqlToken Token { get; } = token;
        public string Text => Token.Text;
        public bool IsWord => Token.Kind == SqlTokenKind.Word;
        public string Upper => Token.Text.ToUpperInvariant();
        public bool Is(string punct) => Token.Is(punct);
    }
    private sealed class Group(bool isCase, List<Node> inner) : Node
    {
        public bool IsCase { get; } = isCase;
        public List<Node> Inner { get; } = inner;
    }

    private static List<Node>? BuildTree(List<SqlToken> tokens, int from)
    {
        int i = from;
        return Parse(tokens, ref i, 0);
    }

    /// mode: 0 top level, 1 inside parentheses, 2 inside CASE.
    private static List<Node>? Parse(List<SqlToken> tokens, ref int i, int mode)
    {
        var list = new List<Node>();
        while (i < tokens.Count)
        {
            var t = tokens[i];
            if (t.Kind == SqlTokenKind.Punct && t.Text == "(")
            {
                i++;
                if (Parse(tokens, ref i, 1) is not { } inner) return null;
                list.Add(new Group(false, inner));
                continue;
            }
            if (t.Kind == SqlTokenKind.Punct && t.Text == ")")
            {
                if (mode != 1) return null;
                i++;
                return list;
            }
            if (t.Kind == SqlTokenKind.Word)
            {
                bool dotted = i > 0 && tokens[i - 1].Is(".") || i + 1 < tokens.Count && tokens[i + 1].Is(".");
                string up = t.Text.ToUpperInvariant();
                if (!dotted && up == "CASE")
                {
                    i++;
                    if (Parse(tokens, ref i, 2) is not { } inner) return null;
                    list.Add(new Group(true, inner));
                    continue;
                }
                if (!dotted && up == "END" && mode == 2) { i++; return list; }
            }
            list.Add(new Leaf(t));
            i++;
        }
        return mode == 0 ? list : null;
    }

    private static string? W(List<Node> nodes, int i) => i >= 0 && i < nodes.Count && nodes[i] is Leaf { IsWord: true } l ? l.Upper : null;
    private static bool EndsWithLineComment(List<Node> nodes) => nodes.Count > 0 && nodes[^1] is Leaf { Token.Kind: SqlTokenKind.LineComment };
    private static string Pad(int n) => new(' ', n);

    private static bool IsSubquery(Group g)
    {
        if (g.IsCase) return false;
        var first = g.Inner.FirstOrDefault(n => n is not Leaf { Token.IsComment: true });
        return first switch
        {
            Leaf { IsWord: true } l => l.Upper is "SELECT" or "WITH" or "VALUES",
            Group { IsCase: false } inner => IsSubquery(inner),
            _ => false
        };
    }

    // ---- clauses ----

    private sealed class Clause(string keyword)
    {
        public string Keyword { get; } = keyword;
        public List<Node> Body { get; } = [];
    }

    private static string Block(List<Node> nodes, int indent) =>
        string.Join("\n" + Pad(indent), Clauses(nodes).Select(c => RenderClause(c, indent)));

    private static List<Clause> Clauses(List<Node> nodes)
    {
        var result = new List<Clause>();
        var current = new Clause("");
        int first = nodes.FindIndex(n => n is not Leaf { Token.IsComment: true });
        bool dml = false;
        for (int i = 0; i < nodes.Count;)
        {
            if (Starter(nodes, i, first, current.Keyword, dml) is { } found)
            {
                if (current.Keyword.Length > 0 || current.Body.Count > 0) result.Add(current);
                current = new Clause(found.Keyword);
                if (found.Keyword.Split(' ')[0] is "UPDATE" or "INSERT" or "REPLACE") dml = true;
                i += found.Used;
                continue;
            }
            current.Body.Add(nodes[i]);
            i++;
        }
        if (current.Keyword.Length > 0 || current.Body.Count > 0) result.Add(current);
        return result;
    }

    private static (string Keyword, int Used)? Starter(List<Node> nodes, int i, int first, string clause, bool dml)
    {
        if (W(nodes, i) is not { } w || i > 0 && nodes[i - 1] is Leaf { Token: var p } && p.Is(".")
            || i + 1 < nodes.Count && nodes[i + 1] is Leaf next && next.Is(".")) return null;
        bool start = i == first;
        bool afterWith = clause.StartsWith("WITH", StringComparison.Ordinal);
        switch (w)
        {
            case "SELECT" or "WHERE" or "HAVING" or "WINDOW" or "LIMIT" or "OFFSET" or "RETURNING":
                return (w, 1);
            case "FROM":
                return W(nodes, i - 1) == "DISTINCT" ? null : (w, 1);
            case "GROUP" or "ORDER" when W(nodes, i + 1) == "BY":
                return (w + " BY", 2);
            case "UNION" or "INTERSECT" or "EXCEPT":
                return W(nodes, i + 1) is "ALL" or "DISTINCT" ? (w + " " + W(nodes, i + 1), 2) : (w, 1);
            case "FETCH" when !start:
                return (w, 1);
            case "WITH" when start:
                return W(nodes, i + 1) == "RECURSIVE" ? ("WITH RECURSIVE", 2) : (w, 1);
            case "INSERT" or "REPLACE" when start || afterWith:
                for (int k = 1; k <= 4; k++)
                    if (W(nodes, i + k) == "INTO") return (string.Join(" ", Enumerable.Range(0, k + 1).Select(x => W(nodes, i + x))), k + 1);
                return (w, 1);
            case "UPDATE" when start || afterWith:
                return (w, 1);
            case "DELETE" when start || afterWith:
                return W(nodes, i + 1) == "FROM" ? ("DELETE FROM", 2) : (w, 1);
            case "VALUES" when start || clause.StartsWith("INSERT", StringComparison.Ordinal) || clause.StartsWith("REPLACE", StringComparison.Ordinal):
                return (w, 1);
            case "SET" when dml:
                return (w, 1);
            case "ON" when W(nodes, i + 1) == "CONFLICT":
                return ("ON CONFLICT", 2);
            case "ON" when W(nodes, i + 1) == "DUPLICATE" && W(nodes, i + 2) == "KEY" && W(nodes, i + 3) == "UPDATE":
                return ("ON DUPLICATE KEY UPDATE", 4);
        }
        return null;
    }

    private static string RenderClause(Clause c, int indent)
    {
        string kw = c.Keyword;
        var body = c.Body;
        switch (kw)
        {
            case "SELECT" or "GROUP BY" or "ORDER BY" or "SET" or "RETURNING" or "WINDOW" or "VALUES" or "ON DUPLICATE KEY UPDATE":
                return List(kw, body, indent);
            case "WHERE" or "HAVING":
                return Condition(kw, body, indent);
            case "FROM":
                return From(body, indent);
            case "WITH" or "WITH RECURSIVE":
                return With(kw, body, indent);
        }
        bool table = kw.StartsWith("INSERT", StringComparison.Ordinal) || kw.StartsWith("REPLACE", StringComparison.Ordinal);
        return Join(kw, body.Count > 0 ? Inline(body, indent, table) : "");
    }

    private static string Join(string kw, string body) => kw.Length == 0 ? body : body.Length == 0 ? kw : kw + " " + body;

    private static List<List<Node>> SplitCommas(List<Node> nodes)
    {
        var items = new List<List<Node>> { new() };
        foreach (var n in nodes)
        {
            if (n is Leaf l && l.Is(",")) items.Add([]);
            else items[^1].Add(n);
        }
        return items;
    }

    private static string List(string kw, List<Node> body, int indent)
    {
        var items = SplitCommas(body);
        string prefix = kw;
        if (kw == "SELECT" && items[0].Count > 0 && W(items[0], 0) == "DISTINCT")
        {
            int take = W(items[0], 1) == "ON" && items[0].Count > 2 && items[0][2] is Group ? 3 : 1;
            prefix = "SELECT " + Inline(items[0].GetRange(0, take), indent);
            items[0].RemoveRange(0, take);
        }
        if (items.Count == 1 && items[0].Count == 0) return prefix;
        var inline = items.Select(x => Inline(x, indent)).ToList();
        string single = Join(prefix, JoinItems(items, inline, ", "));
        bool commentLast = items.Any(x => EndsWithLineComment(x));
        if (items.Count <= 1 || !commentLast && !single.Contains('\n') && indent + single.Length <= Width) return single;
        var sb = new StringBuilder(prefix);
        for (int k = 0; k < items.Count; k++)
        {
            sb.Append('\n').Append(Pad(indent + Step)).Append(Inline(items[k], indent + Step));
            if (k == items.Count - 1) break;
            if (EndsWithLineComment(items[k])) sb.Append('\n').Append(Pad(indent + Step));
            sb.Append(',');
        }
        return sb.ToString();
    }

    private static string JoinItems(List<List<Node>> items, List<string> text, string separator)
    {
        var sb = new StringBuilder();
        for (int k = 0; k < text.Count; k++)
        {
            if (k > 0) sb.Append(EndsWithLineComment(items[k - 1]) ? "\n," : ",").Append(separator.Length > 1 ? separator[1..] : "");
            sb.Append(text[k]);
        }
        return sb.ToString();
    }

    /// Splits a condition at its AND / OR (not the AND of BETWEEN, not inside brackets); each part keeps its operator.
    private static List<(string Op, List<Node> Nodes)> Logical(List<Node> body)
    {
        var parts = new List<(string, List<Node>)> { ("", []) };
        bool between = false;
        foreach (var n in body)
        {
            if (n is Leaf { IsWord: true } l)
            {
                if (l.Upper == "BETWEEN") between = true;
                else if (l.Upper == "AND" && between) between = false;
                else if (l.Upper is "AND" or "OR" && parts[^1].Item2.Count > 0) { parts.Add((l.Upper, [])); continue; }
            }
            parts[^1].Item2.Add(n);
        }
        return parts;
    }

    private static string Condition(string kw, List<Node> body, int indent)
    {
        string single = Join(kw, Inline(body, indent));
        var parts = Logical(body);
        if (parts.Count <= 1 || !single.Contains('\n') && indent + single.Length <= Width) return single;
        var sb = new StringBuilder(Join(kw, Inline(parts[0].Nodes, indent)));
        foreach (var (op, nodes) in parts.Skip(1))
            sb.Append('\n').Append(Pad(indent + Step)).Append(op).Append(' ').Append(Inline(nodes, indent + Step));
        return sb.ToString();
    }

    private static string From(List<Node> body, int indent)
    {
        var first = new List<Node>();
        var joins = new List<(string Keyword, List<Node> Nodes)>();
        var current = first;
        foreach (var n in body)
        {
            if (n is Leaf { IsWord: true } l && l.Upper is "JOIN" or "STRAIGHT_JOIN")
            {
                var words = new List<string>();
                while (current.Count > 0 && current[^1] is Leaf { IsWord: true } m && JoinWords.Contains(m.Upper))
                {
                    words.Insert(0, m.Upper);
                    current.RemoveAt(current.Count - 1);
                }
                words.Add(l.Upper);
                current = [];
                joins.Add((string.Join(" ", words), current));
                continue;
            }
            current.Add(n);
        }
        var sb = new StringBuilder(Join("FROM", Inline(first, indent)));
        int at = indent + Step;
        foreach (var (keyword, nodes) in joins)
        {
            int on = nodes.FindIndex(n => n is Leaf { IsWord: true } l && l.Upper == "ON");
            sb.Append('\n').Append(Pad(at));
            if (on < 0) { sb.Append(Join(keyword, Inline(nodes, at))); continue; }
            var condition = nodes.GetRange(on + 1, nodes.Count - on - 1);
            string head = Join(keyword, Inline(nodes.GetRange(0, on), at)) + " ON";
            string single = Join(head, Inline(condition, at));
            var parts = Logical(condition);
            if (parts.Count <= 1 || !single.Contains('\n') && at + single.Length <= Width) { sb.Append(single); continue; }
            sb.Append(Join(head, Inline(parts[0].Nodes, at)));
            foreach (var (op, part) in parts.Skip(1))
                sb.Append('\n').Append(Pad(at + Step)).Append(op).Append(' ').Append(Inline(part, at + Step));
        }
        return sb.ToString();
    }

    private static string With(string kw, List<Node> body, int indent)
    {
        var items = SplitCommas(body);
        if (kw == "WITH" && items[0].Count > 0 && W(items[0], 0) == "RECURSIVE") { kw = "WITH RECURSIVE"; items[0].RemoveAt(0); }
        var sb = new StringBuilder(kw);
        for (int k = 0; k < items.Count; k++)
        {
            sb.Append(k == 0 ? " " : (EndsWithLineComment(items[k - 1]) ? "\n," : ",") + "\n" + Pad(indent));
            sb.Append(Inline(items[k], indent, true));
        }
        return sb.ToString();
    }

    // ---- inline layout ----

    private static bool OperandEnd(Node? n) => n switch
    {
        Group => true,
        Leaf { Token.Kind: SqlTokenKind.Word } l => !IsKeyword(l.Upper) || l.Upper is "NULL" or "TRUE" or "FALSE" or "END",
        Leaf { Token.Kind: SqlTokenKind.Quoted or SqlTokenKind.String or SqlTokenKind.Number or SqlTokenKind.Param } => true,
        Leaf l => l.Is("]"),
        _ => false
    };

    private static bool NeedSpace(Node prev, Node cur, bool tableParen, bool unary)
    {
        if (unary) return false;
        var c = cur as Leaf;
        var p = prev as Leaf;
        if (c != null)
        {
            if (c.Token.Kind == SqlTokenKind.Punct && c.Text is "," or ";" or "." or "]") return false;
            if (c.Is("[")) return !OperandEnd(prev);
            if (c.Text == "::" && c.Token.Kind == SqlTokenKind.Operator) return false;
        }
        if (p != null)
        {
            if (p.Is(".") || p.Is("[")) return false;
            if (p.Text == "::" && p.Token.Kind == SqlTokenKind.Operator) return false;
        }
        if (cur is Group { IsCase: false } g)
        {
            if (IsSubquery(g) || p == null) return true;
            if (p.IsWord) return tableParen || IsKeyword(p.Upper) && !FunctionLike.Contains(p.Upper);
            if (p.Token.Kind == SqlTokenKind.Quoted) return tableParen;
        }
        return true;
    }

    private static string Inline(List<Node> nodes, int indent, bool tableParen = false)
    {
        var sb = new StringBuilder();
        Node? prev = null;
        bool unary = false, newline = false, parenSeen = false;
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            var next = i + 1 < nodes.Count ? nodes[i + 1] : null;
            bool paren = n is Group { IsCase: false };
            if (prev != null)
            {
                if (newline) sb.Append('\n').Append(Pad(indent));
                else if (NeedSpace(prev, n, tableParen && !parenSeen, unary)) sb.Append(' ');
            }
            if (paren) parenSeen = true;
            switch (n)
            {
                case Group { IsCase: true } c:
                    sb.Append(CaseText(c, indent));
                    break;
                case Group g when IsSubquery(g):
                    sb.Append("(\n").Append(Pad(indent + Step)).Append(Block(g.Inner, indent + Step)).Append('\n').Append(Pad(indent)).Append(')');
                    break;
                case Group g:
                    sb.Append('(').Append(Inline(g.Inner, indent));
                    if (EndsWithLineComment(g.Inner)) sb.Append('\n').Append(Pad(indent));
                    sb.Append(')');
                    break;
                case Leaf l:
                    sb.Append(Spelling(l, prev, next));
                    break;
            }
            newline = n is Leaf { Token.Kind: SqlTokenKind.LineComment };
            unary = n is Leaf { Token.Kind: SqlTokenKind.Operator } op && op.Text is "-" or "+" && !OperandEnd(prev);
            prev = n;
        }
        return sb.ToString();
    }

    private static string Spelling(Leaf l, Node? prev, Node? next)
    {
        if (!l.IsWord || !IsKeyword(l.Upper)) return l.Text;
        if (prev is Leaf p && p.Is(".") || next is Leaf n && n.Is(".")) return l.Text;
        if (next is Group { IsCase: false } && FunctionLike.Contains(l.Upper)) return l.Text;
        return l.Upper;
    }

    private static string CaseText(Group g, int indent)
    {
        var inner = g.Inner;
        string single = "CASE" + (inner.Count > 0 ? " " + Inline(inner, indent) : "") + " END";
        if (!single.Contains('\n') && single.Length <= Width) return single;
        var segments = new List<List<Node>>();
        var header = new List<Node>();
        var current = header;
        foreach (var n in inner)
        {
            if (n is Leaf { IsWord: true } l && l.Upper is "WHEN" or "ELSE")
            {
                current = [];
                segments.Add(current);
            }
            current.Add(n);
        }
        var sb = new StringBuilder("CASE");
        if (header.Count > 0) sb.Append(' ').Append(Inline(header, indent));
        foreach (var segment in segments)
            sb.Append('\n').Append(Pad(indent + Step)).Append(Inline(segment, indent + Step));
        return sb.Append('\n').Append(Pad(indent)).Append("END").ToString();
    }
}
