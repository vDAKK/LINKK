namespace LINKK.Desktop.ViewModels;

public enum ToastType
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>
/// Lightweight static event bus for non-blocking UI feedback. ShellViewModel
/// subscribes once and renders the messages as floating cards in the bottom
/// right of the window. Any view-model can fire-and-forget a toast without
/// depending on a service or the visual tree:
///
/// <code>
///   ToastBus.Show("URL copiée", ToastType.Success);
/// </code>
///
/// We keep this static (rather than DI-injecting a service) precisely because
/// it's a UI affordance: there's no testable behaviour worth abstracting and
/// the call sites are leaf utility methods (clipboard helpers, command
/// callbacks) where threading another constructor argument adds noise without
/// payoff.
/// </summary>
public static class ToastBus
{
    public static event Action<string, ToastType>? Shown;

    public static void Show(string message, ToastType type = ToastType.Info) =>
        Shown?.Invoke(message, type);
}
