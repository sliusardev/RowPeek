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
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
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
        }
        base.OnFrameworkInitializationCompleted();
    }
}
