using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

/// Connection and console query timeouts, and extra driver parameters, from the Advanced part of the connection dialog.
public class ConnectionOptionsTests
{
    private static Profile Network(Engine engine) =>
        new(Guid.NewGuid(), "p", engine, "db.example", engine == Engine.MySQL ? 3306 : 5432, "user", "app", false) { Password = "secret" };

    [Fact]
    public void Old_profiles_get_the_default_timeouts_and_new_ones_keep_theirs()
    {
        var legacy = JsonSerializer.Deserialize<Profile>("""{"Id":"6f1c1b8e-6f43-4f7e-9f8f-1f2e3d4c5b6a","Name":"old","Engine":0,"Host":"h","Port":3306,"User":"u","Database":"d","Remote":true}""")!;
        Assert.Equal(15, legacy.ConnectTimeout);
        Assert.Equal(0, legacy.QueryTimeout);
        Assert.Null(legacy.DriverParameters);

        var profile = Network(Engine.PostgreSQL) with
        {
            ConnectTimeout = 7, QueryTimeout = 120, DriverParameters = new Dictionary<string, string> { ["Application Name"] = "rp" }
        };
        var back = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(profile))!;
        Assert.Equal(7, back.ConnectTimeout);
        Assert.Equal(120, back.QueryTimeout);
        Assert.Equal("rp", back.DriverParameters!["Application Name"]);
    }

    [Fact]
    public void The_connection_timeout_reaches_the_drivers()
    {
        Assert.Equal(15u, new MySqlConnectionStringBuilder(Network(Engine.MySQL).CreateConnection().ConnectionString).ConnectionTimeout);
        Assert.Equal(15, new NpgsqlConnectionStringBuilder(Network(Engine.PostgreSQL).CreateConnection().ConnectionString).Timeout);
        Assert.Equal(40u, new MySqlConnectionStringBuilder((Network(Engine.MySQL) with { ConnectTimeout = 40 }).CreateConnection().ConnectionString).ConnectionTimeout);
        Assert.Equal(40, new NpgsqlConnectionStringBuilder((Network(Engine.PostgreSQL) with { ConnectTimeout = 40 }).CreateConnection().ConnectionString).Timeout);
    }

    [Theory]
    [InlineData("MySQL", "Keepalive", "30", null)]
    [InlineData("MySQL", "bogus", "1", "know")]
    [InlineData("MySQL", "Keepalive", "often", "value")]
    [InlineData("MySQL", "Host", "evil", "RowPeek")]          // an alias of Server
    [InlineData("MySQL", "uid", "root", "RowPeek")]            // an alias of User ID
    [InlineData("MySQL", "pwd", "x", "RowPeek")]
    [InlineData("MySQL", "Use Affected Rows", "true", "RowPeek")]
    [InlineData("PostgreSQL", "Application Name", "rp", null)]
    [InlineData("PostgreSQL", "Search Path", "app,public", null)]
    [InlineData("PostgreSQL", "Server", "evil", "RowPeek")]
    [InlineData("PostgreSQL", "User Id", "evil", "RowPeek")]
    [InlineData("PostgreSQL", "Options", "-c default_transaction_read_only=off", "RowPeek")]
    [InlineData("PostgreSQL", "SslMode", "Disable", "RowPeek")]
    [InlineData("PostgreSQL", "Keepalive", "often", "value")]
    [InlineData("PostgreSQL", "Nonsense", "1", "know")]
    [InlineData("SQLite", "Foreign Keys", "True", null)]
    [InlineData("SQLite", "Cache", "Shared", null)]
    [InlineData("SQLite", "Filename", "other.db", "RowPeek")] // an alias of Data Source
    [InlineData("SQLite", "Mode", "ReadWrite", "RowPeek")]
    [InlineData("SQLite", "Nonsense", "1", "know")]
    public void Each_parameter_is_checked_against_the_driver(string engine, string key, string value, string? problem)
    {
        string? found = DriverParameters.Problem(Enum.Parse<Engine>(engine), key, value);
        if (problem == null) Assert.Null(found);
        else Assert.Contains(problem, found);
    }

    [Fact]
    public void Parsing_skips_blank_lines_and_comments_and_reports_the_rest()
    {
        var (values, problems) = DriverParameters.Parse(Engine.PostgreSQL, "Application Name = rp\r\n\n# note\nno equals sign\nHost=evil\n");
        Assert.Equal("rp", Assert.Single(values).Value);
        Assert.Equal(2, problems.Count);
        Assert.Contains("key=value", problems[0]);
        Assert.Equal("Application Name=rp", DriverParameters.Format(values));
    }

    [Fact]
    public void Parameters_reach_the_connection_string_but_reserved_ones_never_do()
    {
        // A profile file edited by hand may hold keys the dialog would refuse.
        var wanted = new Dictionary<string, string> { ["Application Name"] = "rp", ["Host"] = "evil", ["Password"] = "leak", ["Nonsense"] = "1" };
        var pg = new NpgsqlConnectionStringBuilder((Network(Engine.PostgreSQL) with { DriverParameters = wanted }).CreateConnection().ConnectionString);
        Assert.Equal("rp", pg.ApplicationName);
        Assert.Equal("db.example", pg.Host);
        Assert.Equal("secret", pg.Password);

        var my = new MySqlConnectionStringBuilder((Network(Engine.MySQL) with
        {
            DriverParameters = new Dictionary<string, string> { ["Keepalive"] = "30", ["Database"] = "other", ["Use Affected Rows"] = "true" }
        }).CreateConnection().ConnectionString);
        Assert.Equal(30u, my.Keepalive);
        Assert.Equal("app", my.Database);
        Assert.False(my.UseAffectedRows);

        var file = new Profile(Guid.NewGuid(), "f", Engine.SQLite, "", 0, "", "a.db", false, ReadOnly: true,
            DriverParameters: new Dictionary<string, string> { ["Foreign Keys"] = "True", ["Mode"] = "ReadWrite" });
        var sqlite = new SqliteConnectionStringBuilder(file.CreateConnection().ConnectionString);
        Assert.True(sqlite.ForeignKeys);
        Assert.Equal(SqliteOpenMode.ReadOnly, sqlite.Mode);
    }

    [AvaloniaFact]
    public void The_dialog_folds_the_options_away_until_they_are_used()
    {
        var plain = new ProfileDialog(Network(Engine.MySQL));
        Assert.False(plain.advanced.IsVisible);
        Assert.Equal("15", plain.connectTimeout.Text);
        Assert.Equal("0", plain.queryTimeout.Text);
        var read = plain.Read(true)!;
        Assert.Equal((15, 0), (read.ConnectTimeout, read.QueryTimeout));
        Assert.Null(read.DriverParameters);

        var used = new ProfileDialog(Network(Engine.PostgreSQL) with { QueryTimeout = 30 });
        Assert.True(used.advanced.IsVisible);
        Assert.Equal("30", used.queryTimeout.Text);
    }

    [AvaloniaFact]
    public void The_dialog_returns_the_options_and_marks_bad_parameters_red()
    {
        var d = new ProfileDialog(Network(Engine.PostgreSQL));
        d.connectTimeout.Text = "5";
        d.queryTimeout.Text = "60";
        d.parameters.Text = "Application Name=rp\nSearch Path=app";
        Assert.False(d.parameterProblems.IsVisible);
        var p = d.Read(true)!;
        Assert.Equal((5, 60), (p.ConnectTimeout, p.QueryTimeout));
        Assert.Equal("rp", p.DriverParameters!["Application Name"]);
        Assert.Equal("app", p.DriverParameters["Search Path"]);

        d.parameters.Text = "Application Name=rp\nbogus=1\nHost=evil";
        Assert.True(d.parameterProblems.IsVisible);
        Assert.Contains("bogus", d.parameterProblems.Text);
        Assert.Contains("Host", d.parameterProblems.Text);
        Assert.Null(d.Read(true));

        d.parameters.Text = "";
        d.queryTimeout.Text = "-1";
        Assert.Null(d.Read(true));
        d.queryTimeout.Text = "0";
        d.connectTimeout.Text = "0";
        Assert.Null(d.Read(true));
        d.connectTimeout.Text = "15";
        Assert.NotNull(d.Read(true));
    }

    [AvaloniaFact]
    public void A_key_the_new_engine_does_not_know_turns_red_when_the_engine_changes()
    {
        var d = new ProfileDialog(Network(Engine.PostgreSQL));
        d.parameters.Text = "Search Path=app";
        Assert.False(d.parameterProblems.IsVisible);
        // MySQL has no search path.
        var engine = d.GetLogicalDescendants().OfType<ComboBox>().Single(c => c.SelectedItem is Engine);
        engine.SelectedItem = Engine.MySQL;
        Assert.True(d.parameterProblems.IsVisible);
        Assert.Contains("Search Path", d.parameterProblems.Text);
    }

    internal static async Task<(Exception? Failure, OperationLog Log, TimeSpan Took)> RunConsole(Ui ui, Profile profile, DbConnection db, string sql)
    {
        var log = new OperationLog();
        var page = new ConsolePage(profile, db, null, ui.Work, log);
        ui.Window.Content = page;
        await ui.Idle();
        page.GetVisualDescendants().OfType<TextEditor>().Single().Text = sql;
        ui.Failure = null;
        var clock = Stopwatch.StartNew();
        await ui.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        return (ui.Failure, log, clock.Elapsed);
    }

    internal static async Task The_query_timeout_stops_a_long_query(Ui ui, Profile profile, DbConnection db, string slow)
    {
        var limited = profile with { QueryTimeout = 1 };
        limited.Password = profile.Password;
        var (failure, log, took) = await RunConsole(ui, limited, db, slow);
        Assert.IsType<TimeoutException>(failure);
        Assert.True(took < TimeSpan.FromSeconds(4), $"took {took}");
        var op = Assert.Single(log.Operations);
        Assert.Equal(OperationState.Failed, op.State);
        Assert.Contains(op.Entries(), e => e.Kind == LogKind.Error && e.Text.Contains("1 s"));

        // The connection is still usable, and a quick query is not affected by the timeout.
        var (after, _, _) = await RunConsole(ui, limited, db, "SELECT 1 AS ok");
        Assert.Null(after);
    }

    [AvaloniaFact]
    public async Task SQLite_console_query_stops_at_the_timeout()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        await The_query_timeout_stops_a_long_query(ui, f.Profile, f.Db,
            "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT count(*) FROM c");
    }

    [AvaloniaFact]
    public async Task Without_a_timeout_the_Stop_button_still_means_cancelled()
    {
        using var f = new Sqlite(); using var ui = new Ui();
        var (failure, log, _) = await RunConsole(ui, f.Profile, f.Db, "SELECT 1");
        Assert.Null(failure);
        Assert.Equal(OperationState.Succeeded, Assert.Single(log.Operations).State);
    }

    [AvaloniaFact]
    public async Task SQLite_driver_parameters_take_effect()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rowpeek-{Guid.NewGuid():N}.db");
        try
        {
            var profile = new Profile(Guid.NewGuid(), "f", Engine.SQLite, "", 0, "", path, false,
                DriverParameters: new Dictionary<string, string> { ["Foreign Keys"] = "True" });
            using (var create = new SqliteConnection($"Data Source={path}")) create.Open();
            using var db = profile.CreateConnection();
            await profile.Open(db, CancellationToken.None);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys";
            Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }
}
