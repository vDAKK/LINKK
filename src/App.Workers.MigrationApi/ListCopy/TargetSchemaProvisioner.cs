using System.Xml.Linq;
using LINKK.Application.Jobs;
using LINKK.Domain;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Pre-creates target list fields that exist on source but not on target so the
/// list copy can map every column instead of silently dropping them.
///
/// Strategy: for type-faithful 1:1 we replay the source <c>SchemaXml</c> via
/// <c>AddFieldAsXmlAsync</c> — this preserves Required, DefaultValue, MaxLength,
/// Choices, etc. without re-deriving them. Lookup fields go through the typed API
/// because their <c>List</c> attribute references the source list id and must be
/// rewritten to the target id.
/// </summary>
public sealed class TargetSchemaProvisioner
{
    private readonly IJobStore _jobStore;
    private readonly ILogger<TargetSchemaProvisioner> _logger;

    public TargetSchemaProvisioner(IJobStore jobStore, ILogger<TargetSchemaProvisioner> logger)
    {
        _jobStore = jobStore;
        _logger = logger;
    }

    /// <summary>
    /// Per-list field provisioning result: how many fields landed on target, how many
    /// were skipped (unsupported type / dependency missing), how many failed.
    /// </summary>
    public sealed record SchemaProvisioningResult(int Created, int Skipped, int Failed);

    /// <summary>
    /// Returns a structured result with created / skipped / failed counts. Created &gt; 0
    /// means the caller should reload the target's field collection before computing
    /// the field plan.
    /// </summary>
    public async Task<SchemaProvisioningResult> EnsureFieldsAsync(
        Guid jobId,
        IList sourceList,
        IList targetList,
        CancellationToken cancellationToken)
    {
        var existing = targetList.Fields.AsEnumerable()
            .Select(f => SafeGet(() => f.InternalName, ""))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Two-pass ordering: regular fields first, Calculated last. A Calculated field's
        // SchemaXml carries a <Formula> + <FieldRefs> that reference other columns by
        // name; those columns must exist on the target before the calculated field is
        // added or SP rejects the formula.
        var orderedFields = sourceList.Fields.AsEnumerable()
            .OrderBy(f => SafeGet(() => f.FieldTypeKind, FieldType.Text) == FieldType.Calculated ? 1 : 0)
            .ToList();

        int created = 0, skipped = 0, failed = 0;
        foreach (var f in orderedFields)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var name = SafeGet(() => f.InternalName, "");
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }
            if (!IsCopyableField(f, name))
            {
                continue;
            }
            if (existing.Contains(name))
            {
                continue;
            }

