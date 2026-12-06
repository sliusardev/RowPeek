using Avalonia.Headless.XUnit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public class ObjectDialogTests
{
    private static Profile P(Engine e) => new(Guid.NewGuid(), "p", e, "h", 1, "u", "db", false);

    [AvaloniaFact]
    public void Schema_dialog_previews_sql_and_needs_a_name()
    {
        var d = SchemaDialog.Create(P(Engine.MySQL));
        Assert.False(d.ok.IsEnabled);
        d.name.Text = "shop";
        Assert.True(d.ok.IsEnabled);
        Assert.Equal("CREATE DATABASE `shop` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci", d.preview.Text);
        d.charset!.SelectedItem = "latin1";
        Assert.Equal("CREATE DATABASE `shop` CHARACTER SET latin1", d.Sql);
    }

    [AvaloniaFact]
    public void Sqlite_schema_dialog_attaches_a_file()
    {
        var d = SchemaDialog.Create(P(Engine.SQLite));
        Assert.Null(d.charset);
        d.name.Text = "aux";
        Assert.False(d.ok.IsEnabled);
        d.file!.Text = @"C:\data\aux.db";
        Assert.Equal(@"ATTACH DATABASE 'C:\data\aux.db' AS ""aux""", d.Sql);
    }

    [AvaloniaFact]
    public void Dropping_a_non_empty_table_requires_typing_its_name()
    {
        var t = new TableName("public", "users");
        var d = new DropDialog(P(Engine.PostgreSQL), DropKind.DropTables, null, [t], [new DropTarget("users", new(true, 120))], []);
        Assert.Equal("users", d.Expected);
        Assert.False(d.ok.IsEnabled);
        d.confirm!.Text = "user";
        Assert.False(d.ok.IsEnabled);
        d.confirm.Text = "users";
        Assert.True(d.ok.IsEnabled);
        Assert.Equal(["DROP TABLE \"public\".\"users\""], d.Statements);
        d.option!.IsChecked = true;
        Assert.Equal(["DROP TABLE \"public\".\"users\" CASCADE"], d.Statements);
    }

    [AvaloniaFact]
    public void Empty_tables_need_no_typing_and_many_tables_use_the_count()
    {
        var a = new TableName("main", "a"); var b = new TableName("main", "b");
        var empty = new DropDialog(P(Engine.SQLite), DropKind.DropTables, null, [a], [new DropTarget("a", new(false, 0))], []);
        Assert.Null(empty.confirm);
        Assert.True(empty.ok.IsEnabled);
        var many = new DropDialog(P(Engine.SQLite), DropKind.TruncateTables, null, [a, b],
            [new DropTarget("a", new(true, 5)), new DropTarget("b", new(false, 0))], ["a"]);
        Assert.Equal("2", many.Expected);
        Assert.Null(many.option);
        Assert.Equal(["DELETE FROM \"main\".\"a\"", "DELETE FROM \"main\".\"b\""], many.Statements);
    }

    [AvaloniaFact]
    public void Dropping_a_schema_uses_its_name()
    {
        var d = new DropDialog(P(Engine.PostgreSQL), DropKind.DropSchema, "sales", [], [new DropTarget("sales", new(true, 4))], []);
        Assert.Equal("sales", d.Expected);
        d.option!.IsChecked = true;
        Assert.Equal(["DROP SCHEMA \"sales\" CASCADE"], d.Statements);
    }
}
