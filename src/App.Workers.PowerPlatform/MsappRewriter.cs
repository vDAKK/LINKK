using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Formulas.Tools;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Default <see cref="IMsappRewriter"/>. Uses Microsoft's official
/// <see cref="CanvasDocument"/> loader to unpack the msapp into a
/// temp source directory, re-points the SharePoint binding to the
/// target list, then re-packs via the same library so the Power Apps
/// Header.json/checksum is regenerated correctly.
///
/// Rewrite strategy — token replacement, NOT structural surgery:
///   A customized SP list form embeds the SOURCE list identity in many
///   shapes and files — the data-source <c>TableName</c> (list GUID), the
///   data-source <c>Name</c> (the alias used in every formula, e.g.
///   <c>LookUp([@testcalcul], …)</c>), the <c>DataEntityMetadataJson</c>
///   blob (whose KEY is the list GUID and whose value carries the list
///   title + <c>webUrl</c> + media URLs), plus <c>Properties.json</c>. An
///   earlier structural walk only handled <c>DatasetName</c> and the
///   string-typed metadata form, so the list GUID/name survived the
///   round-trip and the migrated form still pointed at the source list.
///
///   Instead we DISCOVER the source list's identifiers (GUID + name) from
///   the unpacked sources, build a small source→target replacement map
///   (list GUID, site URL, server-relative site path, list name), and
///   apply it as plain text across every text entry. Because each key is a
///   specific source value (a GUID, a full URL, the exact list name), the
///   replacement is naturally scoped — other lists' bindings (lookups) and
///   unrelated content are left untouched — while staying robust to the
///   per-version shape drift that broke the structural approach.
/// </summary>
public sealed class MsappRewriter : IMsappRewriter
{
    private readonly ILogger<MsappRewriter> _logger;

    // Text entries we apply the replacement map to. The unpacked sources mix
    // data-source JSON (DataSources/*.json, References/*.json, Properties),
    // the control tree + formulas (Src/*.pa.yaml / *.fx.yaml), and manifests.
    // We skip everything else (image assets etc.) to avoid corrupting binary.
    private static readonly string[] TextExtensions =
        [".json", ".yaml", ".yml", ".xml", ".txt", ".pa", ".fx"];

    public MsappRewriter(ILogger<MsappRewriter> logger)
    {
        _logger = logger;
    }

