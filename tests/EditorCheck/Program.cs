using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using RowPeek;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var setup = db.CreateCommand();
        setup.CommandText = """
            CREATE TABLE stock(site INTEGER,sku INTEGER,title TEXT,PRIMARY KEY(site,sku));
            INSERT INTO stock VALUES(1,1,'Alpha'),(2,1,'Bravo'),(3,2,'Charlie');
            CREATE TABLE audit(message TEXT);
            INSERT INTO audit VALUES('Entry');
            """;
        setup.ExecuteNonQuery();
        var profile = new Profile(Guid.NewGuid(), "Fixture", Engine.SQLite, "", 0, "", ":memory:", false);
        var window = new MainWindow();
        window.Show();
        var host = window.FindControl<ContentControl>("documents")!;
        window.FindControl<TextBlock>("hint")!.IsVisible = false;
        Exception? failure = null;
        var page = new DataPage(profile, db, new TableName("main","stock"), async job =>
        {
            try { await job(CancellationToken.None); } catch(Exception e) { failure = e; }
        });
        host.Content = page;
        page.Load(0, CancellationToken.None).GetAwaiter().GetResult();
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        Layout();
        var grid = page.GetVisualDescendants().OfType<DataGrid>().Single();
        List<TableCell[]> Rows() => grid.ItemsSource.Cast<TableCell[]>().ToList();
        void Assert(bool value, string message) { if (!value) throw new Exception(message); }
        void Click(Button b)
        {
            Assert(b.IsEffectivelyEnabled, "Button is disabled: " + b.Content);
            b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout();
        }
        void Action(string key)
        {
            string label = Lang.T(key);
            var button = page.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(ToolTip.GetTip(b), label))
                ?? page.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content, label));
            Click(button);
        }
        string Stored(int site)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT title FROM stock WHERE site="+site;
            return cmd.ExecuteScalar() is string s ? s : "<NULL>";
        }
        var boxes = page.GetVisualDescendants().OfType<TextBox>().ToList();
        var filter = boxes.Single(t => Equals(t.Watermark, "id > 10"));
        var orderBy = boxes.Single(t => Equals(t.Watermark, "id DESC"));
        filter.Text = "sku = 1 AND title LIKE '%a%'";
        orderBy.Text = "site DESC";
        Action("Apply");
        Assert((long)Rows()[0][0].Original==2,"ORDER BY DESC");
        orderBy.Text = "site ASC";
        Action("Apply");
        Assert((long)Rows()[0][0].Original==1,"ORDER BY ASC");
        Assert(Rows().Count==2,"Server filter");
        orderBy.Text = "bad ???";
        Action("Apply");
        Assert(failure!=null && Rows().Count==2,"Invalid ORDER BY preserves page");
        failure=null;
        orderBy.Text = "";
        Action("Apply");
        Click((Button)grid.Columns[0].Header!);
        Click((Button)grid.Columns[0].Header!);
        Assert((long)Rows()[0][0].Original==2,"Descending header sort");
        grid.SelectedItem=Rows()[0]; grid.CurrentColumn=grid.Columns[2]; grid.Focus();
        Assert(grid.BeginEdit(),"Begin cell edit");
        Layout();
        var editor=grid.GetVisualDescendants().OfType<TextBox>().Single(t=>t.IsEffectivelyVisible);
        editor.Text="BETA";
        grid.CommitEdit(); Layout();
        Assert(page.HasChanges && Stored(2)=="Bravo","Inline edit is staged");
        Action("Discard");
        Assert(!page.HasChanges && Rows()[0][2].Text=="Bravo","Discard");
        Rows()[0][2].Set("Beta");
        Action("Save changes");
        Assert(failure==null && Stored(2)=="Beta" && Stored(1)=="Alpha","Save targets composite key");
        Rows()[0][2].Set("Two");
        Rows()[1][2].Set("One");
        setup.CommandText="UPDATE stock SET title='External' WHERE site=1";
        setup.ExecuteNonQuery(); Action("Save changes");
        Assert(failure!=null && Stored(2)=="Beta" && Stored(1)=="External" && page.HasChanges,"Atomic conflict rollback");
        failure=null; Action("Discard"); filter.Text="site = 2"; Action("Apply");
        Rows()[0][2].Set(null); Action("Save changes"); Assert(Stored(2)=="<NULL>","SQL NULL");
        Rows()[0][2].Set(""); Action("Save changes"); Assert(Stored(2)=="","Empty string");
        filter.Text="site = "; Action("Apply"); Assert(failure!=null && Rows().Count==1,"Invalid predicate preserves page");
        var readOnly = new DataPage(profile, db, new TableName("main","audit"), job=>job(default));
        host.Content=readOnly; readOnly.Load(0,default).GetAwaiter().GetResult(); Layout();
        Assert(readOnly.GetVisualDescendants().OfType<DataGrid>().Single().IsReadOnly,"No primary key");
        window.Close();
        Console.WriteLine("PASS · inline editing, typed WHERE/ORDER BY, header sorting, save/discard, composite key, conflict rollback, NULL/empty, read-only");
    }
}