            try
            {
                if (await TryCreateFieldAsync(jobId, targetList, f, cancellationToken).ConfigureAwait(false))
                {
                    created++;
                    _logger.LogInformation("Pre-created target field {Name} ({Type})", name, SafeGet(() => f.FieldTypeKind, FieldType.Text));
                }
                else
                {
                    skipped++;
                    _logger.LogInformation("Skipping target field {Name} ({Type}) — not yet supported by provisioner", name, SafeGet(() => f.FieldTypeKind, FieldType.Text));
                }
            }
            catch (Exception ex)
            {
                failed++;
                _logger.LogWarning(ex, "Failed to pre-create target field {Name} ({Type})", name, SafeGet(() => f.FieldTypeKind, FieldType.Text));
            }
        }
        _logger.LogInformation("Schema provision summary: created={Created} skipped={Skipped} failed={Failed}", created, skipped, failed);
        return new SchemaProvisioningResult(created, skipped, failed);
    }

    /// <summary>
    /// Decide whether a source field is something we should attempt to clone onto
    /// the target. We skip Hidden, well-known SP system fields, and ReadOnly columns
    /// EXCEPT for Calculated — calc fields are ReadOnly by nature but they ARE user
    /// data and we replay them via SchemaXml so SP recomputes the values on target.
    /// </summary>
    /// <summary>
    /// SP intrinsic field types that only make sense inside their parent
    /// list-template content type (Reservations / Calendar / Tasks). When
    /// we provision them onto a generic Custom List that doesn't have
    /// the matching list-template event receivers, SP's AddItem pipeline
    /// recognises the list as Reservations-shaped and rejects every row
    /// with the generic 500 "Cannot complete this action" — even when
    /// every other field is valid. The fields are also Sealed=TRUE so
    /// they can't be deleted or hidden after the fact.
    /// Skipping them at provisioning time keeps the target list as a
    /// clean Custom List and lets items land cleanly. Source items
    /// don't use them either (they live in the CT, not items).
    /// </summary>
    private static readonly HashSet<FieldType> IncompatibleSpecialFieldTypes =
    [
        FieldType.Recurrence,
        FieldType.AllDayEvent,
        FieldType.CrossProjectLink,
    ];

    private static bool IsCopyableField(IField f, string name)
    {
        if (SafeGet(() => f.Hidden, false))
        {
            return false;
        }
        if (SystemFields.Skip.Contains(name))
        {
            return false;
        }
        var typeKind = SafeGet(() => f.FieldTypeKind, FieldType.Text);
        if (IncompatibleSpecialFieldTypes.Contains(typeKind))
        {
            return false;
        }
        var readOnly = SafeGet(() => f.ReadOnlyField, false);
        if (readOnly && typeKind != FieldType.Calculated)
        {
            // ReadOnly + non-Calculated → SP-managed display/system column, not user data.
            return false;
        }
        return true;
    }

    private async Task<bool> TryCreateFieldAsync(Guid jobId, IList targetList, IField source, CancellationToken cancellationToken)
    {
        var name = source.InternalName;
        var title = SafeGet(() => source.Title, name);
        if (string.IsNullOrEmpty(title))
        {
            title = name;
        }
        var typeKind = SafeGet(() => source.FieldTypeKind, FieldType.Text);
        var multi = SafeGet(() => source.AllowMultipleValues, false);

        // Lookup fields can't be cloned via SchemaXml — the embedded List attribute
        // references the source list's GUID, which doesn't exist on the target tenant.
        // We resolve through the per-job ListId mapping and call the typed API.
        if (typeKind == FieldType.Lookup)
        {
            return await TryCreateLookupAsync(jobId, targetList, source, name, title, multi, cancellationToken).ConfigureAwait(false);
        }

        // For everything else, replay the source SchemaXml — most faithful 1:1.
        var sourceXml = SafeGet(() => source.SchemaXml, "");
        if (!string.IsNullOrEmpty(sourceXml))
        {
            try
            {
                var cleanedXml = SanitizeSchemaXml(sourceXml);
                await targetList.Fields.AddFieldAsXmlAsync(cleanedXml).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "AddFieldAsXmlAsync failed for {Name}; falling back to typed creation", name);
            }
        }

        return await TryCreateTypedAsync(targetList, source, name, title, typeKind, multi).ConfigureAwait(false);
    }

    /// <summary>
    /// Strip the source-tenant-specific identity (ID, SourceID, Version, StaticName mismatches)
    /// from a field SchemaXml so the target tenant generates a fresh identity. Keeping the
    /// original ID/SourceID can cause duplicate-id conflicts when the same field is recreated
    /// elsewhere.
    /// </summary>
    private static string SanitizeSchemaXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null)
            {
                return xml;
            }
            // Drop attributes that bind the field to its source environment.
            foreach (var attrName in new[] { "ID", "SourceID", "Version", "WebId", "ListId", "ColName", "RowOrdinal", "PrimaryKey" })
            {
                root.Attribute(attrName)?.Remove();
            }
            return root.ToString(SaveOptions.DisableFormatting);
        }
        catch
        {
            return xml;
        }
    }

    private async Task<bool> TryCreateLookupAsync(
        Guid jobId,
        IList targetList,
        IField source,
        string name,
        string title,
        bool multi,
        CancellationToken cancellationToken)
    {
        var lookupListRef = SafeGet(() => source.LookupList, "");
        if (string.IsNullOrEmpty(lookupListRef) || !Guid.TryParse(lookupListRef.Trim('{', '}'), out var srcLookupListId))
        {
            return false;
        }
        var listMapping = await _jobStore.FindMappingAsync(jobId, MappingType.ListId, srcLookupListId.ToString("D"), cancellationToken).ConfigureAwait(false);
        if (listMapping?.Status != MappingStatus.Resolved || !Guid.TryParse(listMapping.TargetKey, out var targetLookupListId))
        {
            _logger.LogInformation(
                "Lookup field {Name} → source list {SrcList} not yet migrated; field will be added after dependency is processed.",
                name, srcLookupListId);
            return false;
        }
        var lookupOpts = new FieldLookupOptions
        {
            InternalName = name,
            LookupListId = targetLookupListId,
            LookupFieldName = SafeGet(() => source.LookupField, "Title") ?? "Title",
        };
        if (multi)
        {
            await targetList.Fields.AddLookupMultiAsync(title, lookupOpts).ConfigureAwait(false);
        }
        else
        {
            await targetList.Fields.AddLookupAsync(title, lookupOpts).ConfigureAwait(false);
        }
        return true;
    }

    private static async Task<bool> TryCreateTypedAsync(IList targetList, IField source, string name, string title, FieldType typeKind, bool multi)
    {
        switch (typeKind)
        {
            case FieldType.Text:
                await targetList.Fields.AddTextAsync(title, new FieldTextOptions { InternalName = name }).ConfigureAwait(false);
                return true;

            case FieldType.Note:
                await targetList.Fields.AddMultilineTextAsync(title, new FieldMultilineTextOptions { InternalName = name }).ConfigureAwait(false);
                return true;

            case FieldType.Number:
            case FieldType.Integer:
            case FieldType.Counter:
                await targetList.Fields.AddNumberAsync(title, new FieldNumberOptions { InternalName = name }).ConfigureAwait(false);
                return true;

            case FieldType.Currency:
                await targetList.Fields.AddCurrencyAsync(title, new FieldCurrencyOptions { InternalName = name }).ConfigureAwait(false);
                return true;

            case FieldType.Boolean:
                await targetList.Fields.AddBooleanAsync(title, new FieldBooleanOptions { InternalName = name }).ConfigureAwait(false);
                return true;

            case FieldType.DateTime:
                await targetList.Fields.AddDateTimeAsync(title, new FieldDateTimeOptions { InternalName = name }).ConfigureAwait(false);
                return true;

            case FieldType.Choice:
                await targetList.Fields.AddChoiceAsync(title, new FieldChoiceOptions
                {
                    InternalName = name,
                    Choices = SafeGet(() => source.Choices?.ToArray(), null) ?? [],
                }).ConfigureAwait(false);
                return true;

            case FieldType.MultiChoice:
                await targetList.Fields.AddChoiceMultiAsync(title, new FieldChoiceMultiOptions
                {
                    InternalName = name,
                    Choices = SafeGet(() => source.Choices?.ToArray(), null) ?? [],
                }).ConfigureAwait(false);
                return true;

            case FieldType.URL:
                await targetList.Fields.AddUrlAsync(title, new FieldUrlOptions { InternalName = name }).ConfigureAwait(false);
                return true;

            case FieldType.User:
                if (multi)
                {
                    await targetList.Fields.AddUserMultiAsync(title, new FieldUserOptions { InternalName = name, SelectionMode = FieldUserSelectionMode.PeopleOnly }).ConfigureAwait(false);
                }
                else
                {
                    await targetList.Fields.AddUserAsync(title, new FieldUserOptions { InternalName = name, SelectionMode = FieldUserSelectionMode.PeopleOnly }).ConfigureAwait(false);
                }
                return true;

            default:
                return false;
        }
    }

    private static T SafeGet<T>(Func<T> getter, T fallback)
    {
        try
        {
            return getter();
        }
        catch (Exception ex) when (
            (ex.Message?.Contains("not yet loaded", StringComparison.OrdinalIgnoreCase) ?? false)
            || string.Equals(ex.GetType().Name, "ClientException", StringComparison.Ordinal))
        {
            return fallback;
        }
    }
}
