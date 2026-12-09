using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using Xunit;

namespace RowPeek.Tests;

public class SafeModeTests
{
    [Theory, InlineData("SQLite"), InlineData("MySQL"), InlineData("PostgreSQL")]
    public void Preview_uses_top_level_predicates_and_respects_explicit_choices(string name)
    {
        var engine = Enum.Parse<Engine>(name);
        var profile = new Profile(Guid.NewGuid(), "prod", engine, "", 0, "", "", false, Tier: DeploymentTier.Production);
        string sql = "SELECT 1; WITH c AS (SELECT 1) UPDATE t SET a=(SELECT a FROM b WHERE b.id=1);";
        var request = Assert.IsType<SafeModeRequest>(SafeModeGate.Check(profile, sql, null));
        Assert.DoesNotContain("SELECT 1;", request.Sql);
        Assert.Contains("t", request.Warning);
        Assert.Null(SafeModeGate.Check(profile with { Safety = SafeMode.Off }, sql, null));
        Assert.Null(SafeModeGate.Check(profile with { ReadOnly = true }, sql, null));
        Assert.Null(SafeModeGate.Check(profile, "SELECT 1", null));
        Assert.NotNull(SafeModeGate.Check(profile with { Safety = SafeMode.ConfirmAll }, "SELECT 1", null));
        Assert.Null(SafeModeGate.Check(profile with { Safety = SafeMode.ConfirmAll }, "BEGIN; COMMIT;", null));
        Assert.Null(SafeModeGate.Check(profile, "DELETE FROM t WHERE a=0", null)!.Warning);
    }

    [AvaloniaFact]
    public async Task Enter_cancels_even_on_Run_and_alt_R_confirms()
    {
        using var ui = new Ui();
        async Task<bool?> Press(Key key, KeyModifiers modifiers)
        {
            var dialog = SqlPreviewDialog.Create("Run", "", new("UPDATE t SET n=1", null), "Run", true, "Production", false);
            var answer = dialog.ShowDialog<bool?>(ui.Window);
            await ui.Idle();
            var run = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == Lang.T("Run"));
            run.Focus();
            run.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers });
            return await answer.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.False(await Press(Key.Enter, KeyModifiers.None));
        Assert.True(await Press(Key.R, KeyModifiers.Alt));
    }

    [Fact]
    public void Legacy_profiles_and_explicit_off_round_trip()
    {
        var legacy = System.Text.Json.JsonSerializer.Deserialize<Profile>("""{"Name":"legacy"}""")!;
        Assert.Equal(DeploymentTier.None, legacy.Tier);
        Assert.Equal(SafeMode.Off, legacy.EffectiveSafety);
        var prod = legacy with { Tier = DeploymentTier.Production, Safety = SafeMode.Off };
        string json = System.Text.Json.JsonSerializer.Serialize(prod);
        Assert.Contains("\"Production\"", json);
        Assert.Equal(SafeMode.Off, System.Text.Json.JsonSerializer.Deserialize<Profile>(json)!.EffectiveSafety);
    }

    [AvaloniaFact]
    public async Task Production_forces_table_review_when_preview_is_off()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var page = await ui.Open(db.Profile with { Tier = DeploymentTier.Production }, db.Db, "main", "stock");
        bool original = UiSettings.PreviewChanges;
        try
        {
            UiSettings.SavePreviewChanges(false);
            page.Rows()[0][page.Column("title")].Set("draft");
            bool asked = false;
            page.ConfirmChanges = (_, _) => { asked = true; return Task.FromResult(false); };
            await page.Submit();
            Assert.True(asked);
            Assert.True(page.HasChanges);
            Assert.Equal("Alpha", db.Scalar("SELECT title FROM stock WHERE site=1"));
        }
        finally { UiSettings.SavePreviewChanges(original); }
    }

    [AvaloniaFact]
    public async Task Declining_console_write_records_only_cancelled_history()
    {
        using var db = new Sqlite(); using var ui = new Ui();
        var history = QueryHistoryTests.Fresh();
        var log = new OperationLog();
        var console = new ConsolePage(db.Profile with { Tier = DeploymentTier.Production }, db.Db, null, ui.Work, log,
            text: "DELETE FROM stock", history: history) { ConfirmRun = _ => Task.FromResult(false) };
        ui.Window.Content = console;
        await ui.Idle();
        await ui.Click(console.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("run")));
        await ui.Idle();
        Assert.Empty(log.Operations);
        Assert.Equal(QueryOutcome.Cancelled, Assert.Single(history.Load()).Outcome);
        Assert.Equal("3", db.Scalar("SELECT COUNT(*) FROM stock"));
    }
}
