using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace RowPeek;

/// Explorer search: a box over the tree (or simply typing in the tree) narrows it to the tables, databases and
/// connections whose names contain the text. Parents of a match stay visible and open; clearing the search puts
/// the tree back as it was.
internal sealed partial class MainWindow
{
    /// Expansion of every row when the search started, restored when it is cleared.
    private Dictionary<TreeViewItem, bool>? expansionBeforeSearch;

    internal string TreeQuery => treeSearch.Text?.Trim() ?? "";

    /// When set, the search looks only at this database's tables and the rest of the tree is hidden.
    internal SchemaNode? SearchScope { get; private set; }

    /// Limits the search to one database (null searches everything) and puts the caret in the search box.
    internal void SearchIn(SchemaNode? scope)
    {
        SearchScope = scope;
        treeSearchChip.IsVisible = scope != null;
        treeSearchChipText.Text = scope?.Schema ?? "";
        treeSearch.Bind(TextBox.WatermarkProperty, Lang.Label(scope == null ? "Search tables" : "Search tables in this database"));
        UpdateScopeButton();
        ApplyTreeFilter();
        // After the menu that started it has closed and handed focus back to the tree.
        if (scope != null) Dispatcher.UIThread.Post(() => { treeSearch.Focus(); treeSearch.CaretIndex = (treeSearch.Text ?? "").Length; }, DispatcherPriority.Input);
    }

    /// The database of the selected row: the schema itself or the schema a table belongs to.
    private SchemaNode? SelectedSchema() => (tree.SelectedItem as TreeViewItem)?.Tag switch
    {
        SchemaNode n => n,
        ObjectNode o => new SchemaNode(o.Session, o.Object.Schema),
        ObjectFolder f => new SchemaNode(f.Session, f.Schema),
        TableNode t => new SchemaNode(t.Session, t.Table.Schema),
        _ => null
    };

    private void UpdateScopeButton()
    {
        var target = SelectedSchema();
        treeSearchScope.Classes.Set("active", SearchScope != null);
        treeSearchScope.IsEnabled = SearchScope != null || target != null;
        treeSearchScope.Bind(ToolTip.TipProperty, SearchScope != null
            ? Lang.Label("Search all databases")
            : Lang.Live(() => target == null ? Lang.T("Select a database to search only in it") : Lang.T("Search only in {0}", target.Schema)));
    }

    internal static bool NameMatches(string name, string query) =>
        query.Length == 0 || name.Contains(query, StringComparison.OrdinalIgnoreCase);

