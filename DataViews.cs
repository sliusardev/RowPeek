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
using Npgsql;
using NpgsqlTypes;

namespace RowPeek;

internal sealed class ResultGrid : DataGrid
{
    protected override Type StyleKeyOverride => typeof(DataGrid);
    public ResultGrid()
    {
        IsReadOnly = true;
        CanUserResizeColumns = true;
        CanUserSortColumns = false;
        GridLinesVisibility = DataGridGridLinesVisibility.All;
        HeadersVisibility = DataGridHeadersVisibility.Column;
        FontSize = 13;
        RowHeight = 28;
        AutoGenerateColumns = false;
        Background = Brush.Parse("#2B2D30");
        HorizontalGridLinesBrush = Brush.Parse("#45494F");
        VerticalGridLinesBrush = Brush.Parse("#45494F");
        ColumnHeaderHeight = 32;
        BorderThickness = new Thickness(0);
        ApplyDensity();
    }

    public void ApplyDensity()
    {
        RowHeight = UiSettings.Compact ? 24 : 28;
        FontSize = UiSettings.Compact ? 12 : 13;
        ColumnHeaderHeight = UiSettings.Compact ? 30 : 32;
    }

    public async Task<(string[] Names, int Count, bool More)> Display(DbDataReader reader, CancellationToken token)
    {
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var rows = new List<List<string>>();
        while (rows.Count < 100 && await reader.ReadAsync(token))
            rows.Add(Enumerable.Range(0, names.Length).Select(i => reader.IsDBNull(i) ? "NULL" :
                reader.GetValue(i) is byte[] bytes ? $"[{bytes.Length} B]" : reader.GetValue(i).ToString() ?? "").ToList());
        bool more = rows.Count == 100 && await reader.ReadAsync(token);
        Columns.Clear();
        for (int i = 0; i < names.Length; i++)
            Columns.Add(new DataGridTextColumn { Header = names[i], Binding = new Binding($"[{i}]"), MinWidth = 92 });
        ItemsSource = rows;
        return (names, rows.Count, more);
    }
}

internal sealed class ConsolePage : Grid
{
    private readonly HashSet<string> completions = new(StringComparer.OrdinalIgnoreCase);
    private CompletionWindow? completionWindow;
    private readonly TextBlock completionStatus = new() { VerticalAlignment = VerticalAlignment.Center };
    private static readonly string[] SqlKeywords =
    [
        "SELECT", "FROM", "WHERE", "JOIN", "LEFT", "RIGHT", "INNER", "ON",
        "GROUP BY", "ORDER BY", "LIMIT", "OFFSET", "INSERT", "INTO", "VALUES",
        "UPDATE", "SET", "DELETE", "CREATE", "ALTER", "DROP", "TRUNCATE",
        "COUNT", "DISTINCT", "AS", "AND", "OR", "NOT", "IN", "IS", "NULL",
        "LIKE", "ILIKE", "BETWEEN", "EXISTS", "UNION", "WITH", "HAVING"
    ];

