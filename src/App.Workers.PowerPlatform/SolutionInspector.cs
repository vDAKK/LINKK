using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// One SharePoint reference detected inside a solution zip. Detection
/// strategy is conservative — connection references + plain-text URLs in
/// flow definitions. Canvas-app data sources (<c>.msapp</c> nested zip)
/// are out of POC scope: the format is undocumented and changes without
/// notice across Power Apps releases.
/// </summary>
public sealed record SharePointReference(
    SharePointReferenceKind Kind,
    string? Name,
    string? SiteUrl,
    string? SourceFile);

public enum SharePointReferenceKind
{
    /// <summary>A connection reference (connectionreference XML element) bound to shared_sharepointonline.</summary>
    ConnectionReference,
    /// <summary>A SharePoint site URL found in a flow definition JSON.</summary>
    FlowUrl,
    /// <summary>Catch-all for URLs found inside other XML/JSON files (custom workflows, plugin steps).</summary>
    Other,
}

/// <summary>
/// One connection reference declared by the solution. The user maps each
/// of these to an existing target-env connection of the same connector
/// type at import time — this is the supported Dataverse rebinding path
/// (not URL rewriting).
/// </summary>
public sealed record SolutionConnectionReference(
    string LogicalName,
    string? DisplayName,
    string ConnectorId);

/// <summary>
/// One environment variable definition declared by the solution. Power
/// Platform stores three pieces of metadata that drive the rebinding UI:
///   - <see cref="ApiId"/> identifies the connector (SharePoint, Dataverse, …)
///   - <see cref="ParameterKey"/> identifies the sub-type (site, table, library, field, drive)
///   - <see cref="ParentSchemaName"/> is an explicit dependency on another
///     env var in the same solution (a List names its Site as parent,
///     a Field names its List, etc.)
/// For DataSource-typed variables, the solution zip does NOT carry a
/// default value — the value is environment-specific by design, set by
/// the admin (or by us via ComponentParameters at import). Plain types
/// (Text/Number/Boolean) may have a default; for DataSource it's always null.
/// </summary>
public sealed record SolutionEnvironmentVariable(
    string SchemaName,
    string? DisplayName,
    string Type,
    string? DefaultValue)
{
    /// <summary>Lowercased apiid value, e.g. "/providers/microsoft.powerapps/apis/shared_sharepointonline".</summary>
    public string? ApiId { get; init; }
    /// <summary>parameterkey value — "site", "table", "library", "field", "drive", …</summary>
    public string? ParameterKey { get; init; }
    /// <summary>schemaname referenced by parentdefinitionid — the dependency edge.</summary>
    public string? ParentSchemaName { get; init; }
    /// <summary>Short connector name extracted from <see cref="ApiId"/>, e.g.
    /// "shared_sharepointonline". Used to group vars by connector in the UI.</summary>
    public string? ConnectorName { get; init; }
}

/// <summary>
/// Aggregated read of a solution's parameterisable surface — everything
/// the user typically rebinds at import time. Distinct from the older
/// <see cref="SharePointReference"/> list which only covered raw URL
/// occurrences; this is the "correct" view for a real migration UX.
/// </summary>
public sealed record SolutionInventory(
    IReadOnlyList<SolutionConnectionReference> ConnectionReferences,
    IReadOnlyList<SolutionEnvironmentVariable> EnvironmentVariables,
    IReadOnlyList<SharePointReference> SharePointReferences);

