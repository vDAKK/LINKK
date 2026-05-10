using CommunityToolkit.Mvvm.ComponentModel;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// One toast card. Lives in <see cref="ShellViewModel.Toasts"/> for as long
/// as it's visible; ShellViewModel removes it after the auto-dismiss timer
/// elapses. The boolean flags drive the card's colour scheme via
/// <c>Classes.toast-success</c>-style attached classes in MainWindow.
/// </summary>
public partial class ToastViewModel : ObservableObject
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Message { get; }
    public ToastType Type { get; }

    public bool IsSuccess => Type == ToastType.Success;
    public bool IsWarning => Type == ToastType.Warning;
    public bool IsError => Type == ToastType.Error;
    public bool IsInfo => Type == ToastType.Info;

    public ToastViewModel(string message, ToastType type)
    {
        Message = message;
        Type = type;
    }
}