    private void ConfigureTreeSearch()
    {
        treeSearchIcon.Content = ButtonIcons.Themed(ButtonIcons.Search, "Text.Muted", 14);
        ButtonIcons.Set(treeSearchClear, ButtonIcons.Close);
        treeSearch.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ApplyTreeFilter(); };
        treeSearchClear.Click += (_, _) => { treeSearch.Text = ""; tree.Focus(); };
        ButtonIcons.Set(treeSearchScope, ButtonIcons.Schema);
        ButtonIcons.Set(treeSearchColumns, ButtonIcons.Column);
        void ShowColumnsToggle()
        {
            treeSearchColumns.Classes.Set("active", UiSettings.SearchColumns);
            treeSearchColumns.Bind(ToolTip.TipProperty, Lang.Label(UiSettings.SearchColumns ? "Searching table and column names" : "Search column names too"));
        }
        ShowColumnsToggle();
        treeSearchColumns.Click += (_, _) =>
        {
            UiSettings.SaveSearchColumns(!UiSettings.SearchColumns);
            ShowColumnsToggle();
            ApplyTreeFilter();
        };
        treeSearchChipClose.Content = ButtonIcons.Themed(ButtonIcons.Close, "Text.OnAccent", 10);
        treeSearchScope.Click += (_, _) => SearchIn(SearchScope != null ? null : SelectedSchema());
        treeSearchChip.Click += (_, _) => SearchIn(null);
        UpdateScopeButton();
        treeSearch.KeyDown += async (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Escape:
                    e.Handled = true;
                    if (TreeQuery.Length > 0) treeSearch.Text = "";
                    else if (SearchScope != null) SearchIn(null);
                    else tree.Focus();
                    break;
                case Key.Down:
                    e.Handled = true;
                    FocusFirstMatch();
                    break;
                case Key.Enter:
                    e.Handled = true;
                    if (FirstMatch() is { } item) { FocusFirstMatch(); await Activate(item, false); }
                    break;
            }
        };
        tree.KeyDown += (_, e) =>
        {
            if (e.Key != Key.F || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            e.Handled = true;
            treeSearch.Focus();
            treeSearch.SelectAll();
        };
        // Speed search: typing a letter while the tree has focus starts (or continues) the search.
        tree.TextInput += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl) || (e.Text == " " && TreeQuery.Length == 0)) return;
            e.Handled = true;
            treeSearch.Text = (treeSearch.Text ?? "") + e.Text;
            treeSearch.CaretIndex = treeSearch.Text.Length;
            treeSearch.Focus();
        };
    }

    /// The first table the search found (or the first visible row when it found only databases or connections).
    internal TreeViewItem? FirstMatch()
    {
        var visible = sessions.Where(s => s.Node.IsVisible)
            .SelectMany(s => s.Node.Items.OfType<TreeViewItem>().Where(i => i.IsVisible))
            .ToList();
        return visible.SelectMany(ChildrenOfSchema).FirstOrDefault(i => i.IsVisible && i.Tag is (TableNode or ObjectNode) && Highlighted(i))
            ?? visible.FirstOrDefault(i => i.Tag is SchemaNode)
            ?? sessions.Select(s => s.Node).FirstOrDefault(n => n.IsVisible);
    }

    private static bool Highlighted(TreeViewItem item) => (item.Header as Control)?.Tag is HeaderState { Highlight.Length: > 0 };

    /// What a row header shows besides its name; kept on the header so unchanged rows are not rebuilt.
    internal sealed record HeaderState(string Highlight, string? Detail, bool Locked = false);

    private void FocusFirstMatch()
    {
        if (FirstMatch() is not { } item) return;
        tree.SelectedItems.Clear();
        tree.SelectedItem = item;
        item.BringIntoView();
        item.Focus();
    }

    internal void ApplyTreeFilter()
    {
        string q = TreeQuery;
        var scope = SearchScope;
        // A database that went away (dropped, disconnected) no longer limits the search.
        if (scope != null && !scope.Session.Node.Items.OfType<TreeViewItem>().Any(i => Equals(i.Tag, scope)))
        {
            scope = SearchScope = null;
            treeSearchChip.IsVisible = false;
            treeSearch.Bind(TextBox.WatermarkProperty, Lang.Label("Search tables"));
            UpdateScopeButton();
        }
        bool on = q.Length > 0 || scope != null;
        treeSearchClear.IsVisible = (treeSearch.Text ?? "").Length > 0;
        if (on && expansionBeforeSearch == null)
            expansionBeforeSearch = sessions.SelectMany(s => s.Node.Items.OfType<TreeViewItem>().Prepend(s.Node)).ToDictionary(i => i, i => i.IsExpanded);

        int found = 0;
        bool columns = UiSettings.SearchColumns && q.Length > 0;
        foreach (var s in sessions)
        {
            if (columns && s.Database != null && s.ColumnNames == null) _ = ReadColumnNames(s);
            bool sessionHit = q.Length > 0 && scope == null && NameMatches(s.Profile.Name, q);
            bool any = false;
            foreach (var schema in s.Node.Items.OfType<TreeViewItem>())
            {
                if (schema.Tag is not SchemaNode n) { schema.IsVisible = !on || sessionHit; continue; } // "no tables" row
                if (scope != null && !Equals(n, scope)) { schema.IsVisible = false; continue; }
                // Inside the chosen database only table names count; an empty search lists all of its tables.
                bool schemaHit = scope != null ? q.Length == 0 : q.Length > 0 && NameMatches(n.Schema, q);
                int total = 0, matched = 0;
                foreach (var table in ChildrenOfSchema(schema))
                {
                    if (table.Tag is ObjectNode o)
                    {
                        total++;
                        bool match = q.Length > 0 && NameMatches(o.Object.Label, q);
                        if (match) matched++;
                        table.IsVisible = !on || match || schemaHit || sessionHit;
                        SetHeader(table, ButtonIcons.Table, "Icon.Table", o.Object.Label, null, match ? q : "", false);
                        continue;
                    }
                    if (table.Tag is not TableNode t) continue;
                    total++;
                    var columnHits = columns && s.ColumnNames?.GetValueOrDefault(t.Table) is { } names
                        ? names.Where(c => NameMatches(c, q)).ToList() : [];
                    bool hit = q.Length > 0 && (NameMatches(t.Table.Table, q) || columnHits.Count > 0);
                    if (hit) matched++;
                    table.IsVisible = !on || hit || schemaHit || sessionHit;
                    SetHeader(table, ButtonIcons.Table, "Icon.Table", t.Table.Table, ColumnList(columnHits), hit ? q : "", false); // the lock shows on the database
                }
                foreach (var folder in schema.Items.OfType<TreeViewItem>().Where(i => i.Tag is ObjectFolder))
                {
                    bool hit = folder.Items.OfType<TreeViewItem>().Any(i => i.IsVisible && Highlighted(i));
                    folder.IsVisible = !on || hit || schemaHit || sessionHit;
                    if (on && hit)
                    {
                        expansionBeforeSearch?.TryAdd(folder, folder.IsExpanded);
                        folder.IsExpanded = true;
                    }
                }
                schema.IsVisible = !on || matched > 0 || schemaHit || sessionHit;
                SetHeader(schema, ButtonIcons.Schema, "Icon.Schema", n.Schema,
                    q.Length > 0 && (matched > 0 || scope != null) ? $"{matched} / {total}" : total.ToString(), schemaHit && scope == null ? q : "",
                    SchemaLocked(s.Profile, n.Schema));
                if (on && (matched > 0 || scope != null)) schema.IsExpanded = true;
                found += matched + (schemaHit ? 1 : 0);
                any |= schema.IsVisible && (matched > 0 || schemaHit);
            }
            s.Node.IsVisible = !on || any || sessionHit;
            if (on && any) s.Node.IsExpanded = true;
            found += sessionHit ? 1 : 0;
        }

        if (!on && expansionBeforeSearch != null)
        {
            foreach (var (item, expanded) in expansionBeforeSearch) item.IsExpanded = expanded;
            expansionBeforeSearch = null;
        }
        treeNoMatches.IsVisible = on && found == 0 && sessions.Count > 0;
        bool reading = columns && sessions.Any(s => s.ReadingColumns);
        treeNoMatchesText.Text = reading ? Lang.T("Reading column names…") : scope != null ? Lang.T("No table in {0} matches “{1}”.", scope.Schema, q) : Lang.T("Nothing matches “{0}”.", q);
        treeNoMatchesHint.IsVisible = scope == null && sessions.Any(s => s.Database == null);
    }

    /// "email, email_verified +2": the first matching columns of a table.
    internal static string? ColumnList(IReadOnlyList<string> names) => names.Count == 0 ? null
        : string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" +{names.Count - 3}" : "");

    /// Reads the column names of a connection's tables once, then searches again with them.
    private async Task ReadColumnNames(Session s)
    {
        if (s.Busy || s.ReadingColumns || s.Database is not { } db) return;
        var tables = s.Node.Items.OfType<TreeViewItem>().SelectMany(ChildrenOfSchema)
            .Select(i => i.Tag).OfType<TableNode>().Select(t => t.Table).ToList();
        using var source = new CancellationTokenSource();
        s.Operation = source;
        s.ReadingColumns = true;
        try { s.ColumnNames = await TableStructure.ColumnNames(db, s.Profile, tables, source.Token); }
        catch (Exception ex)
        {
            s.ColumnNames = []; // not again on every key press; a refresh of the tree retries
            s.Status = () => $"{s.Profile.Name} · {ex.Message}";
            s.StatusTone = "Text.Error";
        }
        finally { s.ReadingColumns = false; s.Operation = null; UpdateChrome(); }
        ApplyTreeFilter();
    }

    /// Rebuilds a row's header only when its count or highlighted part changes.
    private static void SetHeader(TreeViewItem item, string icon, string colorKey, string text, string? detail, string highlight, bool locked)
    {
        if (item.Header is Control { Tag: HeaderState state } && state == new HeaderState(highlight, detail, locked)) return;
        item.Header = NodeHeader(icon, colorKey, text, detail, highlight, locked);
    }

    /// A database row shows a lock when it alone is read-only; a read-only connection has one lock on its own row.
    private static bool SchemaLocked(Profile p, string schema) => !p.ReadOnly && p.IsReadOnly(schema);

    /// Shows or hides the lock on a session's databases after their read-only setting changed.
    private void UpdateLocks(Session s)
    {
        foreach (var schema in s.Node.Items.OfType<TreeViewItem>())
        {
            if (schema.Tag is not SchemaNode n) continue;
            bool locked = SchemaLocked(s.Profile, n.Schema);
            var state = (schema.Header as Control)?.Tag as HeaderState ?? new HeaderState("", null);
            SetHeader(schema, ButtonIcons.Schema, "Icon.Schema", n.Schema, state.Detail, state.Highlight, locked);
        }
    }

    /// The name's runs with every occurrence of the search text emphasized.
    internal static IEnumerable<Run> HighlightRuns(string text, string query)
    {
        if (query.Length == 0) { yield return new Run(text); yield break; }
        int at = 0;
        while (at < text.Length)
        {
            int hit = text.IndexOf(query, at, StringComparison.OrdinalIgnoreCase);
            if (hit < 0) { yield return new Run(text[at..]); yield break; }
            if (hit > at) yield return new Run(text[at..hit]);
            yield return new Run(text.Substring(hit, query.Length)) { FontWeight = FontWeight.Bold }
                .Res(TextElement.ForegroundProperty, "Accent");
            at = hit + query.Length;
        }
    }
}