    public ConsolePage(Profile profile, DbConnection db, TableName? activeTable, Func<Func<CancellationToken, Task>, Task> work)
    {
        RowDefinitions = new RowDefinitions("Auto,Auto,*,4,*");
        var execute = new Button { [!Button.ContentProperty] = Lang.Label("Run SQL"), Margin = new Thickness(8, 4) };
        ButtonIcons.Set(execute, ButtonIcons.Run);
        var target = new TextBlock { VerticalAlignment = VerticalAlignment.Center, [!TextBlock.TextProperty] = Lang.Live(() =>
            activeTable == null
                ? Lang.T("SQL target: connection {0}", profile.Name)
                : Lang.T("SQL target: connection {0} · table {1}.{2}", profile.Name, activeTable.Schema, activeTable.Table)) };
        var message = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        completionStatus.Bind(TextBlock.TextProperty, Lang.Label("SQL hints: Ctrl+Space"));
        Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { execute, target, message } });
        SetRow(completionStatus, 1);
        completionStatus.Margin = new Thickness(10, 0, 0, 4);
        completionStatus.Foreground = Brush.Parse("#A5B9CD");
        Children.Add(completionStatus);
        var editor = new TextEditor { Text = "SELECT 1 AS result;", ShowLineNumbers = true, FontSize = 15,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"), Padding = new Thickness(8) };
        using var syntax = typeof(ConsolePage).Assembly.GetManifestResourceStream("RowPeek.Sql.xshd")!;
        using var xml = XmlReader.Create(syntax);
        editor.SyntaxHighlighting = HighlightingLoader.Load(xml, HighlightingManager.Instance);
        editor.TextArea.TextEntered += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Text)) return;
            if (e.Text == "." || (e.Text.Length == 1 && char.IsLetter(e.Text[0])))
                OpenCompletion(editor);
        };
        editor.TextArea.TextEntering += (_, e) =>
        {
            if (completionWindow == null || string.IsNullOrEmpty(e.Text)) return;
            if (!char.IsLetterOrDigit(e.Text[0]) && e.Text[0] != '_')
                completionWindow.CompletionList.RequestInsertion(e);
        };
        editor.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Space && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                OpenCompletion(editor);
            }
        }, RoutingStrategies.Bubble);
        SetRow(editor, 2);
        Children.Add(editor);
        var split = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        SetRow(split, 3);
        Children.Add(split);
        var results = new ResultGrid();
        void ApplyDensity() => results.ApplyDensity();
        ApplyDensity();
        UiSettings.Changed += ApplyDensity;
        DetachedFromVisualTree += (_, _) => UiSettings.Changed -= ApplyDensity;
        SetRow(results, 4);
        Children.Add(results);
        foreach (var keyword in SqlKeywords) completions.Add(keyword);
        _ = LoadDbCompletions(profile, db, work);
        Task Execute() => work(async token =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = string.IsNullOrEmpty(editor.SelectedText) ? editor.Text : editor.SelectedText;
            using var reader = await cmd.ExecuteReaderAsync(token);
            var result = await results.Display(reader, token);
            bool affected = reader.FieldCount == 0;
            int changed = reader.RecordsAffected;
            message.Bind(TextBlock.TextProperty, Lang.Live(() => affected ? Lang.T("Affected rows: {0}", changed) :
                Lang.T("Rows shown: {0}", result.Count) + (result.More ? Lang.T(" · limit 100") : "")));
        });
        execute.Click += async (_, _) => await Execute();
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
            { e.Handled = true; await Execute(); }
        }, RoutingStrategies.Tunnel);
    }

    private async Task LoadDbCompletions(Profile profile, DbConnection db, Func<Func<CancellationToken, Task>, Task> work)
    {
        await work(async token =>
        {
            var words = new List<string>();
            using var cmd = db.CreateCommand();
            if (profile.Engine == Engine.SQLite)
            {
                cmd.CommandText = "SELECT name FROM main.sqlite_schema WHERE type='table' AND name NOT GLOB 'sqlite_*' ORDER BY name";
                using var tableReader = await cmd.ExecuteReaderAsync(token);
                var tables = new List<string>();
                while (await tableReader.ReadAsync(token))
                    tables.Add(tableReader.GetString(0));
                words.AddRange(tables);
                foreach (var table in tables)
                {
                    using var col = db.CreateCommand();
                    col.CommandText = $"PRAGMA table_info({profile.Quote(table)})";
                    using var colReader = await col.ExecuteReaderAsync(token);
                    while (await colReader.ReadAsync(token))
                        words.Add(colReader.GetString(1));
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
            completionStatus.Bind(TextBlock.TextProperty, Lang.Label("SQL hints ready · Ctrl+Space"));
        });
    }

    private void OpenCompletion(TextEditor editor)
    {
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
