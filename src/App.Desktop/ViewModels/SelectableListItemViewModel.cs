using CommunityToolkit.Mvvm.ComponentModel;
using LINKK.Workers.Discovery;

namespace LINKK.Desktop.ViewModels;

/// <summary>Wraps a DiscoveredItem with a mutable IsSelected for multi-select UI.</summary>
public partial class SelectableListItemViewModel : ObservableObject
{
    public DiscoveredItem Item { get; }

    [ObservableProperty]
    private bool _isSelected;

    public string Title => Item.Title;
    public string Kind => Item.Kind.ToString();
    public int? ItemCount => Item.ItemCount;
    public string Url => Item.Url;
    public bool HasUniqueRoleAssignments => Item.HasUniqueRoleAssignments;

    public SelectableListItemViewModel(DiscoveredItem item, bool selected = false)
    {
        Item = item;
        _isSelected = selected;
    }
}
