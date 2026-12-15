using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace RowPeek;

internal sealed partial class DataPage
{
    internal StructurePage? Structure { get; private set; }
    internal Func<Func<LogOperation?, CancellationToken, Task>, Task>? StructureWork;
    internal Func<CancellationToken, Task>? RefreshStructure;
    internal Func<bool>? CanChangeStructure;
    /// Shows a warning where the owner shows them (the status bar); a refusal is not a failed operation.
    internal Action<string>? Warn;
    private readonly ToggleButton dataView = new() { Classes = { "tool", "text" }, IsChecked = true };
    private readonly ToggleButton structureView = new() { Classes = { "tool", "text" } };
    private readonly DockPanel dataContent = new();
    private bool stale;

    private void InitializeViews()
    {
        var controls = Children.ToArray();
        Children.Clear();
        dataContent.Children.AddRange(controls);
        static TextBlock Caption(string key)
        {
            var text = new TextBlock().Res(TextBlock.ForegroundProperty, "Text.Primary");
            text.Bind(TextBlock.TextProperty, Lang.Label(key));
            return text;
        }
        dataView.Content = Caption("Data");
        structureView.Content = Caption("Structure");
        dataView.Click += async (_, _) => await ShowData();
        structureView.Click += async (_, _) => await ShowStructure();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Children = { dataView, structureView } };
        SetDock(bar, Dock.Top);
        Children.Add(bar);
        Children.Add(dataContent);
    }

    private void UpdateViews()
    {
        dataView.IsChecked = Structure == null;
        structureView.IsChecked = Structure != null;
    }

    internal async Task ShowStructure()
    {
        if (IsView) return;
        UpdateViews();
        if (Structure != null) return;
        grid.CommitEdit();
        value.Commit();
        form.Commit();
        if (HasChanges && Warn != null)
        {
            Warn(Lang.T("Save or discard your changes first."));
            UpdateViews();
            return;
        }
        await (StructureWork ?? saveWork)((_, token) => LoadStructure(token, false));
    }

    internal async Task LoadStructure(CancellationToken token, bool initial)
    {
        if (HasChanges) throw new InvalidOperationException(Lang.T("Save or discard your changes first."));
        var loaded = await DbWork.Run(db, () => TableStructure.Load(db, profile, table, token), token);
        var tables = await DbWork.Run(db, () => profile.Tables(db, token), token);
        Structure = new StructurePage(profile.WithSchemaReadOnly(table.Schema, Locked), db, table, loaded, tables, StructureWork ?? saveWork, async (_, ct) =>
        {
            stale = true;
            if (RefreshStructure != null) await RefreshStructure(ct);
        }, Locked) { CanApply = CanChangeStructure };
        stale |= initial;
        Children.Remove(dataContent);
        Children.Add(Structure);
        UpdateViews();
    }

    internal async Task ShowData()
    {
        UpdateViews();
        if (Structure == null) return;
        if (HasChanges && Warn != null)
        {
            Warn(Lang.T("Save or discard your changes first."));
            dataView.IsChecked = false;
            structureView.IsChecked = true;
            return;
        }
        await work(async token =>
        {
            if (HasChanges) throw new InvalidOperationException(Lang.T("Save or discard your changes first."));
            if (stale)
            {
                keys = null;
                await ReadPage(0, "", null, false, token);
                stale = false;
            }
            Children.Remove(Structure);
            Structure = null;
            Children.Add(dataContent);
            UpdateViews();
        });
    }
}
