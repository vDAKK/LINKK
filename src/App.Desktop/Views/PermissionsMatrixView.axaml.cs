using Avalonia.Controls;
using Avalonia.Platform.Storage;
using LINKK.Desktop.ViewModels;

namespace LINKK.Desktop.Views;

/// <summary>
/// Code-behind for <see cref="PermissionsMatrixView"/>. Wires the CSV export to
/// Avalonia's StorageProvider so the ViewModel stays Avalonia-agnostic, mirroring
/// how MappingsView does it.
/// </summary>
public partial class PermissionsMatrixView : UserControl
{
    public PermissionsMatrixView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not PermissionsMatrixViewModel vm) return;

        vm.SaveFileCallback = async (suggestedName, content) =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null) return;

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Exporter la matrice des permissions",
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
            // UTF-8 BOM: without it Excel opens accented principal names as mojibake.
            await stream.WriteAsync(new System.Text.UTF8Encoding(true).GetBytes(content)).ConfigureAwait(true);
        };
    }
}
