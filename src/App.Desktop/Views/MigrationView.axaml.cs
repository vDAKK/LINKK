using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Threading;
using LINKK.Desktop.ViewModels;

namespace LINKK.Desktop.Views;

public partial class MigrationView : UserControl
{
    private INotifyCollectionChanged? _trackedLog;

    public MigrationView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>
    /// Wire up auto-scroll on the journal so newly-appended log lines bring
    /// the latest entry into view. Without this, a long migration leaves
    /// users staring at the first 6 lines (the start of the run) and they
    /// have to scroll down manually to see what's actually happening — and
    /// since the journal already lives inside a constrained DockPanel cell
    /// it's not always obvious to the user that the content overflowed.
    /// </summary>
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_trackedLog is not null)
        {
            _trackedLog.CollectionChanged -= OnLogChanged;
            _trackedLog = null;
        }

        if (DataContext is MigrationViewModel vm)
        {
            _trackedLog = vm.LogLines;
            _trackedLog.CollectionChanged += OnLogChanged;
        }
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add)
        {
            return;
        }
        // Defer to the next layout pass so the new line has been measured —
        // ScrollToEnd before the items are realised is a no-op.
        Dispatcher.UIThread.Post(() =>
        {
            JournalRunningScroll?.ScrollToEnd();
            JournalDoneScroll?.ScrollToEnd();
        }, DispatcherPriority.Background);
    }
}
