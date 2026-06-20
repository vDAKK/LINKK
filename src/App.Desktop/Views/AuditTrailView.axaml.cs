using Avalonia.Controls;
using Avalonia.Platform.Storage;
using LINKK.Desktop.ViewModels;

namespace LINKK.Desktop.Views;

/// <summary>
/// Code-behind for <see cref="AuditTrailView"/>.
/// Wires the VM's <see cref="AuditTrailViewModel.SaveFileCallback"/> to
/// Avalonia's <see cref="IStorageProvider.SaveFilePickerAsync"/> so the VM
/// stays Avalonia-agnostic while the view owns the OS-level dialog.
/// </summary>
public partial class AuditTrailView : UserControl
{
    public AuditTrailView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is AuditTrailViewModel vm)
        {
            vm.SaveFileCallback = async (suggestedName, content) =>
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel is null) return;

                var ext = System.IO.Path.GetExtension(suggestedName).TrimStart('.');
                var mimeType = ext == "csv" ? "text/csv" : "application/json";

                var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Enregistrer l'export d'audit",
                    SuggestedFileName = suggestedName,
                    FileTypeChoices =
                    [
                        new FilePickerFileType(ext.ToUpperInvariant())
                        {
                            Patterns = [$"*.{ext}"],
                            MimeTypes = [mimeType],
                        }
                    ],
                }).ConfigureAwait(true);

                if (file is null) return;

                await using var stream = await file.OpenWriteAsync().ConfigureAwait(true);
                await stream.WriteAsync(content).ConfigureAwait(true);
            };
        }
    }
}
