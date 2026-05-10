using Avalonia.Controls;
using LINKK.Desktop.ViewModels;

namespace LINKK.Desktop.Views;

/// <summary>
/// Modal dialog hosting the advanced item picker. Owns no logic — wires
/// the VM's <c>RequestClose</c> callback to <see cref="Window.Close"/> so
/// the VM stays decoupled from Avalonia. Initial page load is kicked off
/// in <see cref="OnOpened"/> rather than the constructor so the data
/// context is guaranteed to be bound by the time the request fires.
/// </summary>
public partial class ItemPickerWindow : Window
{
    public ItemPickerWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Opened += OnOpened;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is ItemPickerViewModel vm)
        {
            vm.RequestClose = accepted => Close(accepted);
        }
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (DataContext is ItemPickerViewModel vm)
        {
            await vm.LoadFirstPageAsync();
        }
    }
}