/// <summary>
/// Stateless inspector — takes a solution.zip and surfaces every detectable
/// SharePoint linkage. Two passes:
///   1. Scan <c>customizations.xml</c> for <c>&lt;connectionreference&gt;</c>
///      nodes whose connector id contains <c>sharepointonline</c>.
///   2. Walk <c>Workflows/*.json</c> entries and regex-match any
///      <c>https://*.sharepoint.com/sites/...</c> URL.
/// Each finding is deduped by (Kind, Name, SiteUrl) before return.
/// </summary>
public static class SolutionInspector
{
    private static readonly Regex SharePointUrlRegex = new(
        @"https://[a-z0-9\-]+\.sharepoint\.com(?:/sites/[A-Za-z0-9_\-%]+)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Full read of the solution's parameterisable surface. Returns connection
    /// references, environment variables, and (for backward-compat /
    /// diagnostic) raw SharePoint URL occurrences. The first two are the
    /// proper rebinding axes; raw URLs in workflow JSON are usually a
    /// symptom of bad solution hygiene and shouldn't be touched directly.
    /// </summary>
    public static SolutionInventory Inspect(byte[] solutionZip, ILogger? logger = null)
    {
        var spRefs = new List<SharePointReference>();
        var connRefs = new List<SolutionConnectionReference>();
        var envVars = new List<SolutionEnvironmentVariable>();

        using var ms = new MemoryStream(solutionZip);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

        // Diagnostic: list every zip entry once at the entry of the scan.
        // Env variables and connection references sometimes live in their
        // own sub-folder (separate XML files emitted by solution packager
        // newer versions) rather than embedded in customizations.xml. The
        // full listing helps us spot that without asking the user to crack
        // the zip manually.
        logger?.LogInformation("Solution zip contents ({Count} entries):\n{Entries}",
            archive.Entries.Count,
            string.Join("\n", archive.Entries.Select(e => $"  {e.FullName} ({e.Length} bytes)")));

        foreach (var entry in archive.Entries)
        {
            try
            {
                // Any XML file in the zip CAN contain env variable definitions
                // or connection references. customizations.xml is the
                // historical home but newer solution packager versions split
                // them out into per-entity files (e.g.
                // <name>/connectionreferences.xml or environmentvariables/<name>.xml).
                // Scan every XML once — overhead is negligible because
                // we only parse, no schema validation.
                if (entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                    && !entry.FullName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
                {
                    ScanCustomizationsXml(entry, spRefs, connRefs, envVars, logger);
                }
                else if (entry.FullName.StartsWith("Workflows/", StringComparison.OrdinalIgnoreCase)
                         && entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    ScanFlowJson(entry, spRefs, logger);
                }
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Inspector failed on entry {Entry}", entry.FullName);
            }
        }

        // De-dupe SP refs by (Kind, Name, SiteUrl); conn refs by LogicalName;
        // env vars by SchemaName. Same connector mentioned twice = 1 row.
        var dedupedSpRefs = spRefs
            .GroupBy(r => (r.Kind, r.Name, r.SiteUrl), StringTupleComparer.Instance)
            .Select(g => g.First())
            .ToList();
        var dedupedConnRefs = connRefs
            .GroupBy(c => c.LogicalName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        var dedupedEnvVars = envVars
            .GroupBy(v => v.SchemaName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        return new SolutionInventory(dedupedConnRefs, dedupedEnvVars, dedupedSpRefs);
    }

    /// <summary>
    /// Legacy SP-only entry point. Kept for backward compat — calls into
    /// <see cref="Inspect"/> and discards the rest.
    /// </summary>
    public static IReadOnlyList<SharePointReference> FindSharePointReferences(byte[] solutionZip, ILogger? logger = null) =>
        Inspect(solutionZip, logger).SharePointReferences;

    private static void ScanCustomizationsXml(
        ZipArchiveEntry entry,
        List<SharePointReference> spRefs,
        List<SolutionConnectionReference> connRefs,
        List<SolutionEnvironmentVariable> envVars,
        ILogger? logger)
    {
        using var stream = entry.Open();
        XDocument doc;
        try { doc = XDocument.Load(stream); }
        catch (Exception ex) { logger?.LogDebug(ex, "Could not parse XML entry {Entry}", entry.FullName); return; }

        // Per-entry counters so we can see exactly which file contributes
        // which artifact — useful when env vars live in a sub-file and we
        // need to verify the new "scan every XML" pass picked them up.
        var initialConn = connRefs.Count;
        var initialEvd = envVars.Count;

        // ===== Connection references (any connector, not just SP) =====
        // Dataverse emits logicalname + displayname as ATTRIBUTES on the
        // <connectionreference> element in modern solution packager
        // output, but older versions use child elements with the same
        // names. Accept both transparently so we don't regress on either.
        foreach (var cr in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, "connectionreference", StringComparison.OrdinalIgnoreCase)))
        {
            var logicalName = AttrOrChild(cr, "connectionreferencelogicalname") ?? "";
            if (string.IsNullOrEmpty(logicalName)) continue;
            var displayName = AttrOrChild(cr, "connectionreferencedisplayname");
            var connectorId = AttrOrChild(cr, "connectorid") ?? "";
            connRefs.Add(new SolutionConnectionReference(logicalName, displayName, connectorId));

            // Also surface SP refs in the legacy list for any UI that still
            // wants the SP-only view.
            if (connectorId.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase))
            {
                spRefs.Add(new SharePointReference(SharePointReferenceKind.ConnectionReference, logicalName, null, "customizations.xml"));
            }
        }

        // ===== Environment Variable Definitions =====
        // Schema: <environmentvariabledefinition>
        //           <schemaname>foo_bar</schemaname>
        //           <displayname default="Bar">…</displayname>
        //           <type>100000000</type>     (enum: 100000000=Text, 1=Number,
        //                                       2=Bool, 3=JSON, 4=Secret,
        //                                       100000001=DataSource)
        //           <environmentvariablevalues>
        //             <environmentvariablevalue><value>…</value></environmentvariablevalue>
        //           </environmentvariablevalues>
        //         </environmentvariabledefinition>
        foreach (var evd in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, "environmentvariabledefinition", StringComparison.OrdinalIgnoreCase)))
        {
            // Same attribute-vs-child duality as connectionreference: modern
            // emissions put schemaname/type as attributes; older versions use
            // child elements. AttrOrChild handles both.
            var schema = AttrOrChild(evd, "schemaname") ?? "";
            if (string.IsNullOrEmpty(schema)) continue;

            // One-shot diagnostic: log the raw XML for the first env var
            // definition we encounter. Solution packager has changed the
            // schema several times (defaultvalue vs values vs json-wrapped),
            // and the only reliable way to verify the right path is to look
            // at the actual XML the user's tenant emits.
            if (envVars.Count == 0)
            {
                var sample = evd.ToString(SaveOptions.None);
                logger?.LogInformation("First env var XML sample ({Entry}):\n{Xml}",
                    entry.FullName,
                    sample.Length > 2000 ? sample[..2000] + "…(truncated)" : sample);
            }
            var display = AttrOrChild(evd, "displayname") ?? ChildAttr(evd, "displayname", "default");
            var typeCode = AttrOrChild(evd, "type") ?? "";
            var typeLabel = MapEnvVarType(typeCode);
            // Default value: prefer the <defaultvalue> direct child if
            // present (modern format), otherwise pull from the nested
            // <environmentvariabledefinitionvalues>/<environmentvariabledefinitionvalue>/<value>
            // chain (older format). The nested chain is also where env-
            // specific overrides live in solutions that ship pre-bound.
            var defaultValue = ChildText(evd, "defaultvalue")
                ?? evd.Descendants()
                    .Where(d => string.Equals(d.Name.LocalName, "value", StringComparison.OrdinalIgnoreCase))
                    .Select(d => d.Value)
                    .FirstOrDefault();
            // Structural metadata — modern solutions carry these direct
            // children on <environmentvariabledefinition>. apiid drives the
            // connector grouping; parameterkey drives site/list/library
            // distinction; parentdefinitionid carries the explicit dependency
            // edge between two env vars (e.g. a List names its Site).
            var apiId = ChildText(evd, "apiid")?.ToLowerInvariant();
            var parameterKey = ChildText(evd, "parameterkey")?.ToLowerInvariant();
            var parentEl = evd.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, "parentdefinitionid", StringComparison.OrdinalIgnoreCase));
            var parentSchemaName = parentEl is null ? null : ChildText(parentEl, "schemaname");
            string? connectorName = null;
            if (!string.IsNullOrEmpty(apiId))
            {
                var slashIdx = apiId.LastIndexOf('/');
                connectorName = slashIdx >= 0 && slashIdx < apiId.Length - 1 ? apiId[(slashIdx + 1)..] : apiId;
            }

            var enriched = new SolutionEnvironmentVariable(schema, display, typeLabel, defaultValue)
            {
                ApiId = apiId,
                ParameterKey = parameterKey,
                ParentSchemaName = parentSchemaName,
                ConnectorName = connectorName,
            };
            logger?.LogDebug(
                "Env var detected: schema={Schema} type={Type} apiid={Api} paramKey={Pk} parent={Parent}",
                enriched.SchemaName, enriched.Type, apiId ?? "(null)", parameterKey ?? "(null)", parentSchemaName ?? "(null)");
            envVars.Add(enriched);
        }

        var addedConn = connRefs.Count - initialConn;
        var addedEvd = envVars.Count - initialEvd;
        if (addedConn > 0 || addedEvd > 0)
        {
            logger?.LogInformation("Inspector {Entry}: +{Conn} conn refs, +{Vars} env vars.",
                entry.FullName, addedConn, addedEvd);
        }
    }

    private static string? ChildText(XElement parent, string localName) =>
        parent.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))?.Value;

    /// <summary>
    /// Reads either an attribute named <paramref name="localName"/> on
    /// <paramref name="parent"/>, or — fallback — a descendant element with
    /// that local name. Dataverse's solution packager has varied between
    /// the two formats over the years (attribute style for modern
    /// emissions, child-element style for older ones), so the inspector
    /// has to accept both transparently.
    /// </summary>
    private static string? AttrOrChild(XElement parent, string localName)
    {
        var attr = parent.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase));
        if (attr is not null && !string.IsNullOrEmpty(attr.Value)) return attr.Value;
        return ChildText(parent, localName);
    }

    private static string? ChildAttr(XElement parent, string localName, string attrName)
    {
        var el = parent.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase));
        return el?.Attribute(attrName)?.Value;
    }

    private static string MapEnvVarType(string typeCode) => typeCode switch
    {
        "100000000" => "Text",
        "100000001" => "Number",
        "100000002" => "Boolean",
        "100000003" => "JSON",
        "100000004" => "DataSource",
        "100000005" => "Secret",
        _ => typeCode,
    };


    private static void ScanFlowJson(ZipArchiveEntry entry, List<SharePointReference> results, ILogger? logger)
    {
        using var reader = new StreamReader(entry.Open());
        var content = reader.ReadToEnd();
        // Quick filter: only run the regex if the file even mentions sharepoint
        // (regex is cheap but JSON files can be MB-sized).
        if (content.IndexOf("sharepoint.com", StringComparison.OrdinalIgnoreCase) < 0) return;

        var matches = SharePointUrlRegex.Matches(content);
        foreach (Match m in matches)
        {
            var url = m.Value.TrimEnd('/');
            // Skip generic tenant root mentions ("https://contoso.sharepoint.com" with no
            // /sites segment) — they don't pinpoint a migratable site.
            if (!url.Contains("/sites/", StringComparison.OrdinalIgnoreCase)
                && !url.Contains("/teams/", StringComparison.OrdinalIgnoreCase))
                continue;
            results.Add(new SharePointReference(SharePointReferenceKind.FlowUrl, null, url, entry.FullName));
        }
    }

    private sealed class StringTupleComparer : IEqualityComparer<(SharePointReferenceKind, string?, string?)>
    {
        public static readonly StringTupleComparer Instance = new();
        public bool Equals((SharePointReferenceKind, string?, string?) x, (SharePointReferenceKind, string?, string?) y) =>
            x.Item1 == y.Item1
            && string.Equals(x.Item2, y.Item2, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Item3, y.Item3, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((SharePointReferenceKind, string?, string?) obj) =>
            HashCode.Combine((int)obj.Item1,
                obj.Item2?.ToLowerInvariant(),
                obj.Item3?.ToLowerInvariant());
    }
}
