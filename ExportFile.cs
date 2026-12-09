using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace RowPeek;

/// What the export dialog asks for: where to write, how, and with which encoding.
internal sealed record ResultExportRequest(string Path, ExportSettings Settings, bool Bom, bool Gzip);

/// The file an export writes. Restarting (a script whose last result set comes after earlier ones) begins the file again.
internal sealed class ExportSink(ResultExportRequest request, Profile profile, LogOperation? op, CancellationToken token) : IAsyncDisposable
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private TimeSpan reported;
    private StreamWriter? text;
    private ResultWriter? writer;
    private long done;
    public long Rows => writer?.Rows ?? done;

    /// Opens the file afresh (replacing what an earlier call wrote) and writes the header of a result with these columns.
    public async Task Start(string[] names, bool[] numeric, Func<object, string>[] formats)
    {
        await CloseWriter();
        Stream stream = new FileStream(request.Path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (request.Gzip) stream = new GZipStream(stream, CompressionLevel.Fastest);
        // A BOM lets Excel read UTF-8 CSV; JSON and SQL never get one.
        text = new StreamWriter(stream, new UTF8Encoding(request.Bom && request.Settings.Format == ExportFormat.Csv), 1 << 16);
        writer = new ResultWriter(text, request.Settings, profile);
        await writer.Begin(names, numeric, formats);
    }

    public async Task Row(object?[] row)
    {
        token.ThrowIfCancellationRequested();
        await writer!.Row(row);
        if (op == null || clock.Elapsed - reported <= TimeSpan.FromMilliseconds(250)) return;
        reported = clock.Elapsed;
        op.Report(null, Lang.T("{0:N0} rows", writer.Rows));
    }

    public async Task Finish()
    {
        if (writer != null) await writer.End();
        await CloseWriter();
    }

    private async Task CloseWriter()
    {
        if (writer != null) { done = writer.Rows; await writer.DisposeAsync(); }
        if (text != null) await text.DisposeAsync();
        (writer, text) = (null, null);
    }

    public ValueTask DisposeAsync() => new(CloseWriter());
}

internal static class ExportFile
{
    /// Runs <paramref name="fill"/> to write the file and returns the rows written. A file left unfinished by an error
    /// or by Stop is deleted. The progress and the result go to the log.
    internal static async Task<long> Run(LogOperation? op, ResultExportRequest request, Profile profile, CancellationToken token,
        Func<ExportSink, Task> fill)
    {
        var sink = new ExportSink(request, profile, op, token);
        try
        {
            await fill(sink);
            await sink.Finish();
        }
        catch
        {
            await sink.DisposeAsync();
            try { File.Delete(request.Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        await sink.DisposeAsync();
        long rows = sink.Rows;
        string summary = Lang.T("Exported {0:N0} rows to {1}", rows, request.Path);
        op?.Add(LogKind.Success, summary);
        op?.Report(1, summary);
        return rows;
    }

    /// The whole of one stream, as the only result of the file.
    internal static Task<long> Run(LogOperation? op, ResultExportRequest request, Profile profile, RowStream rows, CancellationToken token) =>
        Run(op, request, profile, token, async sink =>
        {
            await sink.Start(rows.Names, rows.Numeric, rows.Formats);
            await foreach (var row in rows.Rows(token)) await sink.Row(row);
        });
}
