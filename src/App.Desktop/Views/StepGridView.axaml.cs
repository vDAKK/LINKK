using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using LINKK.Desktop.ViewModels;

namespace LINKK.Desktop.Views;

/// <summary>
/// Code-behind for <see cref="StepGridView"/>.
///
/// Owns two pieces of follow-the-run behaviour that can't be expressed in
/// bindings: keeping the step in flight scrolled into view, and keeping the
/// journal pinned to its last line while it's expanded. Without the first one a
/// 30-step plan leaves the user staring at step 1 while step 17 is running.
/// </summary>
public partial class StepGridView : UserControl
{
    private INotifyCollectionChanged? _trackedLog;
    private MigrationViewModel? _trackedVm;

    public StepGridView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        DetachedFromVisualTree += (_, _) => Unsubscribe();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        Unsubscribe();

        if (DataContext is not MigrationViewModel vm)
        {
            return;
        }

        _trackedVm = vm;
        vm.PropertyChanged += OnViewModelPropertyChanged;

        _trackedLog = vm.LogLines;
        _trackedLog.CollectionChanged += OnLogChanged;
    }

    private void Unsubscribe()
    {
        if (_trackedLog is not null)
        {
            _trackedLog.CollectionChanged -= OnLogChanged;
            _trackedLog = null;
        }
        if (_trackedVm is not null)
        {
            _trackedVm.PropertyChanged -= OnViewModelPropertyChanged;
            _trackedVm = null;
        }
    }

    /// <summary>
    /// StepsDone ticks once per finished step, which is exactly when the row in
    /// flight moves — cheaper and steadier than reacting to every progress
    /// report, which fires several times a second inside a long list copy.
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(MigrationViewModel.StepsDone) or nameof(MigrationViewModel.StepsFailed)))
        {
            return;
        }
        ScrollRunningStepIntoView();
    }

    private void ScrollRunningStepIntoView()
    {
        if (_trackedVm is null)
        {
            return;
        }

        var running = _trackedVm.VisibleSteps.FirstOrDefault(r => r.IsRunning)
                      ?? _trackedVm.VisibleSteps.LastOrDefault(r => r.IsCompleted || r.IsFailed || r.IsSkipped);
        if (running is null)
        {
            return;
        }

        // Defer so the container exists: a row that has just changed state may
        // not have been realised yet when the property change fires.
        Dispatcher.UIThread.Post(() =>
        {
            if (StepsItems?.ContainerFromItem(running) is Control container)
            {
                container.BringIntoView();
            }
        }, DispatcherPriority.Background);
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _trackedVm?.IsJournalExpanded != true)
        {
            return;
        }

        // Defer to the next layout pass so the new line has been measured —
        // ScrollToEnd before the items are realised is a no-op.
        Dispatcher.UIThread.Post(() => JournalScroll?.ScrollToEnd(), DispatcherPriority.Background);
    }
}
