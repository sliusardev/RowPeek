using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class OperationLogTests
{
    [Fact]
    public void Start_adds_a_running_operation_and_raises_Started()
    {
        var log = new OperationLog();
        LogOperation? seen = null;
        log.Started += op => seen = op;
        var op = log.Start("Drop table users", "local");
        Assert.Same(op, seen);
        Assert.Equal(OperationState.Running, op.State);
        Assert.Equal([op], log.Operations);
    }

    [Fact]
    public void Statements_are_one_line_and_counted()
    {
        var op = new OperationLog().Start("t", "c");
        op.Statement("DROP TABLE\n  users", TimeSpan.FromMilliseconds(12), 0);
        var entry = Assert.Single(op.Entries());
        Assert.Equal(LogKind.Statement, entry.Kind);
        Assert.Equal("DROP TABLE users", entry.Text);
        Assert.Equal(1, op.Statements);
    }

    [Fact]
    public void Long_error_and_info_text_is_capped()
    {
        var log = new OperationLog();
        var op = log.Start("t", "c");
        op.Error(new string('e', 10000));
        op.Add(LogKind.Info, new string('i', 10000));
        Assert.All(op.Entries(), e => Assert.True(e.Text.Length <= 501));
    }

    [Fact]
    public void OneLine_cuts_long_sql()
    {
        string text = LogOperation.OneLine(new string('x', 500));
        Assert.Equal(201, text.Length);
        Assert.EndsWith("…", text);
    }

    [Fact]
    public void OneLine_collapses_whitespace_runs_on_long_multiline_input()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 20000; i++) sb.Append("word").Append(i % 3 == 0 ? "\r\n\t  " : " \t").Append(' ');
        string input = sb.ToString();

        string text = LogOperation.OneLine(input);

        Assert.Equal(201, text.Length);
        Assert.EndsWith("…", text);
        Assert.DoesNotContain("  ", text);
        Assert.DoesNotContain('\n', text);
        Assert.DoesNotContain('\t', text);
        Assert.StartsWith("word word word word", text);
        Assert.Equal("word word", LogOperation.OneLine(" \r\n word \t\t word \n\n "));
    }

    [Fact]
    public void OneLine_does_not_leave_a_lone_high_surrogate_at_the_cut()
    {
        // 199 chars then a surrogate pair: the kept 200 chars would end in a high surrogate.
        string input = new string('x', 199) + "\U0001F600" + "tail";

        string text = LogOperation.OneLine(input, 200);

        Assert.Equal(199 + "…".Length, text.Length);
        Assert.False(char.IsHighSurrogate(text[^2]));
        Assert.EndsWith("…", text);
    }

    [Fact]
    public void Old_entries_are_trimmed_but_errors_are_kept()
    {
        var op = new OperationLog().Start("import", "c");
        op.Error("first failure");
        for (int i = 0; i < OperationLog.MaxEntries + 1500; i++) op.Statement($"INSERT {i}", TimeSpan.Zero, 1);
        var entries = op.Entries();
        Assert.True(entries.Length <= OperationLog.MaxEntries + 1);
        Assert.Equal("first failure", entries[0].Text);
        Assert.Equal($"INSERT {OperationLog.MaxEntries + 1499}", entries[^1].Text);
        Assert.Equal(OperationLog.MaxEntries + 1500 - (entries.Length - 1), op.Trimmed);
        Assert.Equal(1, op.Errors);
    }

    [Fact]
    public void Errors_beyond_the_limit_are_counted_but_dropped()
    {
        var op = new OperationLog().Start("import", "c");
        for (int i = 0; i < OperationLog.MaxErrors + 10; i++) op.Error($"e{i}");
        Assert.Equal(OperationLog.MaxErrors + 10, op.Errors);
        Assert.Equal(OperationLog.MaxErrors, op.Entries().Length);
        Assert.Equal(10, op.Trimmed);
    }

    [Fact]
    public void Finish_sets_state_summary_and_bumps_version()
    {
        var op = new OperationLog().Start("t", "c");
        int before = op.Version;
        op.Finish(OperationState.Succeeded, "done");
        Assert.Equal(OperationState.Succeeded, op.State);
        Assert.Equal("done", op.Summary);
        Assert.True(op.Version > before);
        Assert.Null(op.Stop);
    }

    [Fact]
    public void Report_after_Finish_does_not_change_Progress_or_Summary()
    {
        var op = new OperationLog().Start("t", "c");
        op.Finish(OperationState.Succeeded, "done");
        int version = op.Version;
        op.Report(0.5, "half way");
        Assert.Null(op.Progress);
        Assert.Equal("done", op.Summary);
        Assert.Equal(version, op.Version);
    }

    [Fact]
    public void Second_Finish_does_not_change_State()
    {
        var op = new OperationLog().Start("t", "c");
        op.Finish(OperationState.Succeeded, "first");
        op.Finish(OperationState.Failed, "second");
        Assert.Equal(OperationState.Succeeded, op.State);
        Assert.Equal("first", op.Summary);
    }

    [Fact]
    public void Error_with_sql_stores_the_sql_text_in_the_entry()
    {
        var op = new OperationLog().Start("t", "c");
        op.Error("syntax error", "SELECT\n   *  FROM users");
        var entry = Assert.Single(op.Entries());
        Assert.Equal(LogKind.Error, entry.Kind);
        Assert.Equal("syntax error · SELECT * FROM users", entry.Text);
        Assert.Equal(1, op.Errors);
    }

    [Fact]
    public void Finish_clears_Stop()
    {
        var op = new OperationLog().Start("t", "c");
        op.Stop = () => { };
        op.Finish(OperationState.Cancelled);
        Assert.Null(op.Stop);
    }

    [Fact]
    public void ClearFinished_keeps_running_operations_and_cap_holds()
    {
        var log = new OperationLog();
        var done = log.Start("a", "c"); done.Finish(OperationState.Succeeded);
        var running = log.Start("b", "c");
        log.ClearFinished();
        Assert.Equal([running], log.Operations);
        for (int i = 0; i < OperationLog.MaxOperations + 5; i++) log.Start("x", "c").Finish(OperationState.Succeeded);
        Assert.Equal(OperationLog.MaxOperations, log.Operations.Count);
        Assert.Contains(running, log.Operations);
    }

    [Fact]
    public async Task Concurrent_writes_do_not_lose_counts()
    {
        var op = new OperationLog().Start("t", "c");
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 1000; i++) op.Statement("x", TimeSpan.Zero, 1);
        })));
        Assert.Equal(4000, op.Statements);
    }

    [Fact]
    public void Entries_get_increasing_sequence_numbers_and_can_be_read_incrementally()
    {
        var op = new OperationLog().Start("import", "c");
        op.Statement("A", TimeSpan.Zero, 1);
        op.Add(LogKind.Info, "B");
        long seen = op.LastSeq;
        op.Error("C");
        op.Statement("D", TimeSpan.Zero, null);
        var all = op.Entries();
        Assert.Equal(all.Select(e => e.Seq).Order(), all.Select(e => e.Seq));
        Assert.Equal(["C", "D"], op.EntriesAfter(seen).Select(e => e.Text));
        Assert.Empty(op.EntriesAfter(op.LastSeq));
        Assert.Equal(4, op.EntriesAfter(0).Length);
    }

    [Fact]
    public void Trimming_counts_resets()
    {
        var op = new OperationLog().Start("import", "c");
        for (int i = 0; i < OperationLog.MaxEntries; i++) op.Statement("x", TimeSpan.Zero, 1);
        Assert.Equal(0, op.Resets);
        op.Statement("x", TimeSpan.Zero, 1);
        Assert.Equal(1, op.Resets);
        Assert.True(op.EntriesAfter(0).Length <= OperationLog.MaxEntries);
    }

    [Fact]
    public void Title_and_summary_are_capped()
    {
        var op = new OperationLog().Start(new string('t', 1000), "c");
        Assert.True(op.Title.Length <= 201);
        op.Report(0.5, new string('s', 5000));
        Assert.True(op.Summary!.Length <= 501);
        op.Finish(OperationState.Failed, "line one\nline two " + new string('f', 5000));
        Assert.DoesNotContain('\n', op.Summary);
        Assert.True(op.Summary.Length <= 501);
    }
}
