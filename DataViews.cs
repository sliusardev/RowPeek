using System.Data.Common;
using System.Xml;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using Avalonia.Controls.Templates;
using Npgsql;
using NpgsqlTypes;

namespace RowPeek;

/// One result set read for the console grid.
/// Rows hold the grid's text; Values the values as read (null for NULL), which exports write.
internal sealed record ResultSet(string[] Names, bool[] Numeric, List<string?[]> Rows, bool More, List<object?[]> Values, Func<object, string>[] Formats)
{
    internal DbColumn[] Schema { get; init; } = [];
    internal Type[] Types { get; init; } = [];
    internal string[] SqlTypes { get; init; } = [];
}

internal sealed class ResultGrid : DataGrid
{
    protected override Type StyleKeyOverride => typeof(DataGrid);
    public ResultGrid()
    {
        IsReadOnly = true;
        CanUserResizeColumns = true;
        CanUserSortColumns = false;
        CanUserReorderColumns = false;
        GridLinesVisibility = DataGridGridLinesVisibility.All;
        HeadersVisibility = DataGridHeadersVisibility.All;
        RowHeaderWidth = 44;
        AutoGenerateColumns = false;
        SelectionMode = DataGridSelectionMode.Extended;
        BorderThickness = new Thickness(0);
        FontFamily = DataPage.Mono;
        ClipboardCopyMode = DataGridClipboardCopyMode.None;
        ApplyDensity();
        var copy = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Copy"), InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) };
        var withHeaders = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Copy with headers") };
        var markdown = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Copy as Markdown") };
        copy.Click += async (_, _) => await Copy(SelectedText(false));
        withHeaders.Click += async (_, _) => await Copy(SelectedText(true));
        markdown.Click += async (_, _) => await Copy(SelectedMarkdown());
        ContextMenu = new ContextMenu { Items = { copy, withHeaders, markdown } };
        ContextMenu.Opening += (_, _) => { foreach (var item in new[] { copy, withHeaders, markdown }) item.IsEnabled = SelectedItems.Count > 0; };
        KeyDown += async (_, e) =>
        {
            if (Shown != null && e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control) { e.Handled = true; await Copy(SelectedText(false)); }
        };
    }

    /// The result set on show; copying reads its rows.
    internal ResultSet? Shown { get; private set; }

    private List<string?[]> SelectedRows() => Shown == null ? [] :
        SelectedItems.OfType<string?[]>().Select(r => (Row: r, Index: Shown.Rows.IndexOf(r))).Where(x => x.Index >= 0)
            .OrderBy(x => x.Index).Select(x => x.Row).ToList();

    /// The selected rows as TSV for Excel, in grid order; null when nothing is selected.
    internal string? SelectedText(bool headers) =>
        SelectedRows() is { Count: > 0 } rows ? ResultExport.Tsv(Shown!.Names, rows, headers) : null;

    internal string? SelectedMarkdown() =>
        SelectedRows() is { Count: > 0 } rows ? ResultExport.Markdown(Shown!.Names, rows) : null;

