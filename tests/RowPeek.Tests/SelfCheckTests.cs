using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// `RowPeek --self-check`, which the release workflow runs on clean Windows and Linux machines.
public class SelfCheckTests
{
    [AvaloniaFact]
    public async Task EveryCheckPassesOnTheMainWindow()
    {
        var w = new MainWindow { Width = 1280, Height = 800 };
        w.Show();
        Dispatcher.UIThread.RunJobs();

        var results = await SelfCheck.Run(w);

        Assert.Equal(["runtime", "window", "sqlite", "drivers", "translations", "icon", "passwords"], results.Select(r => r.Name));
        Assert.All(results, r => Assert.True(r.Ok, $"{r.Name}: {r.Detail}"));
        Assert.Equal("1280x800", results.Single(r => r.Name == "window").Detail);
        Assert.StartsWith("SQLite 3.", results.Single(r => r.Name == "sqlite").Detail);
        string drivers = results.Single(r => r.Name == "drivers").Detail;
        Assert.Contains("Npgsql", drivers);
        Assert.Contains("MySqlConnector", drivers);
        Assert.Contains("Renci.SshNet", drivers);
        Assert.StartsWith("uk ", results.Single(r => r.Name == "translations").Detail);
        Assert.Equal(Secrets.Store?.Name ?? "no system store: passwords are asked each session", results.Single(r => r.Name == "passwords").Detail);
        Assert.False(File.Exists(Path.Combine(AppPaths.DataDirectory, "check.db")));
        w.Close();
    }

    [AvaloniaFact]
    public async Task ABlankOrTinyWindowFailsTheWindowCheck()
    {
        var blank = new Window { Width = 400, Height = 300 };
        blank.Show();
        Dispatcher.UIThread.RunJobs();
        var window = (await SelfCheck.Run(blank)).Single(r => r.Name == "window");
        Assert.False(window.Ok);
        Assert.Equal("the window rendered blank", window.Detail);
        blank.Close();

        var tiny = new Window { Width = 50, Height = 300, Content = new TextBlock { Text = "RowPeek" } };
        tiny.Show();
        Dispatcher.UIThread.RunJobs();
        window = (await SelfCheck.Run(tiny)).Single(r => r.Name == "window");
        Assert.False(window.Ok);
        Assert.Equal("the window is 50x300", window.Detail);
        tiny.Close();
    }

    [Theory]
    [InlineData(new string[0], false, null)]
    [InlineData(new[] { "--self-check" }, true, null)]
    [InlineData(new[] { "--self-check", "report.txt" }, true, "report.txt")]
    [InlineData(new[] { "--self-check", "--verbose" }, true, null)]
    [InlineData(new[] { "report.txt", "--self-check" }, true, null)]
    [InlineData(new[] { "report.txt" }, false, null)]
    public void ReadsTheFlagAndTheReportFile(string[] args, bool requested, string? report)
    {
        Assert.Equal(requested, SelfCheck.Requested(args));
        Assert.Equal(report, SelfCheck.ReportPath(args));
    }

    [Fact]
    public void NoArgumentsIsNotASelfCheck() => Assert.False(SelfCheck.Requested(null));

    [Fact]
    public void TheReportListsEveryCheckAndTheExitCodeSaysWhetherAllPassed()
    {
        string file = Path.Combine(AppPaths.DataDirectory, "self-check-report.txt");
        try
        {
            SelfCheck.Result ok = new("sqlite", true, "SQLite 3.53.4 ok"), failed = new("window", false, "the window rendered blank");

            Assert.Equal(0, SelfCheck.Report([ok], file));
            Assert.Equal("ok   sqlite: SQLite 3.53.4 ok" + Environment.NewLine, File.ReadAllText(file));

            Assert.Equal(1, SelfCheck.Report([ok, failed], file));
            Assert.Equal(["ok   sqlite: SQLite 3.53.4 ok", "FAIL window: the window rendered blank"], File.ReadAllLines(file));
        }
        finally { File.Delete(file); }
    }
}
