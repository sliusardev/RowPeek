using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;

namespace RowPeek;

internal sealed class FilterBuilderBar : StackPanel
{
    private readonly StackPanel rows = new() { Spacing = 3 };
    private readonly Button apply = new() { Classes = { "accent" }, [!ContentControl.ContentProperty] = Lang.Label("Apply") };
    private readonly TextBlock manual = new() { [!TextBlock.TextProperty] = Lang.Label("The WHERE text differs from these conditions; Apply will replace it.") };
    private readonly TextBlock precedence = new() { [!TextBlock.TextProperty] = Lang.Label("AND is applied before OR.") };
    private readonly Func<string, Task> onApply;
    private (string Name, Type Type, bool Key)[] fields = [];
    private string generated = "";
    private string applied = "";
    private sealed record Row(ComboBox Join, ComboBox Column, ComboBox Op, TextBox Value, TextBox Second, ComboBox Boolean)
    {
        public FilterCondition Condition => new(Join.SelectedIndex == 1, Column.SelectedItem as string ?? "",
            Op.SelectedItem as string ?? "=", Boolean.IsVisible ? Boolean.SelectedItem as string ?? "" : Value.Text ?? "", Second.Text ?? "");
    }

    public FilterBuilderBar(Func<string, Task> onApply)
    {
        this.onApply = onApply;
        Spacing = 4;
        Margin = new Thickness(8, 4);
        manual.Res(TextBlock.ForegroundProperty, "Text.Warning");
        manual.IsVisible = precedence.IsVisible = false;
        var add = new Button { [!ContentControl.ContentProperty] = Lang.Label("+ Condition") };
        var clear = new Button { [!ContentControl.ContentProperty] = Lang.Label("Clear") };
        add.Click += (_, _) => AddRow();
        clear.Click += async (_, _) => { rows.Children.Clear(); AddRow(); await Apply(); };
        apply.Click += async (_, _) => await Apply();
        KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && apply.IsEnabled) { e.Handled = true; await Apply(); }
        };
        Children.Add(manual);
        Children.Add(new ScrollViewer { MaxHeight = 180, Content = rows,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        Children.Add(precedence);
        Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { add, apply, clear } });
        AddRow();
    }

    public void SetColumns(string[] names, Type[] types, int[] keys)
    {
        var next = names.Select((name, i) => (name, types[i], keys.Contains(i))).ToArray();
        if (fields.SequenceEqual(next)) return;
        fields = next;
        foreach (var panel in rows.Children)
        {
            var row = (Row)panel.Tag!;
            var selected = row.Column.SelectedItem;
            row.Column.ItemsSource = names;
            row.Column.SelectedItem = selected;
        }
        ValidateRows();
    }

    public void WhereChanged(string text) => manual.IsVisible = text != applied;

    private async Task Apply()
    {
        if (!apply.IsEnabled) return;
        applied = generated;
        manual.IsVisible = false;
        await onApply(applied);
    }

    private Type TypeOf(string name) => fields.FirstOrDefault(f => f.Name == name).Type ?? typeof(string);

    private void AddRow()
    {
        var join = new ComboBox { ItemsSource = new[] { "AND", "OR" }, SelectedIndex = 0, Width = 72 };
        var column = new ComboBox { Width = 180, ItemsSource = fields.Select(f => f.Name).ToArray(), IsTextSearchEnabled = true };
        column.ItemTemplate = new FuncDataTemplate<string>((name, _) =>
        {
            var label = new TextBlock { Text = name };
            if (!fields.Any(f => f.Name == name && f.Key)) return label;
            return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4,
                Children = { ButtonIcons.Themed(ButtonIcons.Key, "Icon.Key", 13), label } };
        });
        var op = new ComboBox { Width = 155, ItemTemplate = new FuncDataTemplate<string>((label, _) =>
            new TextBlock { [!TextBlock.TextProperty] = Lang.Label(label) }) };
        op.Bind(ToolTip.TipProperty, Lang.Label("In LIKE and NOT LIKE, % and _ are wildcards; the other operators match the value as typed"));
        var value = new TextBox { Width = 150 };
        var second = new TextBox { Width = 150 };
        var boolean = new ComboBox { ItemsSource = new[] { "TRUE", "FALSE" }, SelectedIndex = 0 };
        var remove = ButtonIcons.Tool("Remove condition", ButtonIcons.Minus);
        var row = new Row(join, column, op, value, second, boolean);
        var line = new StackPanel { Tag = row, Orientation = Orientation.Horizontal, Spacing = 4,
            Children = { join, column, op, value, boolean, second, remove } };
        rows.Children.Add(line);
        void Inputs()
        {
            bool needs = FilterBuilder.NeedsValue(op.SelectedItem as string ?? "=");
            bool isBoolean = TypeOf(column.SelectedItem as string ?? "") == typeof(bool);
            boolean.IsVisible = needs && isBoolean;
            value.IsVisible = needs && !isBoolean;
            second.IsVisible = Equals(op.SelectedItem, "BETWEEN");
            ValidateRows();
        }
        void Operators()
        {
            var previous = op.SelectedItem;
            var choices = FilterBuilder.Operators(TypeOf(column.SelectedItem as string ?? ""));
            op.ItemsSource = choices;
            op.SelectedItem = previous is string item && choices.Contains(item) ? item : choices[0];
            Inputs();
        }
        remove.Click += (_, _) => { rows.Children.Remove(line); ValidateRows(); };
        column.SelectionChanged += (_, _) => Operators();
        op.SelectionChanged += (_, _) => Inputs();
        join.SelectionChanged += (_, _) => ValidateRows();
        boolean.SelectionChanged += (_, _) => ValidateRows();
        value.TextChanged += (_, _) => ValidateRows();
        second.TextChanged += (_, _) => ValidateRows();
        Operators();
    }

    private void ValidateRows()
    {
        var conditions = new List<FilterCondition>();
        bool valid = true;
        foreach (var line in rows.Children)
        {
            var row = (Row)line.Tag!;
            row.Join.IsVisible = line != rows.Children[0];
            line.Margin = row.Join.IsVisible ? default : new Thickness(76, 0, 0, 0);
            var condition = row.Condition;
            try
            {
                string fragment = FilterBuilder.Where([condition], TypeOf);
                if (fragment.Length > 0) conditions.Add(condition);
                DataValidationErrors.ClearErrors(row.Value);
                DataValidationErrors.ClearErrors(row.Second);
            }
            catch (FormatException e)
            {
                valid = false;
                DataValidationErrors.SetError(row.Value, e);
                if (row.Second.IsVisible) DataValidationErrors.SetError(row.Second, e);
            }
        }
        apply.IsEnabled = valid;
        generated = valid ? FilterBuilder.Where(conditions, TypeOf) : "";
        precedence.IsVisible = conditions.Skip(1).Select(c => c.Or).Distinct().Count() > 1;
    }
}
