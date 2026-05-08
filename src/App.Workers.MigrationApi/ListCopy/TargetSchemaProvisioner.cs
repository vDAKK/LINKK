using LINKK.Application.Jobs;
using LINKK.Domain;
using Microsoft.Extensions.Logging;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;

namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// Pre-creates target list fields that exist on source but not on target so the
/// list copy can map every column instead of silently dropping them. Best-effort:
/// fields whose type can't be reproduced (Calculated with formulas, Taxonomy) are
/// logged and skipped.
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
    /// Returns the count of fields actually created on target.
    /// </summary>
    public async Task<int> EnsureFieldsAsync(
        Guid jobId,
        IList sourceList,
        IList targetList,
        CancellationToken cancellationToken)
    {
        var existing = targetList.Fields.AsEnumerable()
            .Select(f => f.InternalName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int created = 0;
        foreach (var f in sourceList.Fields.AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (f.Hidden || f.ReadOnlyField || SystemFields.Skip.Contains(f.InternalName))
            {
                continue;
            }
            if (existing.Contains(f.InternalName))
            {
                continue;
            }

            try
            {
                if (await TryCreateFieldAsync(jobId, targetList, f, cancellationToken).ConfigureAwait(false))
                {
                    created++;
                    _logger.LogInformation("Pre-created target field {Name} ({Type})", f.InternalName, f.FieldTypeKind);
                }
                else
                {
                    _logger.LogInformation("Skipping target field {Name} ({Type}) — not yet supported by provisioner", f.InternalName, f.FieldTypeKind);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to pre-create target field {Name} ({Type})", f.InternalName, f.FieldTypeKind);
            }
        }
        return created;
    }

    private async Task<bool> TryCreateFieldAsync(Guid jobId, IList targetList, IField source, CancellationToken cancellationToken)
    {
        var name = source.InternalName;
        var title = string.IsNullOrEmpty(source.Title) ? name : source.Title;
        var multi = source.AllowMultipleValues;

        switch (source.FieldTypeKind)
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
                    Choices = source.Choices?.ToArray() ?? [],
                }).ConfigureAwait(false);
                return true;

            case FieldType.MultiChoice:
                await targetList.Fields.AddChoiceMultiAsync(title, new FieldChoiceMultiOptions
                {
                    InternalName = name,
                    Choices = source.Choices?.ToArray() ?? [],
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

            case FieldType.Lookup:
                if (string.IsNullOrEmpty(source.LookupList) || !Guid.TryParse(source.LookupList.Trim('{', '}'), out var srcLookupListId))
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
                    LookupFieldName = source.LookupField ?? "Title",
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

            default:
                return false;
        }
    }
}
