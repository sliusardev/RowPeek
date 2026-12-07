using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class LogPanelTests
{
    [AvaloniaFact]
    public void Starting_an_operation_opens_and_selects_it()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        using var ui = new Ui();
        ui.Window.Content = panel;
        if (panel.IsOpen) panel.toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.False(panel.IsOpen);
        var op = log.Start("Drop table users", "local");
        op.Statement("DROP TABLE users", TimeSpan.FromMilliseconds(3), 0);
        Dispatcher.UIThread.RunJobs();
        panel.Refresh();
        Assert.True(panel.IsOpen);
        Assert.Same(op, panel.operations.SelectedItem);
        Assert.Single(panel.entries.ItemsSource!.Cast<object>());
    }

    [AvaloniaFact]
    public void The_toggle_says_what_a_click_does()
    {
        var panel = new LogPanel(new OperationLog());
        if (panel.IsOpen) panel.toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Lang.T("Show the log"), ToolTip.GetTip(panel.toggle));
        panel.toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(panel.IsOpen);
        Assert.Equal(Lang.T("Hide the log"), ToolTip.GetTip(panel.toggle));
    }

    [AvaloniaFact]
    public void Trimmed_entries_show_a_marker_row()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        var op = log.Start("import", "c");
        for (int i = 0; i < OperationLog.MaxEntries + 10; i++) op.Statement("x", TimeSpan.Zero, 1);
        panel.Refresh();
        var first = Assert.IsType<LogEntry>(panel.entries.ItemsSource!.Cast<object>().First());
        Assert.Equal(LogKind.Info, first.Kind);
        Assert.Contains(op.Trimmed.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo(Lang.Current)), first.Text);
    }

    [AvaloniaFact]
    public void Stop_is_enabled_only_for_a_running_operation_and_calls_it()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        bool stopped = false;
        var op = log.Start("import", "c");
        op.Stop = () => stopped = true;
        panel.Refresh();
        Assert.True(panel.stop.IsEnabled);
        panel.stop.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(stopped);
        op.Finish(OperationState.Cancelled);
        panel.Refresh();
        Assert.False(panel.stop.IsEnabled);
    }

    [AvaloniaFact]
    public async Task Run_logs_success_and_failure_in_the_main_window()
    {
        var window = new MainWindow();
        window.Show();
        var s = window.AddSession(MainWindowTests.FileDatabase());
        await window.Connect(s);
        await window.Run(s, "ok", (op, _) => { op.Add(LogKind.Info, "hello"); return Task.CompletedTask; });
        await window.Run(s, "bad", (_, _) => throw new InvalidOperationException("boom"));
        var ops = window.log.Operations;
        Assert.Equal(OperationState.Succeeded, ops[^2].State);
        Assert.Equal(OperationState.Failed, ops[^1].State);
        Assert.Contains(ops[^1].Entries(), e => e.Kind == LogKind.Error && e.Text.Contains("boom"));
        Assert.True(window.logPanel.IsOpen);
        window.Close();
    }

    [Fact]
    public void A_NaN_log_height_in_the_settings_file_falls_back_to_220()
    {
        string path = Path.Combine(AppPaths.DataDirectory, "log-height.txt");
        try
        {
            File.WriteAllText(path, "NaN");
            Assert.Equal(220, UiSettings.LoadLogHeight());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SaveLog_clamps_the_height_to_2000()
    {
        bool openBefore = UiSettings.LogOpen;
        double heightBefore = UiSettings.LogHeight;
        try
        {
            UiSettings.SaveLog(true, 5000);
            Assert.Equal(2000, UiSettings.LogHeight);
            Assert.Equal("2000", File.ReadAllText(Path.Combine(AppPaths.DataDirectory, "log-height.txt")).Trim());
        }
        finally { UiSettings.SaveLog(openBefore, heightBefore); }
    }

    [AvaloniaFact]
    public void New_entries_are_appended_to_the_same_list()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        var op = log.Start("import", "c");
        op.Statement("A", TimeSpan.Zero, 1);
        panel.Refresh();
        var source = panel.entries.ItemsSource;
        op.Statement("B", TimeSpan.Zero, 1);
        op.Report(0.5, "half");
        panel.Refresh();
        Assert.Same(source, panel.entries.ItemsSource);
        Assert.Equal(["A", "B"], panel.entries.ItemsSource!.Cast<LogEntry>().Select(e => e.Text));
    }

    [AvaloniaFact]
    public void Trimming_or_another_operation_rebuilds_the_list()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        var op = log.Start("import", "c");
        op.Statement("A", TimeSpan.Zero, 1);
        panel.Refresh();
        var source = panel.entries.ItemsSource;
        for (int i = 0; i < OperationLog.MaxEntries; i++) op.Statement("x", TimeSpan.Zero, 1);
        panel.Refresh();
        Assert.NotSame(source, panel.entries.ItemsSource);
        Assert.Equal(LogKind.Info, panel.entries.ItemsSource!.Cast<LogEntry>().First().Kind);

        var other = log.Start("export", "c");
        other.Add(LogKind.Info, "only");
        panel.Open(other);
        Assert.Equal(["only"], panel.entries.ItemsSource!.Cast<LogEntry>().Select(e => e.Text));
    }

    [AvaloniaFact]
    public void The_list_follows_the_tail_only_when_scrolled_to_the_bottom()
    {
        var log = new OperationLog();
        var panel = new LogPanel(log);
        using var ui = new Ui();
        ui.Window.Content = panel;
        panel.Open(null);
        var op = log.Start("import", "c");
        for (int i = 0; i < 200; i++) op.Statement($"S{i}", TimeSpan.Zero, 1);
        panel.Refresh();
        ui.Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        ui.Window.UpdateLayout();
        Assert.True(panel.AtBottom());

        var viewer = panel.entries.GetVisualDescendants().OfType<ScrollViewer>().First();
        viewer.Offset = new Avalonia.Vector(0, 0);
        ui.Window.UpdateLayout();
        Assert.False(panel.AtBottom());
        op.Statement("late", TimeSpan.Zero, 1);
        panel.Refresh();
        ui.Window.UpdateLayout();
        Assert.Equal(0, viewer.Offset.Y);
    }
}
