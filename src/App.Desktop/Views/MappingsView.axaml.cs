using Avalonia.Controls;
using Avalonia.Platform.Storage;
using LINKK.Desktop.ViewModels;

namespace LINKK.Desktop.Views;

/// <summary>
/// Code-behind for <see cref="MappingsView"/>.
/// Wires the VM's file dialog callbacks to Avalonia's StorageProvider so the VM
/// stays Avalonia-agnostic while the view owns the OS-level dialogs.
/// </summary>
public partial class MappingsView : UserControl
{
    public MappingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not MappingsViewModel vm) return;

        // Save callback — used by ExportCsvAsync
        vm.SaveFileCallback = async (suggestedName, content) =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null) return;

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Enregistrer l'export des mappings",
                SuggestedFileName = suggestedName,
                FileTypeChoices =
                [
                    new FilePickerFileType("CSV")
                    {
                        Patterns = ["*.csv"],
                        MimeTypes = ["text/csv"],
                    }
                ],
            }).ConfigureAwait(true);

            if (file is null) return;

            await using var stream = await file.OpenWriteAsync().ConfigureAwait(true);
            await stream.WriteAsync(content).ConfigureAwait(true);
        };

        // Open callback — used by ImportCsvAsync
        vm.OpenFileCallback = async () =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null) return null;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Importer un fichier CSV de mappings",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("CSV")
                    {
                        Patterns = ["*.csv"],
                        MimeTypes = ["text/csv"],
                    }
                ],
            }).ConfigureAwait(true);

            if (files is not { Count: > 0 }) return null;

            await using var stream = await files[0].OpenReadAsync().ConfigureAwait(true);
            using var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8);
            return await reader.ReadToEndAsync().ConfigureAwait(true);
        };
    }
}
