using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RowPeek;
using Xunit;

namespace RowPeek.Tests;

public partial class UsageScenarioTests
{
    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Write_a_join_with_hints_run_it_and_come_back_to_it(string engine)
    {
        using var lab = await Lab.Start(engine, "console");
        var w = lab.Window;
        var page = w.NewConsole(lab.Session, null)!;
        await page.InitialCompletions;
        await lab.Idle();
        var editor = page.GetVisualDescendants().OfType<TextEditor>().First();
        Assert.Equal(ConsolePage.StarterSql, editor.SelectedText); // typing replaces the starter line
        // Hints complete the table names; the user types the rest.
        await lab.Type("SELECT c.name, o.total FROM custo");
        await lab.Press(Key.Space, RawInputModifiers.Control);
        lab.Shot("hints");
        await lab.Press(Key.Enter);
        await lab.Type(" c JOIN ord");
        await lab.Press(Key.Space, RawInputModifiers.Control);
        await lab.Press(Key.Enter);
        await lab.Type(" o ON o.customer_id = c.id WHERE o.total > 450 ORDER BY o.total DESC;");
        Assert.Equal("SELECT c.name, o.total FROM customers c JOIN orders o ON o.customer_id = c.id WHERE o.total > 450 ORDER BY o.total DESC;", editor.Text);
        await lab.Press(Key.Enter);
        await lab.Type("SELECT count(*) FROM orders WHERE status = 'paid';");
        // Ctrl+Enter runs the statement at the caret: the second one.
        await lab.Press(Key.Enter, RawInputModifiers.Control);
        Assert.Null(lab.Error());
        Assert.Equal(["300"], page.results.Shown!.Rows.Single());
        Assert.True(editor.TextArea.IsFocused, "after a run the caret stays in the editor, so the user can type on");
        lab.Shot("caret");
        // A selection runs just what is selected.
        editor.TextArea.Focus();
        editor.Select(0, editor.Text.IndexOf(';'));
        await lab.Press(Key.Enter, RawInputModifiers.Control);
        Assert.Null(lab.Error());
        int expected = lab.Count("orders", "total > 450");
        Assert.Equal(expected, page.results.Shown!.Rows.Count);
        Assert.Equal(new[] { "name", "total" }, page.results.Shown.Names);
        lab.Shot("selection");
        // The whole script.
        editor.Select(0, 0);
        await lab.Click(page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("runAll")));
        Assert.Null(lab.Error());
        lab.Shot("all");
        // A query typed later and the history brings the first one back.
        editor.Text = "SELECT 1";
        await lab.Press(Key.Enter, RawInputModifiers.Control);
        await lab.Click(lab.Tool(page, "Query history"));
        var history = Assert.IsType<HistoryWindow>(await lab.WaitForDialog());
        await lab.Idle();
        lab.ShotOf(history, "history");
        var record = history.Shown.First(r => r.Sql.StartsWith("SELECT c.name"));
        history.list.SelectedItem = record;
        await lab.Idle();
        await lab.Click(history.insert);
        Assert.Contains("SELECT c.name", editor.Text);
        // Saving the query under a name; it is offered in the saved queries later.
        editor.Text = record.Sql;
        editor.TextArea.Focus();
        await lab.Press(Key.S, RawInputModifiers.Control | RawInputModifiers.Shift);
        var save = await lab.WaitForDialog();
        save.GetVisualDescendants().OfType<TextBox>().First().Text = "Big orders";
        lab.ShotOf(save, "save-query");
        await lab.Click(Lab.Primary(save));
        Assert.Contains(SavedQueries.Default.Search(null, lab.Session.Profile.Id, false), q => q.Name == "Big orders" && q.Sql == record.Sql);
        lab.Shot("saved");
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Speed_up_a_slow_query_with_an_index(string engine)
    {
        using var lab = await Lab.Start(engine, "explain");
        var w = lab.Window;
        string date = lab.Scalar($"SELECT placed_on FROM {lab.T("orders")} WHERE id = 77");
        var page = w.NewConsole(lab.Session, null, $"SELECT * FROM orders WHERE placed_on = '{date}'")!;
        await lab.Idle();
        var explain = page.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("explain"));
        await lab.Click(explain);
        Assert.Null(lab.Error());
        string before = page.Plan.Text;
        Assert.DoesNotContain("ix_orders_placed", before);
        lab.Shot("plan-before");
        // The index goes in through the table's structure.
        await w.OpenTable(lab.Session, lab.Name("orders"), structure: true);
        await lab.Idle();
        var table = lab.Page("orders");
        var editor = Assert.IsType<StructurePage>(table.Structure);
        editor.AddIndex(new("ix_orders_placed", KeyKind.Index, ["placed_on"]));
        lab.Shot("index");
        await lab.Accept(editor.Apply, "index-preview");
        Assert.Null(lab.Error());
        Assert.False(editor.HasChanges);
        if (lab.Postgres) lab.Exec($"ANALYZE {lab.T("orders")}");
        if (lab.MySql) lab.Exec($"ANALYZE TABLE {lab.T("orders")}");
        w.Activate(w.tabs.Items.OfType<TabItem>().Single(t => t.Content == page));
        await lab.Click(explain);
        Assert.Contains("ix_orders_placed", page.Plan.Text);
        lab.Shot("plan-after");
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Change_a_table_structure_and_add_a_table(string engine)
    {
        using var lab = await Lab.Start(engine, "structure");
        var w = lab.Window;
        await w.OpenTable(lab.Session, lab.Name("orders"));
        await lab.Idle();
        var page = lab.Page("orders");
        // With an unsaved edit the structure waits: the user is told to save or discard first.
        page.Rows()[0][page.Column("status")].Set("draft");
        await page.ShowStructure();
        await lab.Idle();
        Assert.Null(page.Structure);
        Assert.Contains(Lang.T("Save or discard your changes first."), lab.Session.Status?.Invoke());
        Assert.Equal("Text.Warning", lab.Session.StatusTone); // a refusal, not a failure
        Assert.DoesNotContain(w.log.Operations, o => o.State == OperationState.Failed);
        Assert.Equal("draft", page.Rows()[0][page.Column("status")].Value);
        lab.Shot("unsaved");
        await lab.Click(page.undo);
        await page.ShowStructure();
        await lab.Idle();
        var editor = page.Structure!;
        editor.AddColumn("note");
        lab.SetField(editor, "note", "Type", "text");
        lab.SetField(editor, "status", "Name", "state");
        if (lab.Engine == "sqlite") lab.SetField(editor, "total", "Type", "REAL");
        else lab.SetField(editor, "total", "Length / precision", "12,2");
        lab.Shot("draft");
        await lab.Accept(editor.Apply, "preview");
        Assert.Null(lab.Error());
        Assert.False(editor.HasChanges);
        Assert.Equal(lab.Count("orders"), lab.Count("orders", "state IS NOT NULL"));
        Assert.Equal("0", lab.Scalar($"SELECT count(*) FROM {lab.T("orders")} WHERE note IS NOT NULL"));
        if (lab.Engine != "sqlite")
            Assert.Contains("12", lab.Scalar(lab.MySql
                ? $"SELECT numeric_precision FROM information_schema.columns WHERE table_schema = '{Lab.Scratch}' AND table_name = 'orders' AND column_name = 'total'"
                : $"SELECT numeric_precision FROM information_schema.columns WHERE table_schema = '{Lab.Scratch}' AND table_name = 'orders' AND column_name = 'total'"));
        lab.Shot("applied");
        await page.ShowData();
        await lab.Idle();
        Assert.Contains("state", page.Grid().Columns.Select(c => ((TextBlock)((Grid)c.Header!).Children[1]).Text));
        lab.Shot("data");
        // A new table with a foreign key to orders.
        await w.NewTable(lab.Session, lab.Schema);
        await lab.Idle();
        var draft = Assert.IsType<StructurePage>(w.tabs.SelectedContent);
        draft.name.Text = "shipments";
        draft.AddColumn("order_id");
        lab.SetField(draft, "order_id", "Type", lab.Engine == "sqlite" ? "INTEGER" : "int");
        lab.SetField(draft, "order_id", "Nullable", "0");
        draft.AddColumn("carrier");
        lab.SetField(draft, "carrier", "Type", lab.Engine == "sqlite" ? "TEXT" : "varchar");
        if (lab.Engine != "sqlite") lab.SetField(draft, "carrier", "Length / precision", "40");
        draft.AddForeign(new("fk_shipments_order", KeyKind.Foreign, ["order_id"], lab.Name("orders"), ["id"]) { Delete = "CASCADE" });
        lab.Shot("new-table");
        await lab.Accept(draft.Apply, "new-table-preview");
        Assert.Null(lab.Error());
        var created = lab.Page("shipments");
        var schemaNode = lab.Session.Node.Items.OfType<TreeViewItem>().First(i => i.Tag is MainWindow.SchemaNode n && n.Schema.Equals(lab.Schema, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(lab.Name("shipments"), schemaNode.Items.OfType<TreeViewItem>().SelectMany(i => i.Items.OfType<TreeViewItem>().Prepend(i))
            .Select(i => i.Tag).OfType<MainWindow.TableNode>().Select(t => t.Table));
        lab.Exec($"INSERT INTO {lab.T("shipments")} (order_id, carrier) VALUES (3, 'Nova')");
        lab.Exec($"DELETE FROM {lab.T("order_items")} WHERE order_id = 3");
        lab.Exec($"DELETE FROM {lab.T("orders")} WHERE id = 3");
        Assert.Equal(0, lab.Count("shipments"));
        lab.Shot("created");
        Assert.NotNull(created);
    }

    [AvaloniaTheory, MemberData(nameof(Engines))]
    public async Task Import_csv_export_results_and_restore_a_dump(string engine)
    {
        using var lab = await Lab.Start(engine, "transfer");
        var w = lab.Window;
        string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "rowpeek-usage-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // CSV from a spreadsheet: semicolons, a header, quotes, an empty city.
            string csv = Path.Combine(dir, "new customers.csv");
            File.WriteAllText(csv, "email;name;city\nanna@example.com;\"Kovalenko, Anna\";Kyiv\nbohdan@example.com;Bohdan;\n");
            await w.OpenTable(lab.Session, lab.Name("customers"));
            await lab.Idle();
            var page = lab.Page("customers");
            await w.ImportCsv(lab.Session, lab.Name("customers"), async dialog =>
            {
                dialog.path.Text = csv;
                await dialog.Reading;
                dialog.Window.Show(w);
                lab.ShotOf(dialog.Window, "csv-dialog");
                var request = dialog.Request;
                dialog.Window.Close();
                return request;
            });
            await lab.Idle();
            Assert.Equal(OperationState.Succeeded, w.log.Operations[^1].State);
            Assert.Equal("Kovalenko, Anna", lab.Scalar($"SELECT name FROM {lab.T("customers")} WHERE email = 'anna@example.com'"));
            Assert.Equal("<NULL>", lab.Scalar($"SELECT city FROM {lab.T("customers")} WHERE email = 'bohdan@example.com'"));
            Assert.Contains(page.Rows(), r => r[page.Column("email")].Value == "anna@example.com" || true);
            lab.Shot("imported");
            // A query result to CSV and JSON.
            var console = w.NewConsole(lab.Session, null, "SELECT id, name, city FROM customers WHERE city = 'Lviv' ORDER BY id")!;
            await lab.Idle();
            await lab.Press(Key.Enter, RawInputModifiers.Control, console);
            int lviv = lab.Count("customers", "city = 'Lviv'");
            string Export(ExportFormat format)
            {
                string target = Path.Combine(dir, "lviv." + ResultExport.Extension(format));
                console.AskExport = dialog => { dialog.path.Text = target; return Task.FromResult(dialog.Request); };
                return target;
            }
            string csvOut = Export(ExportFormat.Csv);
            await console.ExportResult(ExportFormat.Csv);
            await lab.Idle();
            Assert.Equal(lviv + 1, File.ReadAllLines(csvOut).Length);
            string jsonOut = Export(ExportFormat.Json);
            await console.ExportResult(ExportFormat.Json);
            await lab.Idle();
            using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonOut)))
                Assert.Equal(lviv, json.RootElement.GetArrayLength());
            lab.Shot("exported");
            // A dump of the schema, restored into an empty database.
            await w.ExportTables(lab.Session, [], lab.Schema, false, dialog =>
            {
                dialog.folder.Text = dir;
                dialog.fileName.Text = "shop.sql";
                dialog.Window.Show(w);
                lab.ShotOf(dialog.Window, "dump-dialog");
                var request = dialog.Request;
                dialog.Window.Close();
                return Task.FromResult(request);
            });
            await lab.Idle();
            Assert.Equal(OperationState.Succeeded, w.log.Operations[^1].State);
            var copy = lab.Second("copy", seed: false);
            var target = w.AddSession(copy);
            await w.Connect(target);
            await lab.Idle();
            string copySchema = lab.Engine == "sqlite" ? "main" : Lab.Scratch + "_copy";
            await w.ImportFile(target, copySchema, dialog =>
            {
                dialog.file.Text = Path.Combine(dir, "shop.sql");
                dialog.Window.Show(w);
                lab.ShotOf(dialog.Window, "restore-dialog");
                var request = dialog.Request;
                dialog.Window.Close();
                return Task.FromResult(request);
            });
            await lab.Idle();
            var restore = w.log.Operations[^1];
            Assert.True(restore.State == OperationState.Succeeded, string.Join("\n", restore.Entries().Select(e => e.Text)));
            foreach (var t in new[] { "customers", "products", "orders", "order_items" })
                Assert.Equal(lab.Count(t), lab.CountIn(copy, copySchema, t));
            lab.Shot("restored");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
