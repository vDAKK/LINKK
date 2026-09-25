using Avalonia.Controls;

namespace LINKK.Desktop.Views;

/// <summary>
/// Code-behind for <see cref="MigrationView"/>.
///
/// The run journal and its auto-scroll moved into <see cref="StepGridView"/>
/// along with the journal itself, so nothing view-specific is left here.
/// </summary>
public partial class MigrationView : UserControl
{
    public MigrationView()
    {
        InitializeComponent();
    }
}
