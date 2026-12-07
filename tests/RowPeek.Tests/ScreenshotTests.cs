using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// Renders the main window to TestResults/screens for visual review (dark and light).
public class ScreenshotTests
{
    [AvaloniaFact]
    public async Task Render_main_window()
    {
        string dir = Path.Combine(TestApp.RepoRoot, "TestResults", "screens");
        Directory.CreateDirectory(dir);
        var window = new MainWindow { Width = 1600, Height = 900 };
        window.Show();
        var s = window.AddSession(MainWindowTests.FileDatabase("localhost"));
        window.AddSession(new Profile(Guid.NewGuid(), "prod-replica", Engine.PostgreSQL, "10.0.4.12", 5432, "postgres", "crm", true));
        window.AddSession(new Profile(Guid.NewGuid(), "legacy-shop", Engine.MySQL, "127.0.0.1", 3306, "root", "shop", false));
        await window.Connect(s);
        await window.OpenTable(s, new TableName("main", "posts"));
        await window.OpenTable(s, new TableName("main", "users"));
        ((DataPage)window.tabs.SelectedContent!).Rows()[0][1].Set("Grace");
        window.current = s;
        await window.Run(s, "Drop tables: archive", (op, _) =>
        {
            op.Statement("DROP TABLE \"main\".\"archive\"", TimeSpan.FromMilliseconds(4), 0);
            op.Add(LogKind.Success, Lang.T("Done"));
            return Task.CompletedTask;
        });
        await window.Run(s, "SQL console", (op, _) => throw new InvalidOperationException("no such table: nope"));
        window.logPanel.Open(null);
        Dispatcher.UIThread.RunJobs();
        window.logPanel.Refresh();
        foreach (var (variant, name) in new[] { (ThemeVariant.Dark, "dark"), (ThemeVariant.Light, "light") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Capture(window).Save(Path.Combine(dir, $"main-{name}.png"));
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        ((DataPage)window.tabs.SelectedContent!).undo.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        window.Close();
    }

    /// The headless renderer may not have produced a frame yet (null); tick again a few times before giving up.
    internal static Avalonia.Media.Imaging.WriteableBitmap Capture(Window window)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (window.CaptureRenderedFrame() is { } frame) return frame;
        }
        throw new InvalidOperationException("The headless renderer produced no frame.");
    }
}
