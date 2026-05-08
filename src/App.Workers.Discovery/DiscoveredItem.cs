namespace LINKK.Workers.Discovery;

/// <summary>
/// A node in the discovery tree shown in the UI before the user picks what to migrate.
/// Not a domain entity — pure DTO for the discovery panel.
/// </summary>
public sealed record DiscoveredItem
{
    public required string Title { get; init; }
    public required string Url { get; init; }
    public required DiscoveredItemKind Kind { get; init; }
    public Guid? ListId { get; init; }
    public int? ItemCount { get; init; }
    public string? Template { get; init; }
    public string? ContentTypeName { get; init; }
    public bool HasUniqueRoleAssignments { get; init; }
}

public enum DiscoveredItemKind
{
    Site,
    List,
    Library,
    ContentType,
    Field,
    Group,
}
