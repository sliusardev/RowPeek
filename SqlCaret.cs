namespace RowPeek;

internal readonly record struct StatementRange(int Start, int End, int CustomDelimiterLength)
{
    public string Sql(string source) => source[Start..(End - CustomDelimiterLength)];
}

internal static class SqlCaret
{
    public static StatementRange? StatementAt(string text, int caret, Engine engine)
    {
        using var script = new SqlScriptReader(text, engine);
        StatementRange? previous = null;
        int at = Math.Clamp(caret, 0, text.Length);
        while (script.NextAsync(default).GetAwaiter().GetResult() is { } statement)
        {
            int start = (int)statement.Start, end = (int)statement.End;
            if (statement.Kind == SqlStatementKind.Meta)
            {
                if (at >= start && at < end) { at = end; previous = null; }
                continue;
            }
            var range = new StatementRange(start, end, statement.CustomDelimiterLength);
            if (at >= start && at <= end) return range;
            if (at < start)
                return SameLine(previous, text, at) ? previous : text.AsSpan(at, start - at).Trim().IsEmpty ? range : null;
            previous = range;
        }
        return SameLine(previous, text, at) ? previous : null;
    }

    private static bool SameLine(StatementRange? previous, string text, int caret) =>
        previous is { End: var end } && end <= caret && text.AsSpan(end, caret - end).IndexOfAny('\r', '\n') < 0;
}
