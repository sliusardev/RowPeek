using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace RowPeek;

/// <summary>
/// <c>RowPeek --self-check [report file]</c>: checks what a clean machine must provide, with no one at the screen.
/// The window renders, SQLite's native library runs SQL, the drivers, translations and icon load. The release
/// workflow runs it on fresh Windows and Linux systems. Exit code 0 when every check passes, 1 when one fails.
/// User data is never touched: the check works in its own temporary data folder.
/// </summary>
internal static class SelfCheck
{
    public const string Flag = "--self-check";

    internal sealed record Result(string Name, bool Ok, string Detail);

    public static bool Requested(IReadOnlyList<string>? args) => args?.Contains(Flag) == true;

    /// The report file named after the flag, or null to print the report.
    public static string? ReportPath(IReadOnlyList<string> args)
    {
        int at = args.ToList().IndexOf(Flag);
        return at >= 0 && at + 1 < args.Count && !args[at + 1].StartsWith("--") ? args[at + 1] : null;
    }

    /// Called before anything reads settings: the check gets an empty data folder of its own.
    public static string Isolate()
    {
        var folder = Path.Combine(Path.GetTempPath(), "rowpeek-self-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable("ROWPEEK_DATA_DIR", folder);
        return folder;
    }

    public static async Task<List<Result>> Run(Window window)
    {
        var results = new List<Result>();
        async Task Check(string name, Func<Task<string>> check)
        {
            try { results.Add(new(name, true, await check())); }
            catch (Exception ex) { results.Add(new(name, false, ex.GetBaseException().Message)); }
        }
        await Check("runtime", () => Task.FromResult(
            $"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.RuntimeIdentifier}, {RuntimeInformation.OSDescription}"));
        await Check("window", () => Task.FromResult(Render(window)));
        await Check("sqlite", Sqlite);
        await Check("drivers", () => Task.FromResult(Drivers()));
        await Check("translations", () => Task.FromResult(Translations()));
        await Check("icon", () =>
        {
            using var icon = AssetLoader.Open(new Uri("avares://RowPeek/Assets/rowpeek.ico"));
            return Task.FromResult($"{icon.Length} bytes");
        });
        // A machine without a password store still works (passwords are asked each session), so this only reports.
        results.Add(new("passwords", true, Secrets.Store?.Name ?? "no system store: passwords are asked each session"));
        return results;
    }

    /// Draws the window off screen and checks something was drawn: Skia and the fonts work.
    private static string Render(Window window)
    {
        var size = new PixelSize(Math.Max(1, (int)window.Bounds.Width), Math.Max(1, (int)window.Bounds.Height));
        if (size.Width < 100 || size.Height < 100) throw new InvalidOperationException($"the window is {size.Width}x{size.Height}");
        using var bitmap = new RenderTargetBitmap(size);
        bitmap.Render(window);
        int stride = size.Width * 4;
        var buffer = Marshal.AllocHGlobal(stride * size.Height);
        try
        {
            bitmap.CopyPixels(new PixelRect(size), buffer, stride * size.Height, stride);
            var pixels = new int[size.Width * size.Height];
            Marshal.Copy(buffer, pixels, 0, pixels.Length);
            int colours = pixels.Distinct().Take(3).Count();
            if (colours < 3) throw new InvalidOperationException("the window rendered blank");
            return $"{size.Width}x{size.Height}";
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static async Task<string> Sqlite()
    {
        string file = Path.Combine(AppPaths.DataDirectory, "check.db");
        File.WriteAllBytes(file, []);
        var profile = new Profile(Guid.NewGuid(), "check", Engine.SQLite, "", 0, "", file, false);
        try
        {
            await using var db = profile.CreateConnection();
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT); INSERT INTO t(name) VALUES ('ok'); SELECT sqlite_version() || ' ' || name FROM t";
            return "SQLite " + await cmd.ExecuteScalarAsync();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    /// The server drivers and SSH load and build their connection settings; nothing connects.
    private static string Drivers()
    {
        var names = new List<string>();
        foreach (var engine in new[] { Engine.PostgreSQL, Engine.MySQL })
        {
            var profile = new Profile(Guid.NewGuid(), "check", engine, "127.0.0.1", engine == Engine.MySQL ? 3306 : 5432, "u", "d", false);
            using var db = profile.CreateConnection();
            names.Add(db.GetType().Assembly.GetName() is var a ? $"{a.Name} {a.Version}" : "");
        }
        var ssh = typeof(Renci.SshNet.SshClient).Assembly.GetName();
        names.Add($"{ssh.Name} {ssh.Version}");
        return string.Join(", ", names);
    }

    private static string Translations()
    {
        var found = new List<string>();
        foreach (var (code, _) in Lang.Languages.Where(l => l.Code != "en"))
        {
            using var file = typeof(Lang).Assembly.GetManifestResourceStream($"RowPeek.Locales.{code}.json")
                ?? throw new InvalidOperationException($"{code}.json is missing");
            var messages = JsonSerializer.Deserialize<Dictionary<string, string>>(file) ?? [];
            if (messages.Count == 0) throw new InvalidOperationException($"{code}.json is empty");
            found.Add($"{code} {messages.Count}");
        }
        return string.Join(", ", found);
    }

    public static string Format(IEnumerable<Result> results) =>
        string.Join(Environment.NewLine, results.Select(r => $"{(r.Ok ? "ok  " : "FAIL")} {r.Name}: {r.Detail}")) + Environment.NewLine;

    /// Writes the report and returns the exit code.
    public static int Report(IReadOnlyList<Result> results, string? path)
    {
        string text = Format(results);
        if (path != null) File.WriteAllText(path, text);
        else Console.Out.Write(text);
        return results.All(r => r.Ok) ? 0 : 1;
    }
}