    public async Task<byte[]> RewriteSharePointBindingsAsync(
        byte[] msappBytes,
        SharePointFormRebindTarget target,
        string? sourceSiteUrl,
        Guid sourceListId,
        CancellationToken cancellationToken)
    {
        // Make all temp paths under one work folder so cleanup is one
        // Directory.Delete call regardless of how many files were created.
        var workRoot = Path.Combine(Path.GetTempPath(), "linkk-msapp-" + Guid.NewGuid().ToString("N"));
        var inputPath = Path.Combine(workRoot, "input.msapp");
        var sourceDir = Path.Combine(workRoot, "src");
        var outputPath = Path.Combine(workRoot, "output.msapp");

        try
        {
            Directory.CreateDirectory(workRoot);
            await File.WriteAllBytesAsync(inputPath, msappBytes, cancellationToken).ConfigureAwait(false);

            // Step 1: load + unpack to source dir.
            var (doc, loadErrors) = CanvasDocument.LoadFromMsapp(inputPath);
            if (doc is null)
            {
                throw new InvalidOperationException(
                    $"CanvasDocument.LoadFromMsapp returned a null document. Errors: {FormatErrors(loadErrors)}");
            }
            if (loadErrors is not null && loadErrors.HasErrors)
            {
                _logger.LogWarning(
                    "CanvasDocument.LoadFromMsapp returned errors (continuing): {Errors}",
                    FormatErrors(loadErrors));
            }
            // SaveToSources second arg = verifyOriginalPath — null means
            // "no round-trip verification"; we don't need it because we're
            // going to re-pack from these sources anyway.
            var saveSourceErrors = doc.SaveToSources(sourceDir, verifyOriginalPath: null);
            if (saveSourceErrors is not null && saveSourceErrors.HasErrors)
            {
                throw new InvalidOperationException(
                    $"CanvasDocument.SaveToSources failed: {FormatErrors(saveSourceErrors)}");
            }

            // Step 2: discover the source list identity (GUID + name) so we
            // know exactly what to swap. sourceListId (from the SP form
            // binding) anchors WHICH data source is the form's primary list;
            // the name is read off that data source.
            var (sourceListGuid, sourceListName) = DiscoverSourceListIdentity(sourceDir, sourceListId, sourceSiteUrl);
            if (sourceListGuid == Guid.Empty)
            {
                _logger.LogWarning(
                    "MsappRewriter: could not find the source SharePoint list binding in the msapp — leaving it unchanged. The migrated form will still point at the source list.");
            }

            // Step 3: build the source→target replacement map and apply it
            // across every text entry.
            var replacements = BuildReplacements(target, sourceSiteUrl, sourceListGuid, sourceListName);
            int totalHits = ApplyTextReplacements(sourceDir, replacements, cancellationToken);
            _logger.LogInformation(
                "MsappRewriter: list {SrcList} ('{SrcName}') → {TgtList} ('{TgtName}'), site → {Site}. {Hits} replacement(s) across sources.",
                sourceListGuid, sourceListName, target.ListId, target.ListDisplayName, target.SiteCollectionUrl, totalHits);

            // Step 4: re-pack. Use a fresh CanvasDocument loaded from the
            // edited sources so the library re-validates structural
            // invariants before producing the output.
            var (rebuilt, reloadErrors) = CanvasDocument.LoadFromSources(sourceDir);
            if (rebuilt is null)
            {
                throw new InvalidOperationException(
                    $"CanvasDocument.LoadFromSources after rewrite failed: {FormatErrors(reloadErrors)}");
            }
            if (reloadErrors is not null && reloadErrors.HasErrors)
            {
                _logger.LogWarning(
                    "CanvasDocument.LoadFromSources after rewrite reported errors (continuing): {Errors}",
                    FormatErrors(reloadErrors));
            }
            var saveErrors = rebuilt.SaveToMsApp(outputPath);
            if (saveErrors is not null && saveErrors.HasErrors)
            {
                throw new InvalidOperationException(
                    $"CanvasDocument.SaveToMsApp failed: {FormatErrors(saveErrors)}");
            }

            return await File.ReadAllBytesAsync(outputPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { if (Directory.Exists(workRoot)) Directory.Delete(workRoot, recursive: true); }
            catch (Exception ex) { _logger.LogDebug(ex, "Could not clean MsappRewriter temp dir {Dir}", workRoot); }
        }
    }

    /// <summary>
    /// Find the source form's primary SharePoint list GUID + display name by
    /// scanning the unpacked data-source JSON. We look for the data-source
    /// object that carries a SharePoint <c>TableName</c> (a list GUID) and a
    /// <c>Name</c> alias. When <paramref name="sourceListId"/> is known (from
    /// the SP form binding) we match on it; otherwise we fall back to the
    /// data source whose <c>DatasetName</c> matches the source site URL.
    /// </summary>
    private (Guid Guid, string? Name) DiscoverSourceListIdentity(string sourceDir, Guid sourceListId, string? sourceSiteUrl)
    {
        (Guid Guid, string? Name) bySite = (Guid.Empty, null);
        foreach (var jsonPath in Directory.EnumerateFiles(sourceDir, "*.json", SearchOption.AllDirectories))
        {
            JsonNode? root;
            try
            {
                using var fs = File.OpenRead(jsonPath);
                root = JsonNode.Parse(fs);
            }
            catch (JsonException) { continue; }
            if (root is null) continue;

            foreach (var ds in EnumerateSharePointDataSources(root))
            {
                var tableName = (ds["TableName"] as JsonValue)?.GetValue<string>();
                var datasetName = (ds["DatasetName"] as JsonValue)?.GetValue<string>();

                // Exact match on the known source list GUID — strongest signal.
                if (sourceListId != Guid.Empty
                    && Guid.TryParse(tableName, out var tg) && tg == sourceListId)
                {
                    return (sourceListId, ResolveDataSourceName(ds, sourceListId, jsonPath));
                }

                // Otherwise remember the first SP data source bound to the
                // source site as a fallback.
                if (bySite.Guid == Guid.Empty
                    && Guid.TryParse(tableName, out var anyGuid)
                    && (sourceSiteUrl is null
                        || (datasetName is not null && UrlsEqual(datasetName, sourceSiteUrl))))
                {
                    bySite = (anyGuid, ResolveDataSourceName(ds, anyGuid, jsonPath));
                }
            }
        }

        // If we were given a source list id but never found a matching data
        // source, trust the id anyway (name unknown).
        if (sourceListId != Guid.Empty) return (sourceListId, bySite.Name);
        return bySite;
    }

    /// <summary>
    /// Resolve the human-facing list name for a data source. The unpacked
    /// "sources" format doesn't always carry <c>Name</c> on the object that
    /// holds <c>TableName</c>, so we fall back to the list <c>title</c> inside
    /// the <c>DataEntityMetadataJson</c> blob (keyed by the list GUID, or a
    /// plain string on older emissions), then to the data-source file name.
    /// </summary>
    private static string? ResolveDataSourceName(JsonObject ds, Guid listGuid, string jsonPath)
    {
        var name = (ds["Name"] as JsonValue)?.GetValue<string>();
        if (!string.IsNullOrEmpty(name)) return name;

        // DataEntityMetadataJson: object {guid: "<escaped json>"} or a string.
        var dem = ds["DataEntityMetadataJson"];
        string? inner = dem switch
        {
            JsonObject demObj => (demObj[listGuid.ToString("D")] as JsonValue)?.GetValue<string>()
                                 ?? demObj.Select(kv => (kv.Value as JsonValue)?.GetValue<string>()).FirstOrDefault(v => v is not null),
            JsonValue demVal when demVal.TryGetValue<string>(out var s) => s,
            _ => null,
        };
        if (!string.IsNullOrEmpty(inner))
        {
            try
            {
                if (JsonNode.Parse(inner) is JsonObject meta)
                {
                    var title = (meta["title"] as JsonValue)?.GetValue<string>();
                    if (!string.IsNullOrEmpty(title)) return title;
                }
            }
            catch (JsonException) { /* fall through */ }
        }

        // Last resort: a file under DataSources/ is named after the list.
        // Scope strictly to that folder — using an arbitrary file name (e.g.
        // "CanvasManifest") as a global replace token would corrupt the app.
        var dir = Path.GetFileName(Path.GetDirectoryName(jsonPath) ?? "");
        if (string.Equals(dir, "DataSources", StringComparison.OrdinalIgnoreCase))
        {
            var fileName = Path.GetFileNameWithoutExtension(jsonPath);
            if (!string.IsNullOrEmpty(fileName)) return fileName;
        }
        return null;
    }

    /// <summary>
    /// Yield every object in the tree that looks like a SharePoint data
    /// source (its <c>Service</c>/<c>ApiId</c> names the SharePoint connector,
    /// or it has a <c>DatasetName</c> that's a SharePoint URL).
    /// </summary>
    private static IEnumerable<JsonObject> EnumerateSharePointDataSources(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            var service = (obj["Service"] as JsonValue)?.GetValue<string>();
            var apiId = (obj["ApiId"] as JsonValue)?.GetValue<string>();
            var datasetName = (obj["DatasetName"] as JsonValue)?.GetValue<string>();
            bool looksLikeSp =
                (service?.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase) ?? false)
                || (apiId?.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase) ?? false)
                || (datasetName is not null && datasetName.Contains("sharepoint.com", StringComparison.OrdinalIgnoreCase));
            if (looksLikeSp) yield return obj;

