using System.Data.Common;
using System.Xml;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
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
internal sealed record ResultSet(string[] Names, bool[] Numeric, List<string?[]> Rows, bool More);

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
        ApplyDensity();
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
    }

    /// The first 100 rows of the reader's current result set, as text; touches no control, so it may run off the UI thread.
    public static async Task<ResultSet> Read(DbDataReader reader, CancellationToken token)
    {
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var formats = Enumerable.Range(0, names.Length).Select(i => TableSql.FormatterFor(reader.GetDataTypeName(i))).ToArray();
        var numeric = Enumerable.Range(0, names.Length).Select(i => TableSql.IsNumeric(reader.GetFieldType(i))).ToArray();
        var rows = new List<string?[]>();
        while (rows.Count < 100 && await reader.ReadAsync(token))
            rows.Add(Enumerable.Range(0, names.Length).Select(i => reader.IsDBNull(i) ? null : formats[i](TableSql.ReadCell(reader, i))).ToArray());
        bool more = rows.Count == 100 && await reader.ReadAsync(token);
        return new ResultSet(names, numeric, rows, more);
    }

    public async Task<(int Count, bool More)> Display(DbDataReader reader, CancellationToken token) => Show(await Read(reader, token));

    public (int Count, bool More) Show(ResultSet set)
    {
        var (names, numeric, rows, more) = set;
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

internal sealed class ConsolePage : Grid
{
    private readonly HashSet<string> completions = new(StringComparer.OrdinalIgnoreCase);
    private CompletionWindow? completionWindow;
    private bool completionsLoaded;
    private readonly TextBlock completionStatus = new() { VerticalAlignment = VerticalAlignment.Center, Classes = { "caption" }, Margin = new Thickness(0, 0, 10, 0) };
    private readonly Profile profile;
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

    public ConsolePage(Profile profile, DbConnection db, TableName? activeTable, Func<Func<CancellationToken, Task>, Task> work, OperationLog? log = null,
        string? text = null, IReadOnlyList<string>? schemas = null, string? schema = null, QueryHistory? history = null)
    {
        this.profile = profile;
        this.db = db;
        this.work = work;
        RowDefinitions = new RowDefinitions("Auto,*,Auto,*");
        var execute = ButtonIcons.Tool("Run SQL", ButtonIcons.Run);
        execute.Classes.Add("run");
        var showHistory = ButtonIcons.Tool("Query history", ButtonIcons.History);
        showHistory.Classes.Add("history");
        showHistory.IsVisible = history != null;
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
            target = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Classes = { "caption" }, Margin = new Thickness(8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis, [!TextBlock.TextProperty] = Lang.Live(() => Lang.T("SQL target: connection {0}", profile.Name)) };
        // Warns before running: SQL that changes data is refused in a read-only database.
        var lockedBadge = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(8, 0, 0, 0) };
        lockedBadge.Res(TextBlock.ForegroundProperty, "Text.Warning");
        lockedBadge.Bind(TextBlock.TextProperty, Lang.Label("Read-only"));
        lockedBadge.Bind(ToolTip.TipProperty, Lang.Label("SQL that changes data is not run in this database; reading works as usual."));
        void ShowLock() => lockedBadge.IsVisible = profile.ReadOnly || (Database ?? ConsoleGuard.DefaultSchema(profile)) is { } at && profile.IsReadOnly(at);
        ShowLock();
        database.SelectionChanged += (_, _) => ShowLock();
        var message = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(10, 0) };
        completionStatus.Bind(TextBlock.TextProperty, Lang.Label("SQL hints: Ctrl+Space"));
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { completionStatus } };
        DockPanel.SetDock(right, Dock.Right);
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children = { execute, showHistory, ButtonIcons.Separator(), target, lockedBadge } };
        Children.Add(new Border { Classes = { "toolbar" }, Child = new DockPanel { Children = { right, left } } });
        var editor = new TextEditor { Text = text ?? StarterSql, ShowLineNumbers = true, FontSize = 14,
            FontFamily = DataPage.Mono, Padding = new Thickness(8) };
        UseSqlColors(editor);
        editor.TextArea.TextEntered += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Text)) return;
            if (e.Text == "." || (e.Text.Length == 1 && char.IsLetter(e.Text[0])))
                _ = OpenCompletion(editor, false);
        };
        editor.TextArea.TextEntering += (_, e) =>
        {
            if (completionWindow == null || string.IsNullOrEmpty(e.Text)) return;
            if (!char.IsLetterOrDigit(e.Text[0]) && e.Text[0] != '_')
                completionWindow.CompletionList.RequestInsertion(e);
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
        var results = new ResultGrid();
        results.NumberRows(() => 0);
        void ApplyDensity() => results.ApplyDensity();
        AttachedToVisualTree += (_, _) => { UiSettings.Changed += ApplyDensity; ApplyDensity(); };
        DetachedFromVisualTree += (_, _) => UiSettings.Changed -= ApplyDensity;
        SetRow(results, 3);
        Children.Add(results);
        foreach (var keyword in SqlKeywords) completions.Add(keyword);
        _ = LoadDbCompletions();
        Task Execute() => work(async stop =>
        {
            string sql = string.IsNullOrEmpty(editor.SelectedText) ? editor.Text : editor.SelectedText;
            var op = log?.Start(Lang.T("SQL console"), profile.Name);
            var started = DateTimeOffset.Now;
            string? at = Database;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Remember(QueryOutcome outcome, long? rows, string? error = null)
            {
                if (!profile.NoHistory) history?.Add(new QueryRecord(started, profile.Id, profile.Name, at, sql, clock.ElapsedMilliseconds, rows, outcome, error));
            }
            // The connection's query timeout stops a run the same way the Stop button does.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            if (profile.QueryTimeout > 0) limit.CancelAfter(TimeSpan.FromSeconds(profile.QueryTimeout));
            var token = limit.Token;
            try
            {
                if (profile.ReadOnly && Profile.SwitchesReadOnly(sql))
                    throw new InvalidOperationException(Lang.T("This connection is read-only; SQL that switches it to read write is not run."));
                if (await ConsoleGuard.ReadOnlyTarget(profile, sql, Database, token) is { } locked)
                    throw new InvalidOperationException(Lang.T("{0} is marked read-only in RowPeek, so SQL that changes it is not run: {1}",
                        locked.Schema, LogOperation.OneLine(locked.Statement, 200)));
                if (profile.ReadOnlyReset is { } reset)
                {
                    using var again = db.CreateCommand();
                    again.CommandText = reset;
                    // Inside a failed PostgreSQL transaction only ROLLBACK runs; the session is still read-only then.
                    try { await again.ExecuteNonQueryAsync(token); }
                    catch (Npgsql.PostgresException ex) when (ex.SqlState == "25P02") { }
                }
                if (Database is { } chosen)
                {
                    using var use = db.CreateCommand();
                    use.CommandText = UseStatement(profile, chosen);
                    await use.ExecuteNonQueryAsync(token);
                }
                using var cmd = db.CreateCommand();
                cmd.CommandText = sql;
                if (profile.Engine == Engine.MySQL && sql.Contains("DELIMITER", StringComparison.OrdinalIgnoreCase))
                {
                    using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sql));
                    using var script = new SqlScriptReader(stream, Engine.MySQL);
                    var batch = new System.Text.StringBuilder();
                    while (await script.NextAsync(token) is { } statement)
                        batch.Append(statement.Text).AppendLine(";");
                    cmd.CommandText = batch.ToString();
                }
                // Show the last result set that returns columns; statements without columns only add to the affected count.
                var (last, sets, changed) = await DbWork.Run(db, async () =>
                {
                    using var reader = await cmd.ExecuteReaderAsync(token);
                    ResultSet? found = null;
                    int count = 0;
                    do
                    {
                        if (reader.FieldCount > 0) { found = await ResultGrid.Read(reader, token); count++; }
                    } while (await reader.NextResultAsync(token));
                    int affected = Math.Max(0, reader.RecordsAffected);
                    await reader.DisposeAsync();
                    return (found, count, affected);
                }, token);
                // MySQL may end an interrupted statement normally (SLEEP returns 1), so a stopped run is checked here too.
                token.ThrowIfCancellationRequested();
                (int Count, bool More)? shown = last == null ? null : results.Show(last);
                if (shown == null) results.Clear();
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
        // A run from the history goes to the end of the console, selected, so Run executes just it; the console's
        // own text stays (Ctrl+Z takes the insert back). The run's database is picked again on the same connection.
        UseHistory = async choice =>
        {
            var r = choice.Record;
            if (r.ConnectionId == profile.Id && r.Database is { } d && database.ItemsSource is IReadOnlyList<string> names && names.Contains(d))
                database.SelectedItem = d;
            string body = r.Sql.Trim();
            var doc = editor.Document;
            if (string.IsNullOrWhiteSpace(doc.Text) || doc.Text == StarterSql) doc.Text = body;
            else doc.Insert(doc.TextLength, (doc.Text.EndsWith('\n') ? "\n" : "\n\n") + body);
            int start = doc.TextLength - body.Length;
            editor.Select(start, body.Length);
            editor.TextArea.Caret.Offset = doc.TextLength;
            editor.ScrollTo(doc.GetLineByOffset(start).LineNumber, 1);
            editor.Focus();
            if (choice.Run) await Execute();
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
            if (e.Key == Key.Enter && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
            { e.Handled = true; await Execute(); }
        }, RoutingStrategies.Tunnel);
        left.Children.Add(message);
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
            using var cmd = db.CreateCommand();
            if (profile.Engine == Engine.SQLite)
            {
                foreach (var table in await profile.Tables(db, token))
                {
                    words.Add(table.Table);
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
                    words.Add(reader.GetString(0) + "." + reader.GetString(1));
                }
            }
            foreach (var word in words.Where(w => w.Length > 0)) completions.Add(word);
            completionsLoaded = true;
            completionStatus.Bind(TextBlock.TextProperty, Lang.Label("SQL hints ready · Ctrl+Space"));
        });
    }

    /// Database identifiers are retried only on an explicit Ctrl+Space, never on every typed letter.
    private async Task OpenCompletion(TextEditor editor, bool explicitRequest)
    {
        if (!completionsLoaded && explicitRequest) await LoadDbCompletions();
        completionWindow?.Close();
        completionWindow = new CompletionWindow(editor.TextArea);
        var list = completionWindow.CompletionList.CompletionData;
        foreach (var candidate in completions.OrderBy(x => x))
            list.Add(new SqlCompletionData(candidate));
        completionWindow.Closed += (_, _) => completionWindow = null;
        completionWindow.Show();
    }
}

internal sealed class SqlCompletionData : ICompletionData
{
    private readonly string text;
    public SqlCompletionData(string text) => this.text = text;
    public IImage? Image => null;
    public string Text => text;
    public object Content => text;
    public object Description => text;
    public double Priority => 0;
    public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        => textArea.Document.Replace(completionSegment, text);
}
