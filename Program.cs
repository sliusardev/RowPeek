using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Themes.Fluent;

namespace RowPeek;

internal class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--check-herd"])
        {
            foreach (bool mysql in new[] { true, false })
            {
                var profile = new Profile(Guid.NewGuid(), "Herd", mysql ? Engine.MySQL : Engine.PostgreSQL, "127.0.0.1", mysql ? 3306 : 5432,
                    mysql ? "root" : "postgres", mysql ? "" : "postgres", false);
                using var db = profile.CreateConnection();
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT 1";
                if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                    return 1;
                command.CommandText = profile.TablesQuery;
                using var tables = command.ExecuteReader();
                int count = 0;
                while (tables.Read()) count++;
                Console.WriteLine($"{db.GetType().Name}: SELECT 1 OK, tables: {count}");
            }
            return 0;
        }
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}

internal class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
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
