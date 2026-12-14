using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

/// Columns, keys, foreign keys and indexes under each table in the explorer, read when the table is first expanded.
internal sealed partial class MainWindow
{
    internal sealed record FolderNode(Session Session, TableName Table, string Kind);
    internal sealed record ColumnNode(Session Session, TableName Table, ColumnInfo Column);
    internal sealed record KeyNode(Session Session, TableName Table, KeyInfo Key);

    /// The row a table shows until its structure has been read.
    private sealed class NotRead;

    public const string ColumnsFolder = "columns", KeysFolder = "keys", ForeignKeysFolder = "foreign keys", IndexesFolder = "indexes";

    /// Gives a table row an expander; expanding it the first time reads the structure.
    private void AttachStructure(Session s, TreeViewItem item, TableName table)
    {
        item.Items.Add(new TreeViewItem { Tag = new NotRead(), IsEnabled = false, Header = new TextBlock { Text = Lang.T("Loading…"), Classes = { "muted" }, FontSize = 12 } });
        item.PropertyChanged += async (_, e) =>
        {
            if (e.Property == TreeViewItem.IsExpandedProperty && item.IsExpanded && item.Items is [TreeViewItem { Tag: NotRead }])
                await LoadStructure(s, item, table);
        };
    }

    internal async Task LoadStructure(Session s, TreeViewItem item, TableName table)
    {
        if (s.Database is not { } db) return;
        if (s.Busy) { item.IsExpanded = false; Warn(s, Lang.T("Another operation is still running.")); return; }
        // A quick catalog read: it holds the connection like any operation but does not dim the open tabs.
        using var source = new CancellationTokenSource();
        s.Operation = source;
        TableStructure structure;
        IReadOnlyList<SchemaObject> triggers = [];
        try
        {
            structure = await DbWork.Run(db, () => TableStructure.Load(db, s.Profile, table, source.Token), source.Token);
            if (s.Counts.GetValueOrDefault(table.Schema)?.ContainsKey("triggers") == true)
                triggers = await DbWork.Run(db, () => SchemaObjects.List(db, s.Profile, table.Schema, "triggers", source.Token), source.Token);
        }
        catch (Exception ex)
        {
            item.IsExpanded = false;
            s.Status = () => $"{s.Profile.Name} · {ex.Message}";
            s.StatusTone = "Text.Error";
            return;
        }
        finally { s.Operation = null; UpdateChrome(); }
        FillStructure(s, item, table, structure);
        var owned = triggers.Where(o => o.Table == table.Table).ToList();
        if (owned.Count > 0)
        {
            var folder = AddFolder(s, item, table.Schema, "triggers", owned.Count, lazy: false);
            foreach (var obj in owned) folder.Items.Add(ObjectItem(s, obj));
        }
    }

    internal void FillStructure(Session s, TreeViewItem item, TableName table, TableStructure structure)
    {
        item.Items.Clear();
        TreeViewItem Folder(string kind, int count, bool open = false)
        {
            var folder = new TreeViewItem
            {
                Tag = new FolderNode(s, table, kind), IsExpanded = open,
                Header = NodeHeader(ButtonIcons.Folder, "Icon.Default", Lang.T(kind), count.ToString())
            };
            item.Items.Add(folder);
            return folder;
        }
        var columns = Folder(ColumnsFolder, structure.Columns.Count, open: true);
        foreach (var c in structure.Columns)
            columns.Items.Add(new TreeViewItem { Tag = new ColumnNode(s, table, c), Header = ColumnHeader(c) });
        if (structure.Keys.Count > 0)
        {
            var keys = Folder(KeysFolder, structure.Keys.Count);
            foreach (var k in structure.Keys) keys.Items.Add(new TreeViewItem { Tag = new KeyNode(s, table, k), Header = KeyHeader(k, table) });
        }
        if (structure.ForeignKeys.Count > 0)
        {
            var fks = Folder(ForeignKeysFolder, structure.ForeignKeys.Count);
            foreach (var k in structure.ForeignKeys) fks.Items.Add(new TreeViewItem { Tag = new KeyNode(s, table, k), Header = KeyHeader(k, table) });
        }
        if (structure.Indexes.Count > 0)
        {
            var indexes = Folder(IndexesFolder, structure.Indexes.Count);
            foreach (var k in structure.Indexes) indexes.Items.Add(new TreeViewItem { Tag = new KeyNode(s, table, k), Header = KeyHeader(k, table) });
        }
    }

    /// "id  int unsigned" with a key glyph for primary-key columns; the tooltip has nullability, default and comment.
    internal static Control ColumnHeader(ColumnInfo c)
    {
        string icon = c.PrimaryKey || c.ForeignKey ? ButtonIcons.Key : ButtonIcons.Column;
        string color = c.PrimaryKey ? "Icon.Key" : c.ForeignKey ? "Icon.Schema" : "Icon.Column";
        var header = Row(icon, color, c.Name, c.Type.ToLowerInvariant() + (c.Nullable ? "" : " not null"), !c.Nullable);
        var tip = new List<string> { c.Type + (c.Nullable ? "" : " NOT NULL") };
        if (c.PrimaryKey) tip.Add(Lang.T("primary key"));
        if (c.ForeignKey) tip.Add(Lang.T("foreign key"));
        if (c.AutoIncrement) tip.Add(Lang.T("auto increment"));
        if (c.Default != null) tip.Add($"DEFAULT {c.Default}");
        ToolTip.SetTip(header, $"{c.Name}\n{string.Join(" · ", tip)}" + (c.Comment is { } comment ? $"\n{comment}" : ""));
        return header;
    }

    /// "PRIMARY  (id)", "orders_user_fk  (user_id) → users(id)", "orders_email_uq  (email) unique".
    internal static Control KeyHeader(KeyInfo k, TableName owner)
    {
        string cols = $"({string.Join(", ", k.Columns)})";
        string detail = k.Kind switch
        {
            KeyKind.Foreign => $"{cols} → {(k.Target is { } t && t.Schema != owner.Schema ? t.Schema + "." : "")}{k.Target?.Table}({string.Join(", ", k.TargetColumns ?? [])})",
            KeyKind.UniqueIndex => $"{cols} {Lang.T("unique")}",
            _ => cols
        };
        var (icon, color) = k.Kind switch
        {
            KeyKind.Primary => (ButtonIcons.Key, "Icon.Key"),
            KeyKind.Unique or KeyKind.Foreign => (ButtonIcons.Key, "Icon.Schema"),
            _ => (ButtonIcons.Index, "Icon.Column")
        };
        var header = Row(icon, color, k.Name, detail, false);
        ToolTip.SetTip(header, $"{k.Name}\n{detail}");
        return header;
    }

    private static Control Row(string icon, string color, string name, string detail, bool strong)
    {
        var glyph = ButtonIcons.Themed(icon, color, 13);
        glyph.Margin = new Thickness(0, 0, 7, 0);
        DockPanel.SetDock(glyph, Dock.Left);
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        label.Inlines!.Add(new Run(name) { FontWeight = strong ? FontWeight.Medium : FontWeight.Normal });
        label.Inlines.Add(new Run("  " + detail) { FontSize = 12 }.Res(TextElement.ForegroundProperty, "Text.Muted"));
        return new DockPanel { Children = { glyph, label } };
    }
}
