using Xunit;

namespace RowPeek.Tests;

public class QueryPlanTests
{
    internal static string Fixture(string name) => File.ReadAllText(Path.Combine(TestApp.RepoRoot, "tests", "RowPeek.Tests", "Fixtures", "plans", name));

    [Fact]
    public void Nested_plans_keep_metrics_and_warnings()
    {
        var pg = QueryPlan.FromPostgresJson(Fixture("pg.json"));
        Assert.True(pg.Children[0].FullScan);
        Assert.Equal(10d, pg.Children[0].ErrorFactor);
        Assert.Contains("items_pk", pg.Children[1].Children.Single().Operation);
        var my = QueryPlan.FromMySqlJson(Fixture("mysql.json"));
        Assert.Equal(25d, my.TotalCost);
        Assert.True(my.Children[0].FullScan);
        Assert.False(my.Children[1].FullScan);
        var tree = QueryPlan.FromMySqlAnalyzeText(Fixture("mysql.txt"));
        Assert.Equal(5, tree.Children[1].Loops);
        Assert.Equal(0.4, tree.ActualMs);
        var lite = QueryPlan.FromSqlite(Fixture("sqlite.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var parts = line.Split('|');
            return (int.Parse(parts[0]), int.Parse(parts[1]), parts[2]);
        }));
        Assert.True(lite.Children[0].Children[0].FullScan);
        Assert.False(lite.Children[1].FullScan);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Selection_cannot_append_another_statement()
    {
        using var db = new Sqlite();
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueryPlan.Explain(db.Db, db.Profile, "SELECT 1; DELETE FROM stock", false, default));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void Copy_plan_is_an_icon_with_a_tooltip()
    {
        var tools = new PlanView().Children.OfType<Avalonia.Controls.StackPanel>().First();
        var copy = tools.Children.OfType<Avalonia.Controls.Button>().First();
        Assert.Contains("tool", copy.Classes);
        Assert.Equal(Lang.T("Copy plan"), Avalonia.Controls.ToolTip.GetTip(copy));
    }
}
