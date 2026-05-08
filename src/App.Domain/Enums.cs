namespace LINKK.Domain;

public enum JobState
{
    Created,
    Discovering,
    Planning,
    Running,
    Paused,
    Completed,
    Failed,
    Cancelled,
}

public enum ArtifactState
{
    Pending,
    InProgress,
    Completed,
    Failed,
    Skipped,
}

public enum ArtifactKind
{
    SiteFeature,
    SiteColumn,
    ContentType,
    TermSet,
    List,
    Library,
    Folder,
    Item,
    File,
    SitePermission,
    ListPermission,
    ItemPermission,
    SharePointGroup,
    Page,
    NavigationNode,
    Theme,
    Workflow,
}

public enum MappingType
{
    User,
    Group,
    ContentType,
    SiteColumn,
    Url,
    Term,
    Webpart,
}

public enum MappingStatus
{
    Unresolved,
    Resolved,
    Manual,
    Skipped,
}

public enum TenantTopology
{
    SameTenant,
    DifferentTenant,
}

public enum PageStrategy
{
    Preserve,
    Modernize,
    Hybrid,
}

public enum ConflictPolicy
{
    Skip,
    Overwrite,
    Rename,
    VersionedMerge,
}

public enum MigrationMode
{
    Full,
    Incremental,
    ResumeFailedOnly,
    DryRun,
}
