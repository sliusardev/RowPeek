using System.Globalization;
using System.Text;

namespace RowPeek;

internal sealed record CsvFormat(Encoding Encoding, char Delimiter, char? Quote, bool Header, int SkipLines);
internal readonly record struct CsvField(string Text, bool Quoted);
internal sealed record CsvRecord(long Line, CsvField[] Fields);

/// Reads logical records on the import worker. Physical lines count even inside a quoted field.
internal sealed class CsvReader : IDisposable
{
    private readonly StreamReader input;
    private readonly CsvFormat format;
    private long line = 1;
    internal long CharactersRead { get; private set; }
    internal bool EndedAtEof { get; private set; }
    public string[]? Header { get; }

    public CsvReader(Stream stream, CsvFormat format, CancellationToken token = default)
    {
        this.format = format;
        input = new StreamReader(stream, format.Encoding, true, 1024 * 1024, leaveOpen: true);
        for (int i = 0; i < format.SkipLines && input.Peek() >= 0; i++)
        {
            int c;
            while ((c = Take()) >= 0 && c is not ('\r' or '\n')) token.ThrowIfCancellationRequested();
            if (c == '\r' && input.Peek() == '\n') Take();
            line++;
        }
        if (format.Header) Header = Next(token)?.Fields.Select(f => f.Text).ToArray();
    }

    public CsvRecord? Next(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (input.Peek() < 0) return null;
        long start = line;
        var fields = new List<CsvField>();
        var value = new StringBuilder();
        bool quoted = false, inside = false;
        int checks = 0;
        while (true)
        {
            if (++checks % 4096 == 0) token.ThrowIfCancellationRequested();
            int c = Take();
            if (c < 0)
            {
                EndedAtEof = true;
                if (inside) throw new InvalidDataException(Lang.T("Unterminated quoted field starting at line {0}.", start));
                fields.Add(new(value.ToString(), quoted));
                return new(start, fields.ToArray());
            }
            if (c == format.Quote && (inside || !quoted && value.Length == 0))
            {
                if (!inside) { quoted = inside = true; }
                else if (input.Peek() == c) { Take(); value.Append((char)c); }
                else inside = false;
            }
            else if (c is '\r' or '\n')
            {
                bool pair = c == '\r' && input.Peek() == '\n';
                if (pair) Take();
                line++;
                if (!inside)
                {
                    fields.Add(new(value.ToString(), quoted));
                    return new(start, fields.ToArray());
                }
                value.Append((char)c);
                if (pair) value.Append('\n');
            }
            else if (!inside && c == format.Delimiter)
            {
                fields.Add(new(value.ToString(), quoted));
                value.Clear();
                quoted = false;
            }
            else value.Append((char)c);
        }
    }

    private int Take()
    {
        int c = input.Read();
        if (c >= 0) CharactersRead++;
        return c;
    }

    internal Encoding Encoding => input.CurrentEncoding;
    public void Dispose() => input.Dispose();
}

internal sealed record CsvSample(char Delimiter, bool Header, string[] Names, List<string?[]> Rows, long? Estimate)
{
    // One byte of lookahead distinguishes an exact-size file from a cut record.
    public static CsvSample Load(string path, CsvFormat format, bool autoDelimiter, bool? header, CancellationToken token)
    {
        using var file = SqlScriptReader.OpenFile(path, out var raw);
        byte[] bytes = new byte[65537];
        int size = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        bool cut = size == bytes.Length;
        int length = Math.Min(size, 65536);
        long estimate = 0;
        List<CsvRecord> Parse(char delimiter, int limit)
        {
            using var memory = new MemoryStream(bytes, 0, length);
            using var reader = new CsvReader(memory, format with { Delimiter = delimiter, Header = false }, token);
            var rows = new List<CsvRecord>();
            while (rows.Count < limit)
            {
                CsvRecord? next;
                try { next = reader.Next(token); }
                catch (InvalidDataException) when (cut) { break; }
                if (next == null || cut && reader.EndedAtEof) break;
                rows.Add(next);
            }
            int chars = reader.Encoding.GetCharCount(bytes, 0, length);
            estimate = !cut && rows.Count < limit ? rows.Count :
                (long)(rows.Count * ((double)chars / Math.Max(1, reader.CharactersRead)) * raw.Length / Math.Max(1, raw.Count));
            return rows;
        }

        char delimiter = format.Delimiter;
        if (autoDelimiter)
        {
            int best = 1;
            foreach (char candidate in ",;\t|")
            {
                List<CsvRecord> records;
                try { records = Parse(candidate, 20); }
                catch (InvalidDataException) { continue; }
                if (records.Count == 0) continue;
                int fields = records[0].Fields.Length;
                if (fields > best && records.All(r => r.Fields.Length == fields)) { best = fields; delimiter = candidate; }
            }
        }
        var sample = Parse(delimiter, 51);
        string[] first = sample.FirstOrDefault()?.Fields.Select(f => f.Text).ToArray() ?? [];
        bool headers = header ?? (first.Length > 0 && first.Distinct(StringComparer.OrdinalIgnoreCase).Count() == first.Length
            && first.All(s => s.Length > 0 && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)));
        var data = sample.Skip(headers ? 1 : 0).Take(50).Select(r => r.Fields.Select(f => (string?)f.Text).ToArray()).ToList();
        return new(delimiter, headers, headers ? first : first.Select((_, i) => $"column{i + 1}").ToArray(), data,
            Math.Max(0, estimate - (headers ? 1 : 0)));
    }
}