            foreach (var kv in obj)
            {
                if (kv.Value is null) continue;
                foreach (var x in EnumerateSharePointDataSources(kv.Value)) yield return x;
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is null) continue;
                foreach (var x in EnumerateSharePointDataSources(item)) yield return x;
            }
        }
    }

    /// <summary>
    /// Build the ordered source→target replacement list. Order matters: we
    /// replace the most specific / longest strings first (full URLs before
    /// the server-relative path) so a shorter key can't pre-empt a longer one.
    /// </summary>
    private static List<(string Old, string New, bool IgnoreCase)> BuildReplacements(
        SharePointFormRebindTarget target, string? sourceSiteUrl, Guid sourceListGuid, string? sourceListName)
    {
        var list = new List<(string, string, bool)>();

        var targetSite = target.SiteCollectionUrl.TrimEnd('/');
        if (!string.IsNullOrEmpty(sourceSiteUrl))
        {
            var srcSite = sourceSiteUrl.TrimEnd('/');
            if (!string.Equals(srcSite, targetSite, StringComparison.OrdinalIgnoreCase))
            {
                // Full site URL (DatasetName, webUrl, media base URLs).
                list.Add((srcSite, targetSite, true));
                // Server-relative site path (x-ms-media-default-folder-path,
                // and any path-only reference).
                var srcPath = TryGetAbsolutePath(srcSite);
                var tgtPath = TryGetAbsolutePath(targetSite);
                if (!string.IsNullOrEmpty(srcPath) && !string.IsNullOrEmpty(tgtPath)
                    && !string.Equals(srcPath, tgtPath, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add((srcPath!, tgtPath!, true));
                }
            }
        }

        // List GUID (TableName, DataEntityMetadataJson key + inner name,
        // /tables/{guid}/ paths, Properties.json). GUIDs are emitted lower-
        // case but match case-insensitively to be safe.
        if (sourceListGuid != Guid.Empty && sourceListGuid != target.ListId)
        {
            list.Add((sourceListGuid.ToString("D"), target.ListId.ToString("D"), true));
        }

        // List name / data-source alias (formulas like LookUp([@name]),
        // the data-source Name, the metadata title, the webUrl path segment).
        if (!string.IsNullOrEmpty(sourceListName)
            && !string.IsNullOrEmpty(target.ListDisplayName)
            && !string.Equals(sourceListName, target.ListDisplayName, StringComparison.Ordinal))
        {
            list.Add((sourceListName!, target.ListDisplayName, false));
        }

        return list;
    }

    /// <summary>
    /// Apply the replacement map to every text file under the sources dir.
    /// Returns the total number of files changed.
    /// </summary>
    private int ApplyTextReplacements(
        string sourceDir, List<(string Old, string New, bool IgnoreCase)> replacements, CancellationToken cancellationToken)
    {
        if (replacements.Count == 0) return 0;
        int filesChanged = 0;
        foreach (var path in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(path);
            if (!TextExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;

            string content;
            try { content = File.ReadAllText(path, Encoding.UTF8); }
            catch (Exception ex) { _logger.LogDebug(ex, "Skipping unreadable file {Path}", path); continue; }

            var updated = content;
            foreach (var (oldVal, newVal, ignoreCase) in replacements)
            {
                updated = updated.Replace(oldVal, newVal,
                    ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            if (!ReferenceEquals(updated, content) && !string.Equals(updated, content, StringComparison.Ordinal))
            {
                try
                {
                    File.WriteAllText(path, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    filesChanged++;
                    _logger.LogDebug("MsappRewriter: rewrote {Path}", path);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to write rewritten file {Path}", path);
                }
            }
        }
        return filesChanged;
    }

    private static string? TryGetAbsolutePath(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.AbsolutePath.TrimEnd('/') : null;

    private static bool UrlsEqual(string a, string b) =>
        string.Equals(NormalizeUrl(a), NormalizeUrl(b), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeUrl(string s)
    {
        var t = s.Trim().TrimEnd('/');
        return Uri.TryCreate(t, UriKind.Absolute, out var u)
            ? $"{u.Scheme.ToLowerInvariant()}://{u.Host.ToLowerInvariant()}{u.AbsolutePath.TrimEnd('/')}"
            : t.ToLowerInvariant();
    }

    private static string FormatErrors(ErrorContainer? c) =>
        c is null ? "(no error container)" : c.ToString() ?? "(no error toString)";
}
