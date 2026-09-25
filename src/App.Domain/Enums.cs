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
    /// <summary>List GUID (source) → List GUID (target). Filled as each list is migrated.</summary>
    ListId,
    /// <summary>Item identity. SourceKey = "&lt;sourceListId&gt;:&lt;sourceItemId&gt;", TargetKey = "&lt;targetItemId&gt;".</summary>
    ItemId,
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

public enum AuditLevel
{
    ErrorsOnly,
    Summary,
    Full,
}

public enum AuditEventType
{
    JobStarted,
    JobCompleted,
    JobFailed,
    JobPaused,
    JobCancelled,
    ArtifactMigrated,
    ArtifactSkipped,
    ArtifactFailed,
    PhaseSummary,

    /// <summary>A SharePoint permission was changed from the permissions
    /// matrix. Recorded per change so an ACL edit is never untraceable.</summary>
    PermissionChanged,
}

public enum AuditOutcome
{
    Success,
    Skipped,
    Failure,
    Info,
}
