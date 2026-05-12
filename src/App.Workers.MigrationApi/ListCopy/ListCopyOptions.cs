using LINKK.Domain;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Per-list migration mode. ShareGate-equivalent split between full
/// schema-and-content copy versus targeted items-only copy into an
/// existing target list.
/// </summary>
public enum ListCopyMode
{
    /// <summary>Default: provision target list (or reuse), copy schema,
    /// views, formatters, content types, then items.</summary>
    StructureAndContent = 0,

    /// <summary>Copy ITEMS ONLY into an existing target list. Skips
    /// schema provisioning, CT linking, view replay, etc. The caller
    /// must provide <see cref="ListCopyOptions.TargetListId"/>.</summary>
    ItemsOnly = 1,
}

/// <summary>
/// What the migration pipeline should do with a list's customized Power
/// Apps form (when one is detected on the source list). The detector
/// surfaces these forms at scan time; the user chooses an action per
/// list, and the orchestrator does the right thing during list copy.
///
/// Migration of a form-app cross-tenant requires rewriting the
/// SharePoint DataSource bindings (TenantId / SiteId / ListId) inside
/// the .msapp and re-publishing on the target env — this is the
/// "Migrate" path. "Strip" just leaves the target list with the
/// default SharePoint form (no Power Apps customization). "None" is
/// the no-op default for lists without a custom form, AND the explicit
/// "skip — handle manually later" choice for lists that have one.
/// </summary>
public enum CustomFormAction
{
    /// <summary>No form action — the default. Used both for lists with
    /// no custom form AND lists with a custom form where the user opted
    /// out of automatic handling. The target list will use whatever
    /// form SharePoint defaults to after provisioning.</summary>
    None = 0,

    /// <summary>Re-package the source form-app for the target env, rewrite
    /// its (TenantId, SiteId, ListId) DataSource binding to point at the
    /// new target list, publish, and link as the target list's main form.
    /// Requires the orchestrator to have a target Power Platform env on
    /// hand — surfaced via <see cref="ListCopyOptions.TargetFormEnvironmentId"/>.</summary>
    Migrate = 1,

    /// <summary>Explicitly remove the form customization on the target —
    /// useful when the source form is broken, abandoned, or no longer
    /// needed. Implementation: ensure no <c>CustomFormUrl</c>/<c>FormDisplay</c>
    /// metadata is carried over and that the target list resets to the
    /// stock SharePoint form.</summary>
    Strip = 2,
}

public sealed record ListCopyOptions
{
    /// <summary>When false the target list (and its schema) is created/updated but
    /// the items themselves are not copied. Useful for staging the schema first.</summary>
    public bool CopyItems { get; init; } = true;
    public bool PreserveVersions { get; init; } = true;
    public bool PreserveAuthorEditor { get; init; } = false;
    public ConflictPolicy OnConflict { get; init; } = ConflictPolicy.Skip;
    public int MaxItems { get; init; } = int.MaxValue;
    public string? OverrideTargetTitle { get; init; }

    /// <summary>Per-list mode. Default StructureAndContent.</summary>
    public ListCopyMode Mode { get; init; } = ListCopyMode.StructureAndContent;

    /// <summary>Target list to copy items into when <see cref="Mode"/>
    /// is <see cref="ListCopyMode.ItemsOnly"/>. Required in that mode.
    /// Ignored otherwise (target list is provisioned by the copy).</summary>
    public Guid? TargetListId { get; init; }

    /// <summary>Optional CAML &lt;Where&gt; clause to filter source items.
    /// Applied in items-only mode (and elsewhere if set). Example:
    /// <c>&lt;Eq&gt;&lt;FieldRef Name='Status'/&gt;&lt;Value Type='Choice'&gt;Active&lt;/Value&gt;&lt;/Eq&gt;</c>.</summary>
    public string? ItemFilterCaml { get; init; }

    /// <summary>Explicit list of source item IDs to copy. When set, only
    /// these items are migrated (overrides <see cref="ItemFilterCaml"/>).
    /// Used by the advanced item picker.</summary>
    public IReadOnlyList<int>? ItemIds { get; init; }

    /// <summary>What to do with the source list's Power Apps customized
    /// form (when detected). Defaults to <see cref="CustomFormAction.None"/>,
    /// which both covers "no custom form on this list" and "user opted to
    /// leave it alone". See <see cref="CustomFormAction"/> for the migrate
    /// vs strip semantics.</summary>
    public CustomFormAction FormAction { get; init; } = CustomFormAction.None;

    /// <summary>Power Apps app GUID of the source form-app, captured at
    /// scan time. Required when <see cref="FormAction"/> is
    /// <see cref="CustomFormAction.Migrate"/> — that's what the form
    /// migration worker exports + rewrites.</summary>
    public string? SourceFormAppId { get; init; }

    /// <summary>Power Platform environment id that owns the source form-app.
    /// Captured by the detector; required for the export step.</summary>
    public string? SourceFormEnvironmentId { get; init; }

    /// <summary>Power Platform environment id that should host the migrated
    /// form-app on the target tenant. The user picks this in the form
    /// migration step UI — usually the target tenant's default env.
    /// Required when <see cref="FormAction"/> is
    /// <see cref="CustomFormAction.Migrate"/>.</summary>
    public string? TargetFormEnvironmentId { get; init; }
}

public sealed record ListCopyProgress
{
    public required int Processed { get; init; }
    public required int Total { get; init; }
    public string? CurrentItem { get; init; }
    public string? Phase { get; init; }
    public double PercentComplete => Total > 0 ? (double)Processed / Total : 0;
}

public sealed record ListCopyResult
{
    public required int ItemsCopied { get; init; }
    public int ItemsSkipped { get; init; }
    public int ItemsFailed { get; init; }
    public int ViewsCopied { get; init; }
    public int ColumnFormattersCopied { get; init; }
    public int FieldsCreated { get; init; }
    public int FieldsSkipped { get; init; }
    public int FieldsFailed { get; init; }
    public string? PowerAppsNote { get; init; }
    public required TimeSpan Duration { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];
    public string? TargetListUrl { get; init; }
}
