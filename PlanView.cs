using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RowPeek;

internal sealed class PlanView : DockPanel
{
    private readonly TreeView tree = new();
    private readonly StackPanel headings = new() { Orientation = Orientation.Horizontal };
    private readonly ValuePanel value = new();
    private readonly ToggleButton toggle = ValuePanel.Toggle();
    internal string Text { get; private set; } = "";

    internal PlanView()
    {
        var copy = ButtonIcons.Tool("Copy plan", ButtonIcons.CopyQuery);
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(Text);
        };
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Children = { copy, toggle } };
        SetDock(tools, Dock.Top);
        Children.Add(tools);
        var body = new DockPanel { Children = { headings, tree } };
        SetDock(headings, Dock.Top);
        Children.Add(ValuePanel.Beside(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = body
        }, value, toggle));
        tree.SelectionChanged += (_, _) =>
        {
            if (tree.SelectedItem is TreeViewItem { Tag: PlanNode n }) value.Show(n.Operation, n.Details);
        };
        tree.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.Shift) return;
            toggle.IsChecked = true;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    internal void Show(PlanNode root, string text, bool analyze)
    {
        Text = text;
        tree.Items.Clear();
        headings.Children.Clear();
        bool metrics = root.TotalCost != null || analyze || root.Rows != null || root.Operation == "query_block";
        int width = metrics ? 340 : 520;
        void Heading(string key, int size) => headings.Children.Add(new TextBlock
        {
            [!TextBlock.TextProperty] = Lang.Label(key), Width = size, Padding = new Thickness(6, 4),
            FontWeight = FontWeight.SemiBold
        });
        Heading("Operation", width);
        if (metrics) { Heading("Cost", 116); Heading("Rows", 78); }
        if (analyze) { Heading("Actual rows", 112); Heading("Actual time", 112); Heading("Loops", 64); }
        Heading("Details", 340);
        TreeViewItem Item(PlanNode node, int depth)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            TextBlock Cell(string? content, int size)
            {
                var block = new TextBlock { Text = content, Width = size, Padding = new Thickness(6, 2),
                    TextTrimming = TextTrimming.CharacterEllipsis };
                row.Children.Add(block);
                return block;
            }
            var name = Cell((node.FullScan ? "⚠ " : "") + node.Operation, Math.Max(100, width - 37 - depth * 16));
            ToolTip.SetTip(name, node.FullScan ? Lang.T("Full scan") + " · " + node.Operation : node.Operation);
            if (node.FullScan) name.Res(TextBlock.ForegroundProperty, "Text.Warning");
            if (metrics)
            {
                var cost = Cell((node.StartupCost is double start ? start.ToString("0.##", CultureInfo.InvariantCulture) + ".." : "")
                    + node.TotalCost?.ToString("0.##", CultureInfo.InvariantCulture), 116);
                if (root.TotalCost is > 0 && node.TotalCost is double total)
                {
                    var bar = new Border { Height = 2, Width = 110 * Math.Clamp(total / root.TotalCost.Value, 0, 1),
                        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
                    bar.Res(Border.BackgroundProperty, "Accent");
                    row.Children.Remove(cost);
                    row.Children.Add(new Grid { Children = { cost, bar } });
                }
                Cell(node.Rows?.ToString(CultureInfo.InvariantCulture), 78);
            }
            if (analyze)
            {
                var actual = Cell(node.ActualRows?.ToString(CultureInfo.InvariantCulture), 112);
                if (node.ErrorFactor is double factor)
                {
                    actual.Res(TextBlock.ForegroundProperty, "Text.Warning");
                    ToolTip.SetTip(actual, Lang.T("Estimate is off by ×{0}.", factor.ToString("0.##", CultureInfo.InvariantCulture)));
                }
                Cell(node.ActualMs is double time ? time.ToString("0.###", CultureInfo.InvariantCulture) + " ms" : "", 112);
                Cell(node.Loops?.ToString(CultureInfo.InvariantCulture), 64);
            }
            Cell(node.Details.Replace("\n", " · "), 340);
            var item = new TreeViewItem { Header = row, Tag = node, IsExpanded = true };
            foreach (var child in node.Children) item.Items.Add(Item(child, depth + 1));
            return item;
        }
        var first = Item(root, 0);
        tree.Items.Add(first);
        tree.SelectedItem = first;
    }
}
