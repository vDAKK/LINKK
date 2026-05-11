using Avalonia.Controls;
using LINKK.Desktop.ViewModels;

namespace LINKK.Desktop.Views;

/// <summary>
/// Modal hosting <see cref="SiteCreationViewModel"/>. Wires the VM's
/// RequestClose callback to Window.Close so the VM stays Avalonia-agnostic
/// — same pattern as ItemPickerWindow.
/// </summary>
public partial class SiteCreationDialog : Window
{
    public SiteCreationDialog()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is SiteCreationViewModel vm)
        {
            vm.RequestClose = accepted => Close(accepted);
        }
    }
}
