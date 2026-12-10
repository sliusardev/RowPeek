using Avalonia.Controls;

namespace RowPeek;

internal sealed partial class DataPage
{
    private MenuItem CopyMenu()
    {
        var menu = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label("Copy as") };
        foreach (string format in new[] { "TSV", "TSV with headers", "CSV", "JSON", "Markdown", "SQL INSERT", "SQL UPDATE", "WHERE condition" })
        {
            var item = new MenuItem { [!MenuItem.HeaderProperty] = Lang.Label(format) };
            item.Click += async (_, _) => await grid.Copy(await CopyText(format));
            menu.Items.Add(item);
        }
        menu.SubmenuOpened += (_, _) =>
        {
            foreach (var item in menu.Items.OfType<MenuItem>().TakeLast(2))
                item.IsEnabled = keyIndices.Length > 0 && grid.SelectedItems.OfType<TableRow>().Any(r => !r.Inserted && !r.Deleted);
        };
        return menu;
    }

    internal async Task<string?> CopyText(string format)
    {
        var selection = grid.SelectedItems.OfType<TableRow>().ToHashSet();
        var selected = rows.Where(r => selection.Contains(r) && !r.Deleted).ToList();
        var visible = Enumerable.Range(0, columns.Length).Where(i => grid.Columns[i].IsVisible)
            .OrderBy(i => grid.Columns[i].DisplayIndex).ToArray();
        if (selected.Count == 0) return null;
        if (format is "SQL UPDATE" or "WHERE condition")
        {
            if (keyIndices.Length == 0) return null;
            var statements = new List<string>();
            foreach (var row in selected.Where(r => !r.Inserted && keyIndices.All(i => r[i].Original is not DBNull)))
            {
                string Original(int i) => SqlLiteral.Format(profile.Engine, row[i].Original);
                string condition = string.Join(" AND ", keyIndices.Select(i => $"{profile.Quote(columns[i])} = {Original(i)}"));
                if (format == "WHERE condition") statements.Add(condition);
                else
                {
                    var assignments = visible.Except(keyIndices).Select(i => $"{profile.Quote(columns[i])} = {Original(i)}").ToArray();
                    if (assignments.Length > 0) statements.Add($"UPDATE {Target} SET {string.Join(", ", assignments)} WHERE {condition};");
                }
            }
            return statements.Count == 0 ? null : string.Join(format == "WHERE condition" ? " OR " : Environment.NewLine, statements);
        }
        if (visible.Length == 0) return null;
        var names = visible.Select(i => columns[i]).ToArray();
        var texts = selected.Select(r => visible.Select(i => r[i].Value).ToArray()).ToList();
        if (format is "TSV" or "TSV with headers") return ResultExport.Tsv(names, texts, format == "TSV with headers");
        if (format == "Markdown") return ResultExport.Markdown(names, texts);
        static object? Current(TableCell cell)
        {
            object? value = cell.CopiedValue ?? (cell.Dirty ? cell.Value : cell.Original);
            return value is DBNull ? null : value;
        }
        var values = selected.Select(r => visible.Select(i => Current(r[i])).ToArray()).ToList();
        var set = new ResultSet(names, visible.Select(i => TableSql.IsNumeric(types[i])).ToArray(), texts, false, values,
            visible.Select(i => formats[i]).ToArray());
        var export = format switch { "CSV" => ExportFormat.Csv, "JSON" => ExportFormat.Json, "SQL INSERT" => ExportFormat.Insert,
            _ => throw new ArgumentOutOfRangeException(nameof(format)) };
        using var output = new StringWriter();
        await ResultExport.Write(ExportSettings.Of(export) with { InsertTable = Target }, set, profile, output);
        return output.ToString();
    }
}
