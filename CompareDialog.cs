using Avalonia.Controls;
using Avalonia.Layout;

namespace RowPeek;

internal sealed record SchemaChoice(MainWindow.Session Session, string Schema)
{
    public override string ToString() => $"{Session.Profile.Name} · {Schema}";
}

internal sealed class CompareDialog
{
    internal Window Window { get; }
    private readonly ComboBox source = new(), target = new();
    internal SchemaChoice Source => (SchemaChoice)source.SelectedItem!;
    internal SchemaChoice Target => (SchemaChoice)target.SelectedItem!;
    internal CompareOptions Options { get; private set; } = new();

    internal CompareDialog(List<SchemaChoice> choices)
    {
        var body = new StackPanel { Spacing = 8 };
        source.ItemsSource = target.ItemsSource = choices;
        source.HorizontalAlignment = target.HorizontalAlignment = HorizontalAlignment.Stretch;
        source.SelectedIndex = 0;
        target.SelectedItem = choices.Skip(1).FirstOrDefault(c => c.Session.Profile.Engine == Source.Session.Profile.Engine);
        body.Children.Add(Dialogs.Labeled(Lang.T("Source"), source));
        body.Children.Add(Dialogs.Labeled(Lang.T("Target"), target));
        var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        error.Res(TextBlock.ForegroundProperty, "Text.Warning");
        body.Children.Add(error);
        var grid = new Grid { ColumnDefinitions = new("*,*"), RowDefinitions = new("Auto,Auto,Auto,Auto,Auto") };
        body.Children.Add(grid);
        CheckBox Option(string label, bool check = true)
        {
            var box = new CheckBox { Content = label, IsChecked = check };
            Grid.SetRow(box, grid.Children.Count / 2);
            Grid.SetColumn(box, grid.Children.Count % 2);
            grid.Children.Add(box);
            return box;
        }
        var indexes = Option(Lang.T("Indexes"));
        var foreign = Option(Lang.T("Foreign keys"));
        var checks = Option("CHECK");
        var views = Option(Lang.T("Views"));
        var triggers = Option(Lang.T("Triggers"));
        var order = Option(Lang.T("Ignore column order"));
        var collations = Option(Lang.T("Ignore collations"), false);
        var comments = Option(Lang.T("Ignore comments"), false);
        var routines = Option(Lang.T("Functions and procedures"));
        var sequences = Option(Lang.T("Sequences"));
        var definition = new CheckBox { Content = Lang.T("Match constraints by definition, not name") };
        body.Children.Add(definition);
        var ok = Dialogs.Action("Compare", true);
        var cancel = Dialogs.Action("Cancel", false);
        Window = Dialogs.Shell(Lang.T("Compare with…"), body, cancel, ok);
        Window.Width = 540;
        void Update()
        {
            var engine = Source.Session.Profile.Engine;
            routines.IsVisible = comments.IsVisible = engine != Engine.SQLite;
            sequences.IsVisible = engine == Engine.PostgreSQL;
            bool mismatch = target.SelectedItem != null && Target.Session.Profile.Engine != engine;
            error.Text = mismatch ? Lang.T("Only schemas of the same engine can be compared.") : Lang.T("Select another connected schema.");
            ok.IsEnabled = !mismatch && target.SelectedItem != null && Source != Target;
            error.IsVisible = !ok.IsEnabled;
        }
        target.SelectionChanged += (_, _) => Update();
        source.SelectionChanged += (_, _) => Update();
        Update();
        cancel.Click += (_, _) => Window.Close(false);
        ok.Click += (_, _) =>
        {
            Options = new(indexes.IsChecked == true, foreign.IsChecked == true, checks.IsChecked == true,
                views.IsChecked == true, routines.IsChecked == true, triggers.IsChecked == true, sequences.IsChecked == true,
                order.IsChecked == true, comments.IsChecked == true, collations.IsChecked == true, definition.IsChecked == true);
            Window.Close(true);
        };
    }
}

internal sealed partial class MainWindow
{
    private async Task CompareSchemas(Session session, string schema)
    {
        var choices = sessions.Where(s => s.Database != null).SelectMany(s => s.Counts.Keys.Select(k => new SchemaChoice(s, k)))
            .Prepend(new(session, schema)).Distinct().ToList();
        int pane = FocusPane;
        var picker = new CompareDialog(choices);
        if (await picker.Window.ShowDialog<bool?>(this) != true) return;
        var a = picker.Source;
        var b = picker.Target;
        var db = b.Session.Database;
        if (db == null || a.Session.Database == null) return;
        string title = Lang.T("compare {0} → {1}", a, b);
        async Task<SchemaSnapshot?> Read(SchemaChoice side)
        {
            SchemaSnapshot? snapshot = null;
            await RunJob(side.Session, title + " · " + side.Schema, async (op, connection, token) =>
            {
                await DumpStructure.Prepare(connection, side.Session.Profile, null, token);
                snapshot = await SchemaSnapshot.Read(connection, side.Session.Profile, side.Schema, picker.Options, token, op);
                op.Report(1, Lang.T("Done"));
            });
            return snapshot;
        }
        var pair = await Task.WhenAll(Read(a), Read(b));
        if (pair[0] == null || pair[1] == null) return;
        var logEntry = log.Start(title, b.Session.Profile.Name);
        try
        {
            var diffs = await Task.Run(() => SchemaDiff.Compare(pair[0]!, pair[1]!, picker.Options));
            if (db == b.Session.Database)
                AddTab(b.Session, null, new ComparePage(diffs, b.Session.Profile, sql => NewConsole(b.Session, null, sql, b.Schema)), title, pane);
            logEntry.Finish(OperationState.Succeeded, Lang.T("Done"));
        }
        catch (Exception ex)
        {
            logEntry.Error(ex.Message);
            logEntry.Finish(OperationState.Failed, ex.Message);
        }
    }
}
