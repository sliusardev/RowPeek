using Xunit;

namespace RowPeek.Tests;

public class TableChangesTests
{
    [Fact]
    public void Plan_preserves_identifiers_null_keys_and_double_digit_parameters()
    {
        var profile = new Profile(Guid.NewGuid(), "", Engine.SQLite, "", 0, "", "", false);
        var columns = Enumerable.Range(0, 12).Select(i => $"@v{i}").ToArray();
        var row = new TableRow(columns.Select(_ => new TableCell(DBNull.Value, () => { })).ToArray(), false);
        for (int i = 0; i < columns.Length; i++) row[i].Set($"literal @v{i}");
        var plan = new TableChanges(profile, new("main", "@v1"), columns, columns.Select(_ => typeof(string)).ToArray(),
            columns, columns.Select(_ => (Func<object, string>)TableSql.Format).ToArray(), [0, 1]);
        var update = Assert.Single(plan.Plan([row]));
        Assert.Contains("\"@v10\" = @v10", update.Sql);
        Assert.Contains("\"@v0\" IS NULL AND \"@v1\" IS NULL", update.Sql);
        string sql = plan.Preview([row]).Full;
        Assert.Contains("UPDATE \"main\".\"@v1\"", sql);
        Assert.Contains("\"@v10\" = 'literal @v10'", sql);
        row[0].Set(new string('я', 600000));
        var large = plan.Preview([row]);
        Assert.StartsWith("--", large.Display);
        Assert.Contains(row[0].Value!, large.Full);
    }
}
