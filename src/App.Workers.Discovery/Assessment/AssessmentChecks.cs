namespace LINKK.Workers.Discovery.Assessment;

/// <summary>
/// Pure decision helpers for the migrability scanner. Each returns a finding or
/// null from plain inputs, so the scan rules are unit-testable without a live
/// PnP context. The scan loop in <see cref="AssessmentService"/> extracts the
/// raw values and calls these.
/// </summary>
/// <remarks>
/// Note on GeolocationField: PnP.Core 1.15.0's <c>FieldType</c> enum does not
/// include a <c>Geolocation</c> member (SharePoint type ID 31 is absent from the
/// enum). Detection uses <c>IField.TypeAsString == "Geolocation"</c> in the live
/// scan loop; this helper receives the <c>typeAsString</c> value directly so it
/// remains free of any PnP dependency and is fully unit-testable.
/// </remarks>
public static class AssessmentChecks
{
    /// <summary>
    /// Returns a finding if the field's <c>TypeAsString</c> indicates a
    /// Geolocation column (not supported by LINKK's migration path).
    /// </summary>
    /// <param name="listTitle">Display title of the owning list.</param>
    /// <param name="fieldTitle">Display name of the field.</param>
    /// <param name="internalName">Internal column name.</param>
    /// <param name="typeAsString">
    /// The value of <c>IField.TypeAsString</c> as loaded from PnP.Core.
    /// Pass <c>"Geolocation"</c> to trigger the finding.
    /// </param>
    public static AssessmentFinding? GeolocationField(
        string listTitle, string fieldTitle, string internalName, string typeAsString)
    {
        if (!string.Equals(typeAsString, "Geolocation", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return new AssessmentFinding
        {
            Severity = AssessmentSeverity.Warning,
            Category = AssessmentCategory.Compatibility,
            ListTitle = listTitle,
            Title = "Champ Géolocalisation non migré",
            Detail = $"Le champ « {fieldTitle} » ({internalName}) est de type Géolocalisation, non pris en charge par la migration.",
            Hint = "Exporte les coordonnées séparément ou recrée le champ côté cible après migration.",
        };
    }

    /// <summary>
    /// Returns a finding when items with broken permission inheritance are found
    /// in the scanned sample.
    /// </summary>
    /// <param name="listTitle">Display title of the owning list.</param>
    /// <param name="uniqueItemCount">
    /// Number of items with <c>HasUniqueRoleAssignments == true</c> found in
    /// the sample. Zero → returns null.
    /// </param>
    /// <param name="itemCount">Total item count of the list (for the sampling note).</param>
    /// <param name="scanCap">
    /// The maximum number of items that were sampled (e.g. 5000). When
    /// <paramref name="itemCount"/> exceeds this the finding notes that the
    /// detection is partial.
    /// </param>
    public static AssessmentFinding? UniquePermissions(
        string listTitle, int uniqueItemCount, int itemCount, int scanCap)
    {
        if (uniqueItemCount <= 0)
        {
            return null;
        }
        var sampled = itemCount > scanCap;
        var detail = sampled
            ? $"{uniqueItemCount} item(s) à permissions uniques détectés dans l'échantillon ({scanCap} premiers items sur {itemCount})."
            : $"{uniqueItemCount} item(s) à permissions uniques.";
        return new AssessmentFinding
        {
            Severity = AssessmentSeverity.Warning,
            Category = AssessmentCategory.Permissions,
            ListTitle = listTitle,
            Title = "Permissions uniques au niveau item",
            Detail = detail,
            Hint = "Les permissions au niveau item ne sont pas copiées par défaut ; vérifie si elles doivent être recréées côté cible.",
        };
    }

    /// <summary>
    /// Returns a finding when a list appears to use a customized form
    /// (Power Apps or JSON formatting).
    /// </summary>
    /// <param name="listTitle">Display title of the owning list.</param>
    /// <param name="formCustomized">
    /// <c>true</c> when the list has a non-default form customization signal.
    /// See <see cref="AssessmentService"/> for the detection heuristic used
    /// in the live scan.
    /// </param>
    public static AssessmentFinding? CustomForm(string listTitle, bool formCustomized)
    {
        if (!formCustomized)
        {
            return null;
        }
        return new AssessmentFinding
        {
            Severity = AssessmentSeverity.Info,
            Category = AssessmentCategory.Compatibility,
            ListTitle = listTitle,
            Title = "Formulaire personnalisé détecté",
            Detail = "Cette liste semble utiliser un formulaire personnalisé (Power Apps ou mise en forme JSON). Détection heuristique.",
            Hint = "Les formulaires personnalisés ne sont pas migrés ; recrée-les côté cible si nécessaire.",
        };
    }
}