    internal async Task Copy(string? text)
    {
        if (text != null && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    public void ApplyDensity()
    {
        RowHeight = UiSettings.Compact ? 24 : 28;
        FontSize = UiSettings.Compact ? 12 : 13;
        ColumnHeaderHeight = UiSettings.Compact ? 28 : 32;
    }

    /// Shows 1-based row numbers in the row header, shifted by the current page offset.
    public void NumberRows(Func<int> offset) => LoadingRow += (_, e) => e.Row.Header = new TextBlock
    {
        Text = (offset() + e.Row.Index + 1).ToString(), Classes = { "rowNumber" }, FontFamily = DataPage.Mono,
        Width = RowHeaderWidth - 14, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
    };

    public void Clear()
    {
        Columns.Clear();
        ItemsSource = null;
        Shown = null;
    }

    /// The first rows of the reader's current result set (100 for the grid); touches no control, so it may run off the UI thread.
    /// Without display only the values are kept, for an export of the whole result.
    public static async Task<ResultSet> Read(DbDataReader reader, CancellationToken token, int limit = 100, bool display = true, bool metadata = false)
    {
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var formats = Enumerable.Range(0, names.Length).Select(i => TableSql.FormatterFor(reader.GetDataTypeName(i))).ToArray();
        DbColumn[] schema = [];
        if (metadata)
        {
            try { schema = (await reader.GetColumnSchemaAsync(token)).ToArray(); }
            catch (Exception) when (!token.IsCancellationRequested) { /* Display without editing. */ }
        }
        var numeric = Enumerable.Range(0, names.Length).Select(i => TableSql.IsNumeric(reader.GetFieldType(i))).ToArray();
        var rows = new List<string?[]>();
        var values = new List<object?[]>();
        while (values.Count < limit && await reader.ReadAsync(token))
        {
            var row = new object?[names.Length];
            for (int i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : TableSql.ReadCell(reader, i);
            values.Add(row);
            if (display) rows.Add(row.Select((v, i) => v == null ? null : formats[i](v)).ToArray());
        }
        bool more = values.Count == limit && await reader.ReadAsync(token);
        return new ResultSet(names, numeric, rows, more, values, formats)
        {
            Schema = schema,
            Types = Enumerable.Range(0, names.Length).Select(reader.GetFieldType).ToArray(),
            SqlTypes = Enumerable.Range(0, names.Length).Select(reader.GetDataTypeName).ToArray()
        };
    }

    public async Task<(int Count, bool More)> Display(DbDataReader reader, CancellationToken token) => Show(await Read(reader, token));

    public (int Count, bool More) Show(ResultSet set)
    {
        var (names, numeric, rows, more, _, _) = set;
        Shown = set;
        Columns.Clear();
        for (int i = 0; i < names.Length; i++)
        {
            int index = i;
            var align = numeric[i] ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            Columns.Add(new DataGridTemplateColumn
            {
                Header = new TextBlock { Text = names[i], FontFamily = DataPage.Mono, FontSize = FontSize, VerticalAlignment = VerticalAlignment.Center },
                MinWidth = 70,
                CellTemplate = new FuncDataTemplate<string?[]>((_, _) =>
                {
                    var text = new TextBlock
                    {
                        Classes = { "cellText" }, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = align,
                        TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420, Margin = new Thickness(6, 0)
                    };
                    text.DataContextChanged += (_, _) =>
                    {
                        string? value = text.DataContext is string?[] row && index < row.Length ? row[index] : null;
                        text.Text = value ?? "<null>";
                        text.Classes.Set("placeholder", value == null);
                    };
                    return text;
                })
            });
        }
        ItemsSource = rows;
        return (rows.Count, more);
    }
}

internal sealed partial class ConsolePage : Grid
{
    /// Hint text shown in the list → text inserted; names that need it are quoted for the engine.
    private readonly Dictionary<string, string> completions = new(StringComparer.OrdinalIgnoreCase);
    /// The hints that name a table, a schema or a schema-qualified table: all that fits after FROM or JOIN.
    private readonly HashSet<string> relations = new(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlyDictionary<string, string> Hints => completions;
    private CompletionWindow? completionWindow;
    /// The hints listed while the hint window is open, for tests.
    internal IReadOnlyList<string> OpenHints => completionWindow?.CompletionList.CompletionData.Select(d => d.Text).ToList() ?? [];
    private bool completionsLoaded;
    internal Task InitialCompletions { get; }
    private readonly TextBlock completionStatus = new() { VerticalAlignment = VerticalAlignment.Center, Classes = { "caption" }, Margin = new Thickness(0, 0, 10, 0) };
    internal DataPage? ResultEditor { get; private set; }
    internal Action ClearEditableResult { get; }
    internal bool HasChanges => ResultEditor is { } page && (page.HasChanges || page.value.Changed);
    internal Func<Task<bool>> ConfirmDiscard { get; set; }
    internal readonly PlanView Plan = new() { IsVisible = false };
    private Profile profile;
    internal Action<Profile> UpdateProfile { get; }
    private readonly DbConnection db;
    private readonly Func<Func<CancellationToken, Task>, Task> work;
    private static readonly string[] SqlKeywords =
    [
        "SELECT", "FROM", "WHERE", "JOIN", "LEFT", "RIGHT", "INNER", "ON",
        "GROUP BY", "ORDER BY", "LIMIT", "OFFSET", "INSERT", "INTO", "VALUES",
        "UPDATE", "SET", "DELETE", "CREATE", "ALTER", "DROP", "TRUNCATE",
        "COUNT", "DISTINCT", "AS", "AND", "OR", "NOT", "IN", "IS", "NULL",
        "LIKE", "ILIKE", "BETWEEN", "EXISTS", "UNION", "WITH", "HAVING"
    ];

    /// The database (MySQL) or schema (PostgreSQL) the console's SQL runs in; null leaves the connection's default.
    internal readonly ComboBox database = new() { MinWidth = 150, MaxWidth = 260, VerticalAlignment = VerticalAlignment.Center, Classes = { "toolbarCombo" } };
    internal string? Database => database.SelectedItem as string;

    internal Func<SafeModeRequest, Task<bool>> ConfirmRun { get; set; }

    public ConsolePage(Profile profile, DbConnection db, TableName? activeTable, Func<Func<CancellationToken, Task>, Task> work, OperationLog? log = null,
        string? text = null, IReadOnlyList<string>? schemas = null, string? schema = null, QueryHistory? history = null,
        Func<TableName, Func<LogOperation?, CancellationToken, Task>, Task>? saveResult = null, SavedQueries? saved = null,
        SavedQuery? source = null, Action<SavedQuery>? openSaved = null)
    {
        this.profile = profile;
        ConfirmRun = r => TopLevel.GetTopLevel(this) is Window owner
            ? SqlPreviewDialog.Show(owner, Lang.T("Run on {0}?", profile.Name), r.Summary, new ReviewSql(r.Sql, null),
                "Run", true, r.Banner, false, r.Warning) : Task.FromResult(false);
        this.db = db;
        this.work = work;
        RowDefinitions = new RowDefinitions("Auto,*,Auto,*");
        var execute = ButtonIcons.Tool("Run statement at cursor or selection (Ctrl+Enter)", ButtonIcons.Run);
        execute.Classes.Add("run");
        var executeAll = ButtonIcons.Tool("Run all (Ctrl+Shift+Enter)", ButtonIcons.RunAll);
        executeAll.Classes.Add("runAll");
        var explain = ButtonIcons.Tool("Explain (Ctrl+Shift+E)", "M3,2 H9 V8 H3 Z M6,8 V19 H13 M6,12 H13 M13,9 H21 V15 H13 Z M13,17 H21 V22 H13 Z");
        explain.Classes.Add("explain");
        var estimate = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Explain") };
        var analyzeItem = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Explain analyze"), IsEnabled = profile.Engine != Engine.SQLite };
        explain.ContextMenu = new ContextMenu { Items = { estimate, analyzeItem } };
        var format = ButtonIcons.Tool("Format SQL (Ctrl+Alt+L)", ButtonIcons.Format);
        format.Classes.Add("format");
        saved ??= SavedQueries.Default;
        var saveQuery = ButtonIcons.Tool("Save query (Ctrl+Shift+S)", "M6,3 H18 V21 L12,16 L6,21 Z");
        var browse = ButtonIcons.Tool("Saved queries", "M4,6 H15 V21 L9.5,17 L4,21 Z M8,3 H19 V18");
        var saveAs = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Save as…") };
        saveQuery.ContextMenu = new ContextMenu { Items = { saveAs } };
        var showHistory = ButtonIcons.Tool("Query history", ButtonIcons.History);
        showHistory.Classes.Add("history");
        showHistory.IsVisible = history != null;
        var export = ButtonIcons.Tool("Export result", ButtonIcons.Export);
        export.Classes.Add("export");
        export.IsEnabled = false;
        // Where unqualified names resolve: a database picker (MySQL, PostgreSQL), or the connection for SQLite.
        Control target;
        if (profile.Engine != Engine.SQLite && schemas is { Count: > 0 })
        {
            database.ItemsSource = schemas;
            database.SelectedItem = schemas.FirstOrDefault(x => x == (schema ?? activeTable?.Schema ?? NullIfEmpty(profile.Database)))
                ?? (schemas.Count == 1 ? schemas[0] : null);
            database.Bind(ComboBox.PlaceholderTextProperty, Lang.Label(profile.Engine == Engine.MySQL ? "Choose a database" : "Choose a schema"));
            database.Bind(ToolTip.TipProperty, Lang.Label(profile.Engine == Engine.MySQL
                ? "Unqualified table names in this console refer to this database"
                : "Unqualified table names in this console refer to this schema (search_path)"));
            var icon = ButtonIcons.Themed(ButtonIcons.Schema, "Icon.Schema", 14);
            icon.Margin = new Thickness(10, 0, 6, 0);
            target = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { icon, database } };
        }
        else
            target = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Classes = { "caption" }, Margin = new Thickness(8, 0), MaxWidth = 360,
                TextTrimming = TextTrimming.CharacterEllipsis, [!TextBlock.TextProperty] = Lang.Live(() => Lang.T("SQL target: connection {0}", profile.Name)) };
        // Warns before running: SQL that changes data is refused in a read-only database.
        var lockedBadge = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(8, 0, 0, 0) };
        lockedBadge.Res(TextBlock.ForegroundProperty, "Text.Warning");
        lockedBadge.Bind(TextBlock.TextProperty, Lang.Label("Read-only"));
        lockedBadge.Bind(ToolTip.TipProperty, Lang.Label("SQL that changes data is not run in this database; reading works as usual."));
        UpdateProfile = updated => { this.profile = profile = updated; ShowLock(); };
        void ShowLock() => lockedBadge.IsVisible = profile.ReadOnly || (Database ?? ConsoleGuard.DefaultSchema(profile)) is { } at && profile.IsReadOnly(at);
        ShowLock();
        database.SelectionChanged += (_, _) => ShowLock();
        var message = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(10, 0) };
        completionStatus.Bind(TextBlock.TextProperty, Lang.Label("SQL hints: Ctrl+Space"));
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { completionStatus } };
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children = { execute, executeAll, explain, format, showHistory, saveQuery, browse, export, showValue, ButtonIcons.Separator(), target, lockedBadge } };
        if (ConnectionColors.TierBadge(profile.Tier) is { } badge) left.Children.Add(badge);
        // Narrow: the hints line goes first, then the target text is trimmed.
        Children.Add(new Border { Classes = { "toolbar" }, Child = new ToolbarRow(left, right, target as TextBlock, completionStatus) });
        var editor = new TextEditor { Text = text ?? StarterSql, ShowLineNumbers = true, FontSize = 14,
            FontFamily = DataPage.Mono, Padding = new Thickness(8) };
        UseSqlColors(editor);
        if (text == null)
        {
            // The starter line is selected with the caret in the editor, so what the user types replaces it.
            void Ready(object? sender, RoutedEventArgs e)
            {
                editor.Loaded -= Ready;
                if (editor.Text != StarterSql) return;
                editor.TextArea.Focus(); // focusing clears a selection, so select after it
                editor.SelectAll();
                editor.TextChanged += Replaced;
            }
            // Typing replaces the selected starter; text put in any other way must not end up selected in its place.
            void Replaced(object? sender, EventArgs e)
            {
                editor.TextChanged -= Replaced;
                editor.TextArea.ClearSelection();
            }
            editor.Loaded += Ready;
        }
        editor.ContextMenu = EditorMenu(editor, () => FormatSql());
        editor.TextArea.TextEntered += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Text) || completionWindow != null) return;
            if (e.Text == "." || (e.Text.Length == 1 && char.IsLetter(e.Text[0])))
                _ = OpenCompletion(editor, false);
        };
        // Only Enter or Tab take a hint: a space, comma or quote after an alias like "u" must stay what was typed.
        editor.TextArea.TextEntering += (_, e) =>
        {
            if (completionWindow == null || string.IsNullOrEmpty(e.Text)) return;
            if (!IsWordChar(e.Text[0])) completionWindow.Close();
        };
        editor.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.Space && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                await OpenCompletion(editor, true);
            }
        }, RoutingStrategies.Bubble);
        SetRow(editor, 1);
        Children.Add(editor);
        var split = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Height = 1 };
        split.Res(GridSplitter.BackgroundProperty, "Border.Divider");
        SetRow(split, 2);
        Children.Add(split);
        results.NumberRows(() => 0);
        void ApplyDensity() => results.ApplyDensity();
        AttachedToVisualTree += (_, _) => { UiSettings.Changed += ApplyDensity; ApplyDensity(); };
        DetachedFromVisualTree += (_, _) => UiSettings.Changed -= ApplyDensity;
        var resultArea = ValuePanel.Beside(results, value, showValue);
        var reason = new TextBlock { Margin = new Thickness(8, 3), IsVisible = false };
        reason.Res(TextBlock.ForegroundProperty, "Text.Secondary");
        reason.Bind(TextBlock.TextProperty, Lang.Label("Read-only result"));
        DockPanel.SetDock(reason, Dock.Top);
        var readOnly = new DockPanel { Children = { reason, resultArea } };
        var host = new ContentControl { Content = readOnly, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch };
        var resultTab = new ToggleButton { [!ToggleButton.ContentProperty] = Lang.Label("Result"), IsChecked = true };
        var planTab = new ToggleButton { [!ToggleButton.ContentProperty] = Lang.Label("Plan") };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, IsVisible = false, Children = { resultTab, planTab } };
        DockPanel.SetDock(tabs, Dock.Top);
        var output = new DockPanel { Children = { tabs, new Grid { Children = { host, Plan } } } };
        SetRow(output, 3);
        Children.Add(output);
        void SelectPlan(bool selected)
        {
            tabs.IsVisible = true;
            resultTab.IsChecked = host.IsVisible = !selected;
            planTab.IsChecked = Plan.IsVisible = selected;
        }
        resultTab.Click += (_, _) => SelectPlan(false);
        planTab.Click += (_, _) => SelectPlan(true);
        ClearEditableResult = () =>
        {
            ResultEditor = null;
            results.Clear();
            lastRun = null;
            export.IsEnabled = false;
            reason.IsVisible = false;
            showValue.IsVisible = true;
            host.Content = readOnly;
            ShowValue();
        };
        ConfirmDiscard = () => TopLevel.GetTopLevel(this) is Window owner
            ? Dialogs.Confirm(owner, Lang.T("SQL console"), Lang.T("Discard unsaved changes in the result?"), "Discard")
            : Task.FromResult(false);
        value.Refresh = ShowValue;
        results.CurrentCellChanged += (_, _) => ShowValue();
        results.SelectionChanged += (_, _) => ShowValue();
        results.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.Shift) return;
            e.Handled = true;
            showValue.IsChecked = true;
            ShowValue();
        }, RoutingStrategies.Tunnel);
        foreach (var keyword in SqlKeywords) completions.TryAdd(keyword, keyword);
        InitialCompletions = LoadDbCompletions();
        var highlight = new RunHighlight(editor);
        _ = new StatementFrame(editor, profile.Engine);
        // The selection, or all the text, as one undo step; the caret goes to the start of what was formatted.
        void FormatSql()
        {
            var doc = editor.Document;
            int start = editor.SelectionLength > 0 ? editor.SelectionStart : 0;
            int length = editor.SelectionLength > 0 ? editor.SelectionLength : doc.TextLength;
            string source = doc.GetText(start, length);
            if (SqlFormatter.Format(source, profile.Engine) is not { } formatted)
            {
                message.Bind(TextBlock.TextProperty, Lang.Label("Could not format: unterminated string or comment."));
                message.Res(TextBlock.ForegroundProperty, "Text.Warning");
                return;
            }
            if (formatted == source) return;
            var view = editor.TextArea.TextView;
            double line = view.DefaultLineHeight, top = editor.VerticalOffset;
            int firstLine = doc.GetLineByOffset(start).LineNumber;
            bool visible = (firstLine - 1) * line >= top && firstLine * line <= top + view.Bounds.Height;
            using (doc.RunUpdate()) doc.Replace(start, length, formatted);
            editor.TextArea.ClearSelection();
            editor.CaretOffset = start;
            if (visible) editor.ScrollToVerticalOffset(top); else editor.ScrollToLine(firstLine);
        }
        format.Click += (_, _) => { FormatSql(); editor.Focus(); };
        async Task<((int Count, bool More)? Shown, int Sets, int Changed)> Display(DbCommand cmd, string sql, string? targetSchema, CancellationToken token)
        {
            string commandText = cmd.CommandText;
            var (last, sets, changed, source, why) = await DbWork.Run(db, async () =>
            {
                var behavior = profile.Engine == Engine.PostgreSQL ? System.Data.CommandBehavior.KeyInfo : System.Data.CommandBehavior.Default;
                using var reader = await cmd.ExecuteReaderAsync(behavior, token);
                ResultSet? found = null;
                int count = 0;
                do
                {
                    if (reader.FieldCount > 0) { found = await ResultGrid.Read(reader, token, metadata: true); count++; }
                } while (await reader.NextResultAsync(token));
                int affected = Math.Max(0, reader.RecordsAffected);
                await reader.DisposeAsync();
                var info = found == null ? default : await ResultSource.Find(db, this.profile, found, sql, token);
                return (found, count, affected, info.Source, info.Reason);
            }, token);
            // MySQL may end an interrupted statement normally (SLEEP returns 1), so a stopped run is checked here too.
            token.ThrowIfCancellationRequested();
            (int Count, bool More)? shown = last == null ? null : results.Show(last);
            if (shown == null) results.Clear();
            showValue.IsVisible = source == null;
            reason.IsVisible = why != null;
            ToolTip.SetTip(reason, why);
            ResultEditor = null;
            if (source == null) host.Content = readOnly;
            if (source != null && last != null)
            {
                var page = new DataPage(this.profile, db, source.Table, work, saveWork: saveResult == null ? null : job => saveResult(source.Table, job), resultOnly: true);
                page.ShowResult(last, source, async (applied, ct) =>
                {
                    results.Clear();
                    lastRun = null;
                    export.IsEnabled = false;
                    using var repeat = db.CreateCommand();
                    repeat.CommandText = commandText;
                    if (targetSchema != null)
                    {
                        using var use = db.CreateCommand();
                        use.CommandText = UseStatement(profile, targetSchema);
                        await use.ExecuteNonQueryAsync(ct);
                    }
                    await Display(repeat, sql, targetSchema, ct);
                    message.Text = Lang.T("Changes applied: {0}", applied);
                });
                host.Content = ResultEditor = page;
            }
            ShowValue();
            lastRun = shown == null ? null : (sql, targetSchema);
            export.IsEnabled = shown != null;
            return (shown, sets, changed);
        }

        string? missingTarget = null;
        void WarnMissingTarget(string name)
        {
            message.Text = Lang.T("Saved target {0} is unavailable on this connection. Choose a target before running.", name);
            message.Res(TextBlock.ForegroundProperty, "Text.Warning");
        }
        database.SelectionChanged += (_, _) =>
        {
            if (missingTarget == null || Database == null) return;
            missingTarget = null;
            message.Text = "";
        };
        Task Execute(bool all = false, bool? analyze = null) => work(async stop =>
        {
            if (missingTarget != null) { WarnMissingTarget(missingTarget); return; }
            string sql;
            bool single = false;
            if (all) { sql = editor.Text; highlight.Show(0, sql.Length); }
            else if (editor.SelectionLength > 0)
            {
                sql = editor.SelectedText;
                highlight.Show(editor.SelectionStart, editor.SelectionLength);
            }
            else
            {
                string source = editor.Text;
                if (SqlCaret.StatementAt(source, editor.CaretOffset, profile.Engine) is not { } range)
                {
                    message.Bind(TextBlock.TextProperty, Lang.Label("Place the cursor on a statement or select the SQL to run."));
                    message.Res(TextBlock.ForegroundProperty, "Text.Warning");
                    return;
                }
                single = true;
                sql = range.Sql(source);
                highlight.Show(range.Start, range.End - range.Start);
            }
            message.Res(TextBlock.ForegroundProperty, "Text.Primary");

            var started = DateTimeOffset.Now;
            string? at = Database;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Remember(QueryOutcome outcome, long? rows, string? error = null)
            {
                if (analyze == null && !profile.NoHistory) history?.Add(new QueryRecord(started, profile.Id, profile.Name, at, sql, clock.ElapsedMilliseconds, rows, outcome, error));
            }
            if (analyze != false && SafeModeGate.Check(profile, sql, at) is { } request && !await ConfirmRun(request))
            {
                string reason = Lang.T("Not confirmed (safe mode).");
                Remember(QueryOutcome.Cancelled, null, reason);
                message.Text = reason;
                return;
            }
            if (analyze == null && HasChanges && !await ConfirmDiscard()) return;
            var op = log?.Start(analyze == null ? Lang.T("SQL console") : Lang.T("Explain"), profile.Name);
            // The connection's query timeout stops a run the same way the Stop button does.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            if (profile.QueryTimeout > 0) limit.CancelAfter(TimeSpan.FromSeconds(profile.QueryTimeout));
            var token = limit.Token;
            try
            {
                if (analyze != null) sql = await QueryPlan.Single(sql, profile.Engine, token);
                if (analyze != false && profile.ReadOnly && Profile.SwitchesReadOnly(sql))
                    throw new InvalidOperationException(Lang.T("This connection is read-only; SQL that switches it to read write is not run."));
                if (analyze != false && await ConsoleGuard.ReadOnlyTarget(profile, sql, at, token) is { } locked)
                    throw new InvalidOperationException(Lang.T("{0} is marked read-only in RowPeek, so SQL that changes it is not run: {1}",
                        locked.Schema, LogOperation.OneLine(locked.Statement, 200)));
                if (analyze == true && ConsoleGuard.Changes(sql, profile.Engine))
                {
                    if (profile.ReadOnly) throw new InvalidOperationException(Lang.T("This connection is read-only."));
                    if (TopLevel.GetTopLevel(this) is not Window owner || !await Dialogs.Confirm(owner, Lang.T("Explain analyze"),
                        profile.Engine == Engine.MySQL
                        ? Lang.T("EXPLAIN ANALYZE runs the statement. Its changes are rolled back, except in non-transactional tables such as MyISAM.")
                        : Lang.T("EXPLAIN ANALYZE runs the statement. Its changes are rolled back."), "Explain analyze", true))
                    {
                        op?.Finish(OperationState.Cancelled, Lang.T("Cancelled"));
                        return;
                    }
                }
                if (profile.ReadOnlyReset is { } reset)
                {
                    using var again = db.CreateCommand();
                    again.CommandText = reset;
                    // Inside a failed PostgreSQL transaction only ROLLBACK runs; the session is still read-only then.
                    try { await again.ExecuteNonQueryAsync(token); }
                    catch (Npgsql.PostgresException ex) when (ex.SqlState == "25P02") { }
                }
                if (at is { } chosen)
                {
                    using var use = db.CreateCommand();
                    use.CommandText = UseStatement(profile, chosen);
                    await use.ExecuteNonQueryAsync(token);
                }
                if (analyze is bool run)
                {
                    var plan = await DbWork.Run(db, () => QueryPlan.Explain(db, profile, sql, run, token), token);
                    token.ThrowIfCancellationRequested();
                    Plan.Show(plan.Root, plan.Text, run);
                    SelectPlan(true);
                    message.Bind(TextBlock.TextProperty, Lang.Label("Plan"));
                    op?.Statement(sql, clock.Elapsed, null);
                    op?.Finish(OperationState.Succeeded, Lang.T("Plan"));
                    return;
                }
                using var cmd = db.CreateCommand();
                cmd.CommandText = single ? sql : await CommandText(profile, sql, token);
                // Show the last result set that returns columns; statements without columns only add to the affected count.
                var (shown, sets, changed) = await Display(cmd, sql, at, token);
                if (StructureWords().IsMatch(sql))
                {
                    completionsLoaded = false; // the next Ctrl+Space reads the new names
                    if (TypeWords().IsMatch(sql)) await TableSql.ReloadTypes(db, token);
                }
                await FollowCurrentDatabase(token); // a USE in the script moves the picker along
                op?.Statement(sql, clock.Elapsed, shown?.Count ?? changed);
                Remember(QueryOutcome.Succeeded, shown?.Count ?? changed);
                op?.Finish(OperationState.Succeeded, shown == null ? Lang.T("Affected rows: {0}", changed) : Lang.T("Rows shown: {0}", shown.Value.Count));
                message.Bind(TextBlock.TextProperty, Lang.Live(() =>
                {
                    if (shown is not { } r) return Lang.T("Affected rows: {0}", changed);
                    string text = Lang.T("Rows shown: {0}", r.Count) + (r.More ? Lang.T(" · limit 100") : "");
                    if (sets > 1) text += Lang.T(" · last of {0} result sets", sets);
                    if (changed > 0) text += " · " + Lang.T("Affected rows: {0}", changed);
                    return text;
                }));
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested && !stop.IsCancellationRequested)
                {
                    string timedOut = Lang.T("The query was stopped after {0} s, the query timeout of this connection.", profile.QueryTimeout);
                    op?.Error(timedOut, sql);
                    op?.Finish(OperationState.Failed, timedOut);
                    Remember(QueryOutcome.Failed, null, timedOut);
                    throw new TimeoutException(timedOut, ex);
                }
                bool cancelled = stop.IsCancellationRequested || ex is OperationCanceledException;
                if (!cancelled) op?.Error(ex.Message, sql);
                op?.Finish(cancelled ? OperationState.Cancelled : OperationState.Failed, cancelled ? Lang.T("Cancelled") : ex.Message);
                Remember(cancelled ? QueryOutcome.Cancelled : QueryOutcome.Failed, null, cancelled ? null : ex.Message);
                throw;
            }
        });
        execute.Click += async (_, _) => await Execute();
        explain.Click += async (_, _) => await Execute(analyze: false);
        estimate.Click += async (_, _) => await Execute(analyze: false);
        analyzeItem.Click += async (_, _) => await Execute(analyze: true);
        executeAll.Click += async (_, _) => await Execute(all: true);
        // A run from the history goes to the end of the console, selected, so Run executes just it; the console's
        // own text stays (Ctrl+Z takes the insert back). The run's database is picked again on the same connection.
        bool SelectSavedTarget(SavedQuery? query)
        {
            if (query?.Database is not { } name) return true;
            if ((query.ConnectionId == null || query.ConnectionId == profile.Id) &&
                database.ItemsSource is IReadOnlyList<string> names && names.Contains(name))
            {
                database.SelectedItem = name;
                return true;
            }
            if (profile.Engine != Engine.SQLite)
            {
                database.SelectedItem = null;
                missingTarget = name;
            }
            WarnMissingTarget(name);
            return false;
        }
        bool autoRun = SelectSavedTarget(source);
        RunSaved = () => autoRun ? Execute(all: true) : Task.CompletedTask;
        UseHistory = choice => InsertSql(choice.Record.Sql, choice.Record.Database, choice.Record.ConnectionId, choice.Run);
        UseSaved = choice =>
        {
            var q = choice.Query;
            if (!choice.NewConsole)
            {
                bool available = SelectSavedTarget(q);
                return InsertSql(q.Sql, null, profile.Id, choice.Run && available);
            }
            openSaved?.Invoke(q);
            return Task.CompletedTask;
        };
        async Task InsertSql(string sql, string? remembered, Guid connectionId, bool run)
        {
            if (string.IsNullOrWhiteSpace(sql)) return;
            if (connectionId == profile.Id && remembered is { } d && database.ItemsSource is IReadOnlyList<string> names && names.Contains(d))
                database.SelectedItem = d;
            string body = sql.Trim();
            var doc = editor.Document;
            if (string.IsNullOrWhiteSpace(doc.Text) || doc.Text == StarterSql) doc.Text = body;
            else doc.Insert(doc.TextLength, (doc.Text.EndsWith('\n') ? "\n" : "\n\n") + body);
            int start = doc.TextLength - body.Length;
            editor.Select(start, body.Length);
            editor.TextArea.Caret.Offset = doc.TextLength;
            editor.ScrollTo(doc.GetLineByOffset(start).LineNumber, 1);
            editor.Focus();
            if (run) await Execute();
        }
        async Task SaveQuery(bool asNew)
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            try
            {
                bool selected = editor.SelectionLength > 0;
                string sql = selected ? editor.SelectedText : editor.Text;
                if (string.IsNullOrWhiteSpace(sql)) return;
                SavedQuery? result;
                if (!asNew && !selected && source != null && editor.Text != source.Sql &&
                    saved.All().FirstOrDefault(q => q.Id == source.Id) is { } current && current.Sql == source.Sql)
                    result = saved.Save(current with { Sql = sql });
                else
                    result = await SaveQueryDialog.Create(saved, profile, sql, Database, source).ShowDialog<SavedQuery?>(owner);
                if (result == null) return;
                if (source != null) source = selected && sql != editor.Text ? null : result;
                message.Text = Lang.T("Saved „{0}“", result.Name);
                message.Res(TextBlock.ForegroundProperty, "Text.Success");
            }
            catch (Exception ex) { message.Text = ex.Message; message.Res(TextBlock.ForegroundProperty, "Text.Error"); }
        }
        saveQuery.Click += async (_, _) => await SaveQuery(false);
        saveAs.Click += async (_, _) => await SaveQuery(true);
        browse.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            try
            {
                if (await new SavedQueriesWindow(saved, profile).ShowDialog<SavedChoice?>(owner) is { } choice)
                    await UseSaved(choice);
            }
            catch (Exception ex) { message.Text = ex.Message; message.Res(TextBlock.ForegroundProperty, "Text.Error"); }
        };
        showHistory.Click += async (_, _) =>
        {
            if (history == null || TopLevel.GetTopLevel(this) is not Window owner) return;
            OpenHistory = new HistoryWindow(history, profile);
            try
            {
                if (await OpenHistory.ShowDialog<HistoryChoice?>(owner) is { } choice) await UseHistory(choice);
            }
            finally { OpenHistory = null; }
        };
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            { e.Handled = true; await SaveQuery(false); return; }
            if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control && HasChanges)
            { e.Handled = true; await ResultEditor!.Submit(); return; }
            if (ResultEditor?.value.IsKeyboardFocusWithin == true) return;
            if (e.Key == Key.E && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            { e.Handled = true; await Execute(analyze: false); return; }
            if (e.Key == Key.L && (e.KeyModifiers is (KeyModifiers.Control | KeyModifiers.Alt) or (KeyModifiers.Meta | KeyModifiers.Alt)))
            { e.Handled = true; FormatSql(); return; }
            if (e.Key == Key.Enter && (e.KeyModifiers & ~KeyModifiers.Shift) is KeyModifiers.Control or KeyModifiers.Meta)
            { e.Handled = true; await Execute(e.KeyModifiers.HasFlag(KeyModifiers.Shift)); }
        }, RoutingStrategies.Tunnel);
        left.Children.Add(message);
        export.Click += (_, _) =>
        {
            var menu = new ContextMenu { Placement = Avalonia.Controls.PlacementMode.BottomEdgeAlignedLeft };
            foreach (var (format, label) in new[] { (ExportFormat.Csv, "CSV"), (ExportFormat.Json, "JSON"), (ExportFormat.Insert, "SQL INSERT") })
            {
                var item = new MenuItem { Header = label };
                item.Click += async (_, _) => await Export(format);
                menu.Items.Add(item);
            }
            menu.Open(export);
        };

        async Task Export(ExportFormat format)
        {
            if (lastRun is not { } run || results.Shown is not { } set) return;
            var dialog = new ResultExportDialog(Lang.T("Export result"), format,
                Path.GetFileNameWithoutExtension(ResultExport.FileName(run.Sql, profile, format)), ResultExport.TargetTable(run.Sql, profile));
            var request = await (AskExport ?? (d => TopLevel.GetTopLevel(this) is Window owner ? d.Show(owner) : Task.FromResult<ResultExportRequest?>(null)))(dialog);
            if (request == null) return;
            string name = Path.GetFileName(request.Path);
            // A result cut at 100 rows is read again whole when its SQL only reads; SQL that changes data is not run twice,
            // so then only the rows shown are written, from memory.
            if (!set.More || await Changes(profile, run.Sql, default))
            {
                try
                {
                    long written = await ExportFile.Run(null, request, profile, default, async sink =>
                    {
                        await sink.Start(set.Names, set.Numeric, set.Formats);
                        foreach (var row in set.Values) await sink.Row(row);
                    });
                    ShowExported(name, new ExportDone(written, !set.More));
                }
                catch (Exception ex) { await work(_ => Task.FromException(ex)); }
                return;
            }
            long? rows = null;
            // The console's own connection, not a separate one: the SQL may rely on its session (search_path, temporary
            // tables, an open transaction), and a fresh connection would silently read something else.
            var op = log?.Start(Lang.T("Export {0} to {1}", Lang.T("result"), name), profile.Name);
            await work(async token =>
            {
                try
                {
                    rows = await DbWork.Run(db, () => ExportFile.Run(op, request, profile, token, async sink =>
                    {
                        if (run.Database is { } chosen)
                        {
                            using var use = db.CreateCommand();
                            use.CommandText = UseStatement(profile, chosen);
                            await use.ExecuteNonQueryAsync(token);
                        }
                        using var cmd = db.CreateCommand();
                        cmd.CommandTimeout = 0;
                        cmd.CommandText = await CommandText(profile, run.Sql, token);
                        await using var reader = await cmd.ExecuteReaderAsync(token);
                        // The file holds the last result set that returns columns, as the grid does; an earlier one is replaced.
                        do
                        {
                            if (reader.FieldCount == 0) continue;
                            var stream = new RowStream(null, reader);
                            await sink.Start(stream.Names, stream.Numeric, stream.Formats);
                            await foreach (var row in stream.Rows(token)) await sink.Row(row);
                        } while (await reader.NextResultAsync(token));
                    }), token);
                    op?.Finish(OperationState.Succeeded, op.Summary ?? Lang.T("Done"));
                }
                catch (Exception ex)
                {
                    bool cancelled = token.IsCancellationRequested || ex is OperationCanceledException;
                    if (op != null)
                    {
                        if (cancelled) op.Add(LogKind.Warning, Lang.T("Cancelled"));
                        else op.Error(ex.Message);
                        op.Finish(cancelled ? OperationState.Cancelled : OperationState.Failed,
                            cancelled ? Lang.T("Cancelled") : LogOperation.OneLine(ex.Message, 500));
                    }
                    throw;
                }
            });
            if (rows is { } count) ShowExported(name, new ExportDone(count, true));
        }
        ExportResult = Export;
        void ShowExported(string name, ExportDone done)
        {
            message.Bind(TextBlock.TextProperty, Lang.Live(() => Lang.T("Exported: {0}", name) + " · " + Lang.T("rows: {0}", done.Rows)
                + (done.Whole ? "" : Lang.T(" · only the rows shown: the SQL changes data, so it was not run again"))));
        }
        Exported = ShowExported;
    }

    /// Edit actions of the editor, and Format SQL.
    private static ContextMenu EditorMenu(TextEditor editor, Action formatSql)
    {
        MenuItem Item(string text, Action action)
        {
            var item = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label(text) };
            item.Click += (_, _) => { action(); editor.Focus(); };
            return item;
        }
        var cut = Item("Cut", editor.Cut);
        var copy = Item("Copy", editor.Copy);
        var menu = new ContextMenu { Items = { cut, copy, Item("Paste", editor.Paste), Item("Select all", editor.SelectAll), new Separator(), Item("Format SQL", formatSql) } };
        menu.Opening += (_, _) => cut.IsEnabled = copy.IsEnabled = editor.SelectionLength > 0;
        return menu;
    }

    internal readonly ResultGrid results = new();
    internal readonly ValuePanel value = new();
    internal readonly ToggleButton showValue = ValuePanel.Toggle();

    /// Shows the current result cell, read-only, in the value panel.
    internal void ShowValue()
    {
        if (!value.IsVisible) return;
        if (results.Shown is { } set && results.SelectedItem is string?[] row && set.Rows.IndexOf(row) is var r and >= 0
            && results.CurrentColumn is { } column && results.Columns.IndexOf(column) is var c and >= 0 && c < set.Names.Length)
            value.Show(set.Names[c], set.Values[r][c] ?? DBNull.Value, null, set.Formats[c]);
        else value.Show(null, null);
    }
    /// The SQL and database of the result on show, which an export runs again to get every row.
    private (string Sql, string? Database)? lastRun;
    /// Tells the status line about a finished export; for tests.
    internal Action<string, ExportDone>? Exported { get; private set; }

    internal sealed record ExportDone(long Rows, bool Whole);

    /// Exports the result on show in a format (asks what and where first); for the menu and tests.
    internal Func<ExportFormat, Task> ExportResult { get; private set; } = _ => Task.CompletedTask;
    /// Asks what to export and where; replaced in tests, which have no dialog to click.
    internal Func<ResultExportDialog, Task<ResultExportRequest?>>? AskExport { get; set; }

    /// Whether any statement of the SQL may change data, by ConsoleGuard's judgement.
    private static async Task<bool> Changes(Profile profile, string sql, CancellationToken token)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sql));
        using var script = new SqlScriptReader(stream, profile.Engine);
        while (await script.NextAsync(token) is { } statement)
            if (statement.Kind == SqlStatementKind.Copy
                || statement.Kind == SqlStatementKind.Sql && ConsoleGuard.Changes(statement.Text, profile.Engine)) return true;
        return false;
    }

    /// The command text the console runs: MySQL DELIMITER blocks become one batch of statements.
    private static async Task<string> CommandText(Profile profile, string sql, CancellationToken token)
    {
        if (profile.Engine != Engine.MySQL || !sql.Contains("DELIMITER", StringComparison.OrdinalIgnoreCase)) return sql;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sql));
        using var script = new SqlScriptReader(stream, Engine.MySQL);
        var batch = new System.Text.StringBuilder();
        while (await script.NextAsync(token) is { } statement)
            batch.Append(statement.Text).AppendLine(";");
        return batch.ToString();
    }

    /// SQL highlighting in the theme's colours, for the console and any other SQL view.
    internal static void UseSqlColors(TextEditor editor)
    {
        editor.Res(TextEditor.BackgroundProperty, "Bg.Editor").Res(TextEditor.ForegroundProperty, "Text.Primary")
            .Res(TextEditor.LineNumbersForegroundProperty, "Text.Muted");
        using (var syntax = typeof(ConsolePage).Assembly.GetManifestResourceStream("RowPeek.Sql.xshd")!)
        using (var xml = XmlReader.Create(syntax))
            editor.SyntaxHighlighting = HighlightingLoader.Load(xml, HighlightingManager.Instance);
        void Apply()
        {
            foreach (var name in new[] { "Keyword", "Literal", "Numeric", "Comment" })
                if (editor.SyntaxHighlighting.GetNamedColor(name) is { } color)
                    color.Foreground = new SimpleHighlightingBrush(AppTheme.ColorOf(editor, "Syntax." + name));
            editor.TextArea.TextView.Redraw();
        }
        editor.AttachedToVisualTree += (_, _) => Apply();
        editor.ActualThemeVariantChanged += (_, _) => Apply();
    }

    /// What a new, empty console starts with.
    internal const string StarterSql = "SELECT 1 AS result;";
    /// Puts a run from the history into this console (and runs it when asked).
    internal Func<Task> RunSaved { get; }
    internal Func<SavedChoice, Task> UseSaved { get; }
    internal Func<HistoryChoice, Task> UseHistory { get; }
    /// The history window while it is open, for tests.
    internal HistoryWindow? OpenHistory { get; private set; }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// Makes the chosen database the default for the next statements of this console.
    internal static string UseStatement(Profile p, string schema) => p.Engine == Engine.MySQL
        ? $"USE {p.Quote(schema)}"
        : schema == "public" ? "SET search_path TO public" : $"SET search_path TO {p.Quote(schema)}, public";

    private async Task FollowCurrentDatabase(CancellationToken token)
    {
        if (database.ItemsSource is not IReadOnlyList<string> names) return;
        using var cmd = db.CreateCommand();
        cmd.CommandText = profile.Engine == Engine.MySQL ? "SELECT DATABASE()" : "SELECT current_schema()";
        if (await cmd.ExecuteScalarAsync(token) is string current && names.FirstOrDefault(n => n == current) is { } match && match != Database)
            database.SelectedItem = match;
    }

    /// Loads identifiers once; if the session was busy the load is retried on the next completion request.
    private async Task LoadDbCompletions()
    {
        await work(async token =>
        {
            var words = new List<string>();
            var names = new List<string>();
            var qualified = new HashSet<(string, string)>();
            using var cmd = db.CreateCommand();
            if (profile.Engine == Engine.SQLite)
            {
                foreach (var table in await profile.Tables(db, token))
                {
                    words.Add(table.Table);
                    names.Add(table.Table);
                    using var col = db.CreateCommand();
                    col.CommandText = $"SELECT name FROM pragma_table_info({TableSql.Parameter(col, table.Table).ParameterName}, {TableSql.Parameter(col, table.Schema).ParameterName})";
                    using var colReader = await col.ExecuteReaderAsync(token);
                    while (await colReader.ReadAsync(token))
                        words.Add(colReader.GetString(0));
                }
            }
            else
            {
                cmd.CommandText = """
                    SELECT table_schema, table_name, column_name
                    FROM information_schema.columns
                    WHERE table_schema NOT IN ('information_schema','pg_catalog','performance_schema','mysql','sys')
                    ORDER BY table_schema, table_name, ordinal_position
                    """;
                using var reader = await cmd.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    words.Add(reader.GetString(0));
                    words.Add(reader.GetString(1));
                    words.Add(reader.GetString(2));
                    qualified.Add((reader.GetString(0), reader.GetString(1)));
                    names.Add(reader.GetString(0));
                    names.Add(reader.GetString(1));
                }
            }
            completions.Clear(); // a reload after DDL also forgets dropped names
            relations.Clear();
            relations.UnionWith(names.Where(n => n.Length > 0));
            relations.UnionWith(qualified.Select(q => q.Item1 + "." + q.Item2));
            foreach (var keyword in SqlKeywords) completions.TryAdd(keyword, keyword);
            foreach (var word in words.Where(w => w.Length > 0)) completions.TryAdd(word, Hint(word));
            foreach (var (schema, table) in qualified)
                completions.TryAdd(schema + "." + table, Hint(schema) + "." + Hint(table));
            completionsLoaded = true;
            completionStatus.Bind(TextBlock.TextProperty, Lang.Label("SQL hints ready · Ctrl+Space"));
        });
    }

    /// Database identifiers are retried only on an explicit Ctrl+Space, never on every typed letter.
    private async Task OpenCompletion(TextEditor editor, bool explicitRequest)
    {
        if (!completionsLoaded && explicitRequest) await LoadDbCompletions();
        completionWindow?.Close();
        // The hint replaces the word already typed before the caret, so Ctrl+Space after "sto" gives "stock".
        var document = editor.Document;
        int start = editor.CaretOffset;
        while (start > 0 && IsWordChar(document.GetCharAt(start - 1))) start--;
        var window = new CompletionWindow(editor.TextArea) { StartOffset = start };
        var list = window.CompletionList.CompletionData;
        // After FROM, JOIN, INTO or UPDATE only a table (or its schema) fits; columns there are noise.
        bool table = relations.Count > 0 && TableWord().IsMatch(document.GetText(Math.Max(0, start - 40), start - Math.Max(0, start - 40)));
        foreach (var (hint, insert) in completions.Where(x => !table || relations.Contains(x.Key)).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            list.Add(new SqlCompletionData(hint, insert));
        window.Closed += (_, _) => { if (completionWindow == window) completionWindow = null; };
        completionWindow = window;
        window.Show();
        if (start < editor.CaretOffset) window.CompletionList.SelectItem(document.GetText(start, editor.CaretOffset - start));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(FROM|JOIN|INTO|UPDATE)\s+\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex TableWord();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(CREATE|ALTER|DROP|RENAME)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex StructureWords();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(TYPE|DOMAIN|EXTENSION)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex TypeWords();

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    /// A name as SQL: plain lower-case-safe names stay bare, the rest (spaces, keywords, PostgreSQL capitals) is quoted.
    private string Hint(string name)
    {
        bool plain = name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            && !Reserved.Contains(name) && !(profile.Engine == Engine.PostgreSQL && name.Any(char.IsUpper));
        return plain ? name : profile.Quote(name);
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "alter", "and", "as", "asc", "between", "by", "case", "check", "column", "constraint", "create", "cross",
        "default", "delete", "desc", "distinct", "drop", "else", "end", "exists", "foreign", "from", "full", "grant",
        "group", "having", "in", "index", "inner", "insert", "into", "is", "join", "key", "left", "like", "limit",
        "not", "null", "offset", "on", "or", "order", "outer", "primary", "references", "right", "select", "set",
        "table", "then", "to", "union", "unique", "update", "user", "using", "values", "when", "where", "with"
    };
}

internal sealed class SqlCompletionData : ICompletionData
{
    private readonly string text, insert;
    public SqlCompletionData(string text, string insert) { this.text = text; this.insert = insert; }
    public IImage? Image => null;
    public string Text => text;
    public object Content => text;
    public object Description => insert;
    public double Priority => 0;
    public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        => textArea.Document.Replace(completionSegment, insert);
}
