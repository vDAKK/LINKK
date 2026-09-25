using LINKK.Application.Jobs.Engine;
using LINKK.Domain;
using LINKK.Workers.MigrationApi.ListCopy;
using Microsoft.Extensions.Logging;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// Plan construction for the migration engine.
///
/// Kept in its own partial so the wizard ViewModel stays readable: this half is
/// purely "wizard state → ordered list of resumable steps", with no UI concerns.
/// </summary>
public partial class MigrationViewModel
{
    /// <summary>
    /// Turns the wizard's state into the ordered plan the engine executes.
    ///
    /// Two rules govern every step built here:
    ///
    ///  1. <c>Key</c> is derived from the SOURCE — empty for singleton phases,
    ///     the source list GUID for per-list steps — and never from a counter or
    ///     a timestamp. A plan rebuilt after an app restart has to produce the
    ///     exact same keys, otherwise the engine cannot re-attach to the
    ///     persisted rows and resume silently degrades into a full re-run.
    ///
    ///  2. Site-level phases keep <c>ContinueOnError = true</c>, preserving the
    ///     behaviour this ViewModel had when each phase was wrapped in its own
    ///     try/catch: a missing site column must never abort a 9 000-item run.
    ///     The difference is that the failure is now RECORDED, so resuming
    ///     retries it instead of losing it in the log.
    /// </summary>
    private List<PlannedStep> BuildPlan(
        Job job,
        IReadOnlyList<SelectableListItemViewModel> selected,
        IReadOnlyList<Guid> orderedListIds,
        ListCopyOptions options,
        List<NamedListCopyResult> listResults)
    {
        var plan = new List<PlannedStep>();

        var selectedListIds = selected
            .Where(s => s.Item.ListId is not null)
            .Select(s => s.Item.ListId!.Value)
            .ToList();

        var byListId = selected
            .Where(s => s.Item.ListId is not null)
            .GroupBy(s => s.Item.ListId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        // Target list ids are resolved once and shared by every permission and
        // form step. Enumerating the target site per step would multiply a slow
        // call by the number of lists; the first call happens after all list
        // steps have run, so the freshly created lists are in it.
        IReadOnlyDictionary<string, Guid>? targetListsByTitle = null;
        async Task<IReadOnlyDictionary<string, Guid>?> TargetListsAsync(Action<string> log, CancellationToken ct)
        {
            if (targetListsByTitle is not null)
            {
                return targetListsByTitle;
            }
            try
            {
                var items = await _discovery.EnumerateListsAsync(job.Target, ct).ConfigureAwait(false);
                targetListsByTitle = items
                    .Where(t => t.ListId is not null)
                    .GroupBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().ListId!.Value, StringComparer.OrdinalIgnoreCase);
                return targetListsByTitle;
            }
            catch (Exception ex)
            {
                // PnP.Core 1.13 can throw on enum deserialization ("FORMS"
                // template). Discovery has a fallback; if even that fails we
                // degrade the dependent steps rather than failing the run.
                _logger.LogWarning(ex, "Could not enumerate target lists.");
                log($"⚠ Énumération des listes cible impossible ({ex.Message}).");
                return null;
            }
        }

        // ── Site-level information architecture ──────────────────────────────
        // Site columns first: lists that reuse them (via SchemaXml replay) bind
        // to the matching target site column instead of creating a list-local
        // copy. When the toggle is off we still replicate the columns the
        // SELECTED lists depend on, or list-field creation fails downstream.
        plan.Add(new PlannedStep
        {
            Kind = MigrationStepKind.SiteColumns,
            Title = CopySiteColumns ? "Colonnes du site" : "Colonnes du site (auto-incluses)",
            ExecuteAsync = async ctx =>
            {
                var r = CopySiteColumns
                    ? await _siteSchema.CopySiteColumnsAsync(_source!, _target!, ctx.CancellationToken).ConfigureAwait(false)
                    : await _siteSchema.CopyReferencedSiteColumnsAsync(_source!, _target!, selectedListIds, ctx.CancellationToken).ConfigureAwait(false);

                foreach (var err in r.Errors.Take(3))
                {
                    ctx.Log($"  ! {err}");
                }
                return StepOutcome.Ok(
                    $"{r.FieldsCreated} créée(s), {r.FieldsAlreadyPresent} déjà présente(s), {r.FieldsSkippedOob} OOB ignorée(s), {r.FieldsFailed} échec(s)",
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        created = r.FieldsCreated,
                        present = r.FieldsAlreadyPresent,
                        failed = r.FieldsFailed,
                    }));
            },
        });

        // Content types must come AFTER site columns so field links resolve.
        plan.Add(new PlannedStep
        {
            Kind = MigrationStepKind.SiteContentTypes,
            Title = CopySiteContentTypes ? "Content types du site" : "Content types du site (auto-inclus)",
            ExecuteAsync = async ctx =>
            {
                var r = CopySiteContentTypes
                    ? await _siteSchema.CopySiteContentTypesAsync(_source!, _target!, ctx.CancellationToken).ConfigureAwait(false)
                    : await _siteSchema.CopyReferencedSiteContentTypesAsync(_source!, _target!, selectedListIds, ctx.CancellationToken).ConfigureAwait(false);

                foreach (var err in r.Errors.Take(3))
                {
                    ctx.Log($"  ! {err}");
                }
                return StepOutcome.Ok(
                    $"{r.ContentTypesCreated} créé(s), {r.ContentTypesAlreadyPresent} déjà présent(s), {r.ContentTypesSkippedOob} OOB ignoré(s), {r.ContentTypesFailed} échec(s) — {r.FieldLinksApplied} lien(s) de champs",
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        created = r.ContentTypesCreated,
                        present = r.ContentTypesAlreadyPresent,
                        failed = r.ContentTypesFailed,
                        fieldLinks = r.FieldLinksApplied,
                    }));
            },
        });

        // Navigation stays disabled: PnP.Core 1.13's Web.Navigation LoadAsync
        // emits an unresolved {Id} token that poisons the shared context. The
        // toggle is kept so re-enabling is a one-line change once fixed.
        if (CopySiteNavigation)
        {
            plan.Add(new PlannedStep
            {
                Kind = MigrationStepKind.SiteNavigation,
                Title = "Navigation du site",
                ExecuteAsync = _ => Task.FromResult(StepOutcome.Skip(
                    "désactivée dans cette version (limitation PnP.Core 1.13)")),
            });
        }

        if (CopySiteGroups)
        {
            plan.Add(new PlannedStep
            {
                Kind = MigrationStepKind.SiteGroups,
                Title = "Groupes du site",
                ExecuteAsync = async ctx =>
                {
                    var r = await _siteSchema.CopySiteGroupsAsync(_source!, _target!, ctx.CancellationToken).ConfigureAwait(false);
                    foreach (var err in r.Errors.Take(3))
                    {
                        ctx.Log($"  ! {err}");
                    }
                    return StepOutcome.Ok(
                        $"{r.GroupsCreated} créé(s), {r.GroupsAlreadyPresent} déjà présent(s), {r.GroupsSkippedOob} OOB ignoré(s), {r.GroupsFailed} échec(s)");
                },
            });
        }

        if (CopyModernPages)
        {
            plan.Add(new PlannedStep
            {
                Kind = MigrationStepKind.ModernPages,
                Title = "Pages modernes",
                ExecuteAsync = async ctx =>
                {
                    var r = await _sitePages.CopyModernPagesAsync(_source!, _target!, ctx.CancellationToken).ConfigureAwait(false);
                    if (r.WebPartsSkipped > 0)
                    {
                        ctx.Log("  ↳ Web parts skippés : composant non disponible sur le tenant cible (typique : SPFx custom non déployé). Un placeholder textuel est posé à leur emplacement.");
                    }
                    foreach (var err in r.Errors.Take(3))
                    {
                        ctx.Log($"  ! {err}");
                    }
                    return StepOutcome.Ok(
                        $"{r.PagesCreated} créée(s), {r.PagesAlreadyPresent} déjà présente(s), {r.PagesFailed} échec(s) — {r.TextBlocksCopied} bloc(s) texte, {r.WebPartsCopied} web part(s), {r.WebPartsSkipped} skippé(s)");
                },
            });
        }

        if (CopySubSites)
        {
            plan.Add(new PlannedStep
            {
                Kind = MigrationStepKind.SubSites,
                Title = "Sous-sites",
                ExecuteAsync = async ctx =>
                {
                    var r = await _siteSchema.CopySubSitesAsync(_source!, _target!, ctx.CancellationToken).ConfigureAwait(false);
                    if (r.ContentToMigrateSeparately.Count > 0)
                    {
                        ctx.Log("  ↳ Pour migrer le contenu de chaque sous-site, lance une migration séparée avec la source pointant sur :");
                        foreach (var url in r.ContentToMigrateSeparately.Take(10))
                        {
                            ctx.Log($"      • {url}");
                        }
                        if (r.ContentToMigrateSeparately.Count > 10)
                        {
                            ctx.Log($"      … {r.ContentToMigrateSeparately.Count - 10} autre(s) — tous listés dans le rapport CSV.");
                        }
                    }
                    foreach (var err in r.Errors.Take(3))
                    {
                        ctx.Log($"  ! {err}");
                    }
                    return StepOutcome.Ok(
                        $"{r.SubSitesCreated} créé(s), {r.SubSitesAlreadyPresent} déjà présent(s), {r.SubSitesFailed} échec(s)");
                },
            });
        }

        if (CopySiteBranding)
        {
            plan.Add(new PlannedStep
            {
                Kind = MigrationStepKind.SiteBranding,
                Title = "Branding du site",
                ExecuteAsync = async ctx =>
                {
                    var r = await _siteSchema.CopySiteBrandingAsync(_source!, _target!, ctx.CancellationToken).ConfigureAwait(false);
                    if (r.SkippedProperties.Count > 0)
                    {
                        ctx.Log($"  ↳ skippées (non chargées côté source) : {string.Join(", ", r.SkippedProperties)}");
                    }
                    return StepOutcome.Ok(
                        r.AppliedProperties.Count > 0
                            ? $"{r.AppliedProperties.Count} propriété(s) appliquée(s) ({string.Join(", ", r.AppliedProperties)})"
                            : "aucune propriété appliquée");
                },
            });
        }

        // ── One step per list, in dependency order ───────────────────────────
        // This is where resume earns its keep: a run that dies on list 7 of 30
        // replays 6 completed steps as no-ops and restarts at list 7.
        foreach (var listId in orderedListIds)
        {
            if (!byListId.TryGetValue(listId, out var row))
            {
                continue;
            }

            var perListOptions = MultiListCopyService.ApplyOverride(options, BuildOverride(row));
            var displayName = row.EffectiveTargetTitleOverride is { } renamedTo
                ? $"{row.Title} → {renamedTo}"
                : row.Title;

            plan.Add(new PlannedStep
            {
                Kind = MigrationStepKind.ListCopy,
                Key = listId.ToString("D"),
                Title = $"Liste « {displayName} »",
                PayloadJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    sourceListId = listId,
                    title = row.Title,
                    mode = perListOptions.Mode.ToString(),
                }),
                ExecuteAsync = async ctx =>
                {
                    // On a retry, items already copied under this job are
                    // skipped by identity, so a list that died at item 4 312 of
                    // 9 000 does not re-copy the first 4 311 — nor pay a
                    // throttling slot for them.
                    var effective = perListOptions with { SkipItemsAlreadyCopied = ctx.Attempt > 1 };
                    if (ctx.Attempt > 1)
                    {
                        ctx.Log($"  ↻ Reprise de « {row.Title} » (tentative {ctx.Attempt}) — les items déjà migrés sont ignorés.");
                    }

                    var itemProgress = new Progress<ListCopyProgress>(pr =>
                    {
                        CurrentItem = pr.CurrentItem ?? "";
                    });

                    var r = await _listCopy
                        .CopyListAsync(job, listId, effective, itemProgress, ctx.CancellationToken)
                        .ConfigureAwait(false);

                    listResults.Add(new NamedListCopyResult(listId, row.Title, r));
                    LastTargetUrl = r.TargetListUrl ?? LastTargetUrl;

                    // Per-step detail is opt-in: the grid already carries the
                    // headline numbers, so these lines are diagnostics rather
                    // than narrative. "Journalisation détaillée" in Paramètres
                    // turns them on.
                    if (_settings.VerboseLogging)
                    {
                        if (r.FieldsCreated > 0 || r.FieldsFailed > 0 || r.FieldsSkipped > 0)
                        {
                            ctx.Log($"      schéma : {r.FieldsCreated} colonne(s) créée(s), {r.FieldsSkipped} skippée(s), {r.FieldsFailed} échec(s)");
                        }
                        if (r.ViewsCopied > 0 || r.ColumnFormattersCopied > 0)
                        {
                            ctx.Log($"      extras : {r.ViewsCopied} vue(s), {r.ColumnFormattersCopied} formatter(s)");
                        }
                    }
                    if (!string.IsNullOrEmpty(r.PowerAppsNote))
                    {
                        ctx.Log($"      ⚠ Power Apps : {r.PowerAppsNote}");
                    }
                    foreach (var err in r.Errors.Take(3))
                    {
                        ctx.Log($"      ! {err}");
                    }

                    var counts = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        copied = r.ItemsCopied,
                        skipped = r.ItemsSkipped,
                        failed = r.ItemsFailed,
                        fieldsCreated = r.FieldsCreated,
                        fieldsFailed = r.FieldsFailed,
                    });
                    var summary = $"copiés={r.ItemsCopied} skippés={r.ItemsSkipped} échecs={r.ItemsFailed} durée={r.Duration:g}";

                    // A list that copied nothing AND reported errors is a step
                    // failure, so resume retries it. Partial item failures are
                    // not: re-running the whole list would not fix them, and
                    // the per-item errors are already in the report.
                    return r.ItemsCopied == 0 && r.Errors.Count > 0
                        ? StepOutcome.Fail(string.Join(" | ", r.Errors.Take(3)), summary)
                        : StepOutcome.Ok(summary, counts);
                },
            });
        }

        // ── Permissions ──────────────────────────────────────────────────────
        if (CopySitePermissions)
        {
            plan.Add(new PlannedStep
            {
                Kind = MigrationStepKind.SitePermissions,
                Title = "Permissions du site",
                ExecuteAsync = async ctx =>
                {
                    var r = await _permissions.CopySitePermissionsAsync(job, ctx.CancellationToken).ConfigureAwait(false);
                    return StepOutcome.Ok(
                        $"copiées={r.RoleAssignmentsCopied}, non résolues={r.PrincipalsUnresolved}, skippées={r.RoleAssignmentsSkipped}, rôles créés={r.RoleDefinitionsCreated}");
                },
            });
        }

        if (CopyListPermissions || CopyItemPermissions)
        {
            foreach (var listId in orderedListIds)
            {
                if (!byListId.TryGetValue(listId, out var row))
                {
                    continue;
                }

                if (CopyListPermissions)
                {
                    plan.Add(new PlannedStep
                    {
                        Kind = MigrationStepKind.ListPermissions,
                        Key = listId.ToString("D"),
                        Title = $"Permissions de « {row.Title} »",
                        ExecuteAsync = async ctx =>
                        {
                            var targets = await TargetListsAsync(ctx.Log, ctx.CancellationToken).ConfigureAwait(false);
                            if (targets is null || !targets.TryGetValue(row.Title, out var targetId))
                            {
                                return StepOutcome.Skip($"liste cible « {row.Title} » introuvable");
                            }

                            // Deliberately NOT gated on row.HasUniqueRoleAssignments:
                            // PnP.Core 1.13 sometimes fails to hydrate that flag during
                            // discovery, so the gate would silently skip lists that do
                            // have unique permissions. The service re-checks server-side.
                            var r = await _permissions
                                .CopyListPermissionsAsync(job, listId, targetId, ctx.CancellationToken)
                                .ConfigureAwait(false);
                            return StepOutcome.Ok(
                                $"copiées={r.RoleAssignmentsCopied}, non résolues={r.PrincipalsUnresolved}, rôles créés={r.RoleDefinitionsCreated}");
                        },
                    });
                }

                if (CopyItemPermissions)
                {
                    plan.Add(new PlannedStep
                    {
                        Kind = MigrationStepKind.ItemPermissions,
                        Key = listId.ToString("D"),
                        Title = $"Permissions par item de « {row.Title} »",
                        ExecuteAsync = async ctx =>
                        {
                            var targets = await TargetListsAsync(ctx.Log, ctx.CancellationToken).ConfigureAwait(false);
                            if (targets is null || !targets.TryGetValue(row.Title, out var targetId))
                            {
                                return StepOutcome.Skip($"liste cible « {row.Title} » introuvable");
                            }

                            var r = await _permissions
                                .CopyItemLevelPermissionsAsync(job, listId, targetId, null, ctx.CancellationToken)
                                .ConfigureAwait(false);
                            return StepOutcome.Ok(
                                $"copiées={r.RoleAssignmentsCopied}, skippées={r.RoleAssignmentsSkipped}, non résolues={r.PrincipalsUnresolved}, erreurs={r.Errors.Count}");
                        },
                    });
                }
            }
        }

        // ── Power Apps customized forms, last ────────────────────────────────
        // Runs after every list exists on the target, since the form rebind
        // needs the target list GUID.
        if (selected.Any(s => s.HasCustomForm && s.FormAction != CustomFormAction.None))
        {
            plan.Add(new PlannedStep
            {
                Kind = MigrationStepKind.CustomForm,
                Title = "Formulaires Power Apps",
                ExecuteAsync = async ctx =>
                {
                    await ApplyCustomFormActionsAsync(job, selected, ctx.CancellationToken).ConfigureAwait(false);
                    return StepOutcome.Ok("traités");
                },
            });
        }

        return plan;
    }

    /// <summary>
    /// Builds the per-list override for a wizard row, or null when the row
    /// matches the bulk options exactly. Extracted from the old multi-list
    /// path unchanged — the engine needs the same resolution per step.
    /// </summary>
    private PerListOverride? BuildOverride(SelectableListItemViewModel s)
    {
        var renamed = s.EffectiveTargetTitleOverride;

        // Per-list copy-items only matters as an override when it differs from
        // the bulk default. Exception: auto-included Lookup-target lists ALWAYS
        // force items = true, because the user-selected list's Lookup values
        // would resolve to nothing if the dep list were schema-only.
        bool? perListCopyItems = s.IsAutoIncluded ? true : (s.CopyItems ? null : false);

        // Same reasoning for MaxItems: the global cap is a "test" knob, but on a
        // Lookup-target list it silently breaks every dependent Lookup value
        // pointing past the cap.
        int? perListMaxItems = s.IsAutoIncluded ? int.MaxValue : null;

        ListCopyMode? perListMode = s.IsItemsOnly ? ListCopyMode.ItemsOnly : null;
        Guid? perListTargetId = s.IsItemsOnly ? s.SelectedTargetList?.Id : null;
        string? perListFilter = s.IsItemsOnly
            ? (string.IsNullOrWhiteSpace(s.ItemFilter) ? null : s.ItemFilter)
            : null;
        IReadOnlyList<int>? perListItemIds = s.IsItemsOnly ? s.SelectedItemIds : null;

        CustomFormAction? perListFormAction = s.HasCustomForm && s.FormAction != CustomFormAction.None
            ? s.FormAction
            : null;
        string? perListSrcFormAppId = perListFormAction is not null ? s.CustomForm?.AppId : null;
        string? perListSrcFormEnvId = perListFormAction is not null ? s.CustomForm?.EnvironmentId : null;
        string? perListTgtFormEnvId = perListFormAction == CustomFormAction.Migrate
            ? SelectedTargetFormEnvironment?.Id
            : null;

        var hasOverride = renamed is not null || perListCopyItems is not null || perListMaxItems is not null
            || perListMode is not null || perListTargetId is not null
            || perListFilter is not null || perListItemIds is not null
            || perListFormAction is not null;

        return hasOverride
            ? new PerListOverride
            {
                TargetTitle = renamed,
                CopyItems = perListCopyItems,
                MaxItems = perListMaxItems,
                Mode = perListMode,
                TargetListId = perListTargetId,
                ItemFilterCaml = perListFilter,
                ItemIds = perListItemIds,
                FormAction = perListFormAction,
                SourceFormAppId = perListSrcFormAppId,
                SourceFormEnvironmentId = perListSrcFormEnvId,
                TargetFormEnvironmentId = perListTgtFormEnvId,
            }
            : null;
    }

    /// <summary>
    /// Maps the engine's report onto the wizard's outcome banner.
    ///
    /// Note the run outcome is computed from the REPORT, not from
    /// <paramref name="listResults"/>: on a resume the already-completed list
    /// steps contribute no result object, so counting those alone would report
    /// a resumed run as having migrated nothing.
    /// </summary>
    private void ApplyRunReport(
        MigrationRunReport report,
        IReadOnlyList<NamedListCopyResult> listResults,
        int totalListsRequested)
    {
        var listsWithInnerErrors = listResults.Count(r =>
            r.Result.ItemsFailed > 0 || r.Result.Errors.Count > 0 || r.Result.FieldsFailed > 0);

        switch (report.Outcome)
        {
            case RunOutcome.Paused:
                Outcome = MigrationOutcome.Cancelled;
                Phase = "Paused";
                ResultText = $"Migration en pause — {report.StepsExecuted + report.StepsResumed} étape(s) terminée(s). " +
                             "Clique sur « Reprendre » pour continuer là où elle s'est arrêtée.";
                break;

            case RunOutcome.Cancelled:
                Outcome = MigrationOutcome.Cancelled;
                Phase = "Cancelled";
                ResultText = $"Migration annulée — {report.StepsExecuted + report.StepsResumed} étape(s) terminée(s), reprise possible.";
                break;

            case RunOutcome.Failed:
                Outcome = MigrationOutcome.Failure;
                Phase = "Failed";
                ResultText = $"Migration interrompue : {report.FailureReason}";
                break;

            default:
                if (report.StepsFailed == 0 && listsWithInnerErrors == 0)
                {
                    Outcome = MigrationOutcome.Success;
                    ResultText = totalListsRequested > 0
                        ? $"{totalListsRequested} liste(s) migrée(s) avec succès — durée {report.Duration:g}."
                        : $"Migration terminée — durée {report.Duration:g}.";
                }
                else if (report.StepsExecuted + report.StepsResumed == 0)
                {
                    Outcome = MigrationOutcome.Failure;
                    ResultText = $"Aucune étape n'a abouti ({report.StepsFailed} échec(s) — voir le journal).";
                }
                else
                {
                    Outcome = MigrationOutcome.PartialFailure;
                    ResultText = $"{report.StepsExecuted} étape(s) exécutée(s), {report.StepsResumed} reprise(s), " +
                                 $"{report.StepsFailed} en échec, {listsWithInnerErrors} liste(s) avec erreurs partielles — durée {report.Duration:g}.";
                }
                Phase = "Done";
                break;
        }

        foreach (var err in report.Errors.Take(10))
        {
            AppendLog($"  X {err}");
        }
    }
}
