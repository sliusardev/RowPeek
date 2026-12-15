using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using AvaloniaEdit;

namespace RowPeek;

internal sealed partial class MainWindow
{
    internal sealed record ObjectNode(Session Session, SchemaObject Object);
    internal sealed record ObjectFolder(Session Session, string Schema, string Kind);

    private static IEnumerable<TreeViewItem> ChildrenOfSchema(TreeViewItem schema)
    {
        foreach (var item in schema.Items.OfType<TreeViewItem>())
            if (item.Tag is ObjectFolder)
            {
                foreach (var child in item.Items.OfType<TreeViewItem>()) yield return child;
            }
            else yield return item;
    }

    private TreeViewItem AddFolder(Session s, TreeViewItem parent, string schema, string kind, int count, bool lazy = true)
    {
        var folder = new TreeViewItem
        {
            Tag = new ObjectFolder(s, schema, kind),
            Header = NodeHeader(ButtonIcons.Folder, "Icon.Default", Lang.T(kind), count.ToString())
        };
        parent.Items.Add(folder);
        if (kind == "tables" || !lazy) return folder;
        folder.Items.Add(new TreeViewItem { Tag = new NotRead(), IsEnabled = false, Header = Lang.T("Loading…") });
        folder.PropertyChanged += async (_, e) =>
        {
            if (e.Property == TreeViewItem.IsExpandedProperty && folder.IsExpanded && folder.Items is [TreeViewItem { Tag: NotRead }])
                await ReadFolder(s, folder);
        };
        return folder;
    }

    private static TreeViewItem ObjectItem(Session s, SchemaObject o) => new()
    {
        Tag = new ObjectNode(s, o), Header = NodeHeader(ButtonIcons.Table, "Icon.Table", o.Label)
    };

    internal async Task ReadFolder(Session s, TreeViewItem folder)
    {
        if (s.Database is not { } db || folder.Tag is not ObjectFolder f) return;
        await Run(s, Lang.T(f.Kind) + " · " + f.Schema, async (_, token) =>
        {
            var objects = await DbWork.Run(db, () => SchemaObjects.List(db, s.Profile, f.Schema, f.Kind, token), token);
            folder.Items.Clear();
            foreach (var obj in objects) folder.Items.Add(ObjectItem(s, obj));
            if (TreeQuery.Length > 0) ApplyTreeFilter();
        });
        if (folder.Items is [TreeViewItem { Tag: NotRead }]) folder.IsExpanded = false;
    }

    private Task OpenObject(Session s, SchemaObject o) => o.View
        ? OpenTable(s, new(o.Schema, o.Name), view: true) : ShowDdl(s, o);

    internal Task ShowDdl(Session s, SchemaObject o)
    {
        int pane = FocusPane;
        return Run(s, Lang.T("Show DDL") + " · " + o.Label, async (_, token) =>
        {
            var db = s.Database!;
            string sql = await DbWork.Run(db, () => SchemaObjects.Ddl(db, s.Profile, o, token), token);
            AddTab(s, null, new DdlPage(sql, () => NewConsole(s, null, sql, o.Schema)), o.Label + " · DDL", pane);
        });
    }

    private async Task ResetSequence(Session s, SchemaObject o)
    {
        var dialog = new Window { Width = 400, Title = Lang.T("Reset…") + " " + o.Name };
        var input = new TextBox { Text = "1", Watermark = Lang.T("Restart with") };
        var cancel = Dialogs.Action("Cancel", false);
        var preview = Dialogs.Action("Show SQL", true);
        input.TextChanged += (_, _) => preview.IsEnabled = long.TryParse(input.Text, out _);
        cancel.Click += (_, _) => dialog.Close();
        preview.Click += (_, _) => { if (long.TryParse(input.Text, out long n)) dialog.Close(n); };
        Dialogs.Frame(dialog, input, null, cancel, preview);
        if (await dialog.ShowDialog<long?>(this) is long value)
            await ChangeObject(s, o, SchemaObjects.ResetSql(s.Profile, o, value));
    }

    private async Task ChangeObject(Session s, SchemaObject o, string sql, bool drop = false)
    {
        if (s.Database is not { } db || s.Busy || Blocked(s, o.Schema)) return;
        string title = Lang.T("Review changes");
        if (!await SqlPreviewDialog.Show(this, title, o.Label, new(sql, null), danger: true, enterConfirms: false,
            warning: s.Profile.EffectiveSafety == SafeMode.Off ? null : SafeModeGate.Banner(s.Profile, o.Schema))) return;
        if (s.Database != db || Blocked(s, o.Schema)) return;
        await Run(s, title + " · " + o.Label, async (op, token) =>
        {
            await DbWork.Run(db, () => SchemaOps.Execute(db, [sql], op, token), token);
            if (drop && o.View)
                foreach (var tab in TabsOf(s, t => t.Schema == o.Schema && t.Table == o.Name))
                    if (tab.Content is DataPage { IsView: true }) RemoveDocument(tab);
            await Refresh(s, token);
        });
    }
}

internal sealed class DdlPage : DockPanel
{
    public DdlPage(string sql, Action open)
    {
        var console = ButtonIcons.Tool("Open in console", ButtonIcons.Terminal);
        var copy = ButtonIcons.Tool("Copy SQL", ButtonIcons.CopyQuery);
        console.Click += (_, _) => open();
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(sql);
        };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Children = { console, copy } };
        SetDock(bar, Dock.Top);
        Children.Add(bar);
        var editor = new TextEditor
        {
            Text = sql, IsReadOnly = true, ShowLineNumbers = true, FontFamily = DataPage.Mono,
            FontSize = 13, Padding = new Thickness(8)
        };
        ConsolePage.UseSqlColors(editor);
        Children.Add(editor);
    }
}
