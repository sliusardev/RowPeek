using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace RowPeek;

internal sealed partial class MainWindow
{
    private static FilePickerFileType ConnectionsFile => new(Lang.T("JSON")) { Patterns = ["*.json"] };

    private void TransferStatus(string message, string tone)
    {
        status.Text = message;
        status.Res(TextBlock.ForegroundProperty, tone);
    }

    private async Task ExportConnections()
    {
        try
        {
            var dialog = new ConnectionExportDialog(sessions.Select(s => s.Profile));
            if (!await dialog.Window.ShowDialog<bool>(this)) return;
            var file = await StorageProvider.SaveFilePickerAsync(new()
            {
                SuggestedFileName = "rowpeek-connections.json", DefaultExtension = "json",
                FileTypeChoices = [ConnectionsFile]
            });
            if (file == null) return;
            var json = dialog.Json();
            await using (var stream = await file.OpenWriteAsync())
            {
                if (stream.CanSeek) stream.SetLength(0);
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(json);
            }
            TransferStatus(Lang.T("Exported {0} connections to {1}", dialog.Selected.Count(), file.Name), "Text.Success");
        }
        catch (Exception ex) { TransferStatus(ex.Message, "Text.Error"); }
    }

    private async Task ImportConnections()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new() { FileTypeFilter = [ConnectionsFile] });
            if (files.Count == 0) return;
            string json;
            await using (var stream = await files[0].OpenReadAsync())
            using (var reader = new StreamReader(stream))
                json = await reader.ReadToEndAsync();
            var plan = ConnectionTransfer.Plan(json, sessions.Select(s => s.Profile).ToList());
            var dialog = new ConnectionImportDialog(plan);
            if (!await dialog.Window.ShowDialog<bool>(this)) return;
            foreach (var profile in ProfileStore.Import(dialog.Selected)) AddSession(profile);
            if (current == null && sessions.Count > 0) tree.SelectedItem = sessions[0].Node;
            UpdateChrome();
        }
        catch (FormatException) { TransferStatus(Lang.T("This is not a RowPeek connections file."), "Text.Error"); }
        catch (Exception ex) { TransferStatus(ex.Message, "Text.Error"); }
    }
}
