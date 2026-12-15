using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;

namespace RowPeek;

internal class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!SelfCheck.Requested(args)) return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        string folder = SelfCheck.Isolate();
        try { return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args); }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}

internal class App : Application
{
    public override void Initialize()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        Styles.Add(new FluentTheme());
        // Control themes live in application styles so the palette in application resources takes precedence.
        foreach (var source in new[] { "avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml", "avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml" })
            Styles.Add(new StyleInclude(new Uri("avares://RowPeek/")) { Source = new Uri(source) });
        // Typography and primary/danger buttons for the main window and every dialog window.
        Styles.Add(new StyleInclude(new Uri("avares://RowPeek/")) { Source = new Uri("avares://RowPeek/AppStyles.axaml") });
        AppTheme.Install(this);
    }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var main = new MainWindow();
            using var icon = AssetLoader.Open(new Uri("avares://RowPeek/Assets/rowpeek.ico"));
            main.Icon = new WindowIcon(icon);
            desktop.MainWindow = main;
            if (SelfCheck.Requested(desktop.Args))
            {
                string? report = SelfCheck.ReportPath(desktop.Args!);
                // A check that hangs (a missing display, a blocked driver) still ends with a report and an exit code.
                var watchdog = new Timer(_ =>
                {
                    SelfCheck.Report([new("finished", false, "timed out after 120 s")], report);
                    Environment.Exit(2);
                }, null, TimeSpan.FromSeconds(120), Timeout.InfiniteTimeSpan);
                main.Opened += async (_, _) =>
                {
                    await Task.Delay(500); // let the first layout and frame settle
                    var results = await SelfCheck.Run(main);
                    await watchdog.DisposeAsync();
                    desktop.Shutdown(SelfCheck.Report(results, report));
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
