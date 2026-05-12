using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Formulas.Tools;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Default <see cref="IMsappRewriter"/>. Uses Microsoft's official
/// <see cref="CanvasDocument"/> loader to unpack the msapp into a
/// temp source directory, rewrites the SharePoint DataSource JSON
/// blocks in-place, then re-packs via the same library so the
/// Power Apps Header.json checksum is regenerated correctly.
///
/// Implementation notes:
///   - We use disk temp files because the Formulas.Tools 0.8 preview
///     public API works on paths, not streams. Cleanup is in a finally.
///   - The DataSource JSON shape has shifted over Power Apps versions.
///     We walk every .json file under the source dir and apply the
///     rewrite if the file looks like a SharePoint DataSource (has a
///     <c>DatasetName</c> property that's a SharePoint URL, or has a
///     nested <c>DataEntityMetadataJson</c> string).
///   - The <c>DataEntityMetadataJson</c> value is a JSON-encoded
///     STRING (escaped JSON-in-JSON). We deserialize it, mutate the
///     SiteId / WebId / ListId / siteCollectionUrl fields, re-serialize.
///   - We do best-effort logging of which fields we changed so a
///     mis-shapen Power Apps emission leaves a diagnostic trail.
/// </summary>
public sealed class MsappRewriter : IMsappRewriter
{
    private readonly ILogger<MsappRewriter> _logger;

    public MsappRewriter(ILogger<MsappRewriter> logger)
    {
        _logger = logger;
    }

    public async Task<byte[]> RewriteSharePointBindingsAsync(
        byte[] msappBytes,
        SharePointFormRebindTarget target,
        string? sourceSiteUrl,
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

            // Step 2: walk + rewrite.
            int rewrites = 0;
            foreach (var jsonPath in Directory.EnumerateFiles(sourceDir, "*.json", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryRewriteJsonFile(jsonPath, target, sourceSiteUrl))
                {
                    rewrites++;
                    _logger.LogDebug("Rewrote SharePoint binding in {Path}", jsonPath);
                }
            }
            if (rewrites == 0)
            {
                _logger.LogWarning(
                    "MsappRewriter: no SharePoint DataSource blocks were rewritten. The msapp may not contain a SP binding, or its format is unexpected.");
            }
            else
            {
                _logger.LogInformation("MsappRewriter: rewrote {Count} SharePoint DataSource block(s).", rewrites);
            }

            // Step 3: re-pack. Use a fresh CanvasDocument loaded from the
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
    /// Inspect one JSON file from the unpacked sources. Returns true if
    /// we identified and rewrote a SharePoint DataSource block; false
    /// otherwise (other files: control tree, themes, properties, etc.).
    /// </summary>
    private bool TryRewriteJsonFile(string jsonPath, SharePointFormRebindTarget target, string? sourceSiteUrl)
    {
        JsonNode? root;
        try
        {
            using var fs = File.OpenRead(jsonPath);
            root = JsonNode.Parse(fs, new JsonNodeOptions { PropertyNameCaseInsensitive = false });
        }
        catch (JsonException)
        {
            // Not valid JSON (could be a yaml mistakenly under *.json glob,
            // or a binary blob — Power Apps unpacked dir is mixed-content).
            return false;
        }
        if (root is null) return false;

        // The structure of a SharePoint DataSource entry — across emissions —
        // always has a `DatasetName` string property at SOME nesting depth.
        // We walk the tree to find every object that looks like one and
        // rewrite in place.
        bool changed = WalkAndRewrite(root, target, sourceSiteUrl);
        if (!changed) return false;

        try
        {
            using var fs = File.Create(jsonPath);
            using var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true });
            root.WriteTo(writer);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write rewritten JSON back to {Path} — skipping.", jsonPath);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Recursive walker that mutates SharePoint DataSource blocks in
    /// place. Returns true if at least one block was changed.
    /// </summary>
    private bool WalkAndRewrite(JsonNode node, SharePointFormRebindTarget target, string? sourceSiteUrl)
    {
        bool changed = false;
        if (node is JsonObject obj)
        {
            // Heuristic: an object with DatasetName + TableName (string-typed)
            // is a SharePoint DataSource block. We also check Service / Source
            // properties when present so we don't accidentally rewrite a
            // non-SP datasource that uses the same field names.
            var datasetName = (obj["DatasetName"] as JsonValue)?.GetValue<string>();
            var tableName = (obj["TableName"] as JsonValue)?.GetValue<string>();
            var service = (obj["Service"] as JsonValue)?.GetValue<string>();
            var apiId = (obj["ApiId"] as JsonValue)?.GetValue<string>();

            bool looksLikeSp = (
                !string.IsNullOrEmpty(datasetName)
                && !string.IsNullOrEmpty(tableName)
                && IsSharePointSiteUrl(datasetName!)
            ) || (
                (service?.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase) ?? false)
                || (apiId?.Contains("sharepointonline", StringComparison.OrdinalIgnoreCase) ?? false)
            );

            if (looksLikeSp)
            {
                // When sourceSiteUrl is set, only rewrite blocks bound to
                // that site — lookup-heavy forms may reference other lists
                // on other sites we shouldn't touch.
                bool matches = sourceSiteUrl is null
                    || (datasetName is not null && string.Equals(
                        NormalizeUrl(datasetName), NormalizeUrl(sourceSiteUrl), StringComparison.OrdinalIgnoreCase));
                if (matches)
                {
                    obj["DatasetName"] = target.SiteCollectionUrl;
                    obj["TableName"] = target.ListId.ToString("D");
                    // Some emissions also carry ServiceUrl + Source — keep
                    // them aligned with the new site.
                    if (obj.ContainsKey("ServiceUrl"))
                    {
                        obj["ServiceUrl"] = target.SiteCollectionUrl;
                    }
                    if (obj.ContainsKey("Source"))
                    {
                        obj["Source"] = target.SiteCollectionUrl;
                    }
                    // DataEntityMetadataJson is a STRING-encoded JSON that
                    // carries the (TenantId, SiteId, WebId, ListId) tuple
                    // for newer Power Apps. Rewrite it in place.
                    if (obj["DataEntityMetadataJson"] is JsonValue dem && dem.TryGetValue<string>(out var demStr)
                        && !string.IsNullOrEmpty(demStr))
                    {
                        var rewritten = RewriteDataEntityMetadataJson(demStr, target);
                        if (rewritten is not null)
                        {
                            obj["DataEntityMetadataJson"] = rewritten;
                        }
                    }
                    changed = true;
                }
            }

            // Recurse into every child.
            foreach (var kv in obj.ToList())
            {
                if (kv.Value is not null && WalkAndRewrite(kv.Value, target, sourceSiteUrl))
                {
                    changed = true;
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not null && WalkAndRewrite(item, target, sourceSiteUrl))
                {
                    changed = true;
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// DataEntityMetadataJson is itself a JSON document encoded as a
    /// string. We deserialize, mutate the well-known fields, and
    /// re-serialize as a string so it slots back into the parent
    /// DataSource object.
    /// </summary>
    private string? RewriteDataEntityMetadataJson(string demJsonString, SharePointFormRebindTarget target)
    {
        JsonNode? inner;
        try
        {
            inner = JsonNode.Parse(demJsonString);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "DataEntityMetadataJson did not parse — leaving as-is.");
            return null;
        }
        if (inner is not JsonObject innerObj) return null;

        // Known field names (case sensitive in JSON; Power Apps emits PascalCase).
        // Touch each if present, leave unchanged otherwise.
        SetIfPresent(innerObj, "TenantId", target.TenantId.ToString("D"));
        SetIfPresent(innerObj, "SiteId", target.SiteId.ToString("D"));
        SetIfPresent(innerObj, "WebId", target.WebId.ToString("D"));
        SetIfPresent(innerObj, "ListId", target.ListId.ToString("D"));
        SetIfPresent(innerObj, "SiteCollectionUrl", target.SiteCollectionUrl);
        SetIfPresent(innerObj, "siteUrl", target.SiteCollectionUrl);
        SetIfPresent(innerObj, "siteCollectionUrl", target.SiteCollectionUrl);
        SetIfPresent(innerObj, "ListDisplayName", target.ListDisplayName);
        SetIfPresent(innerObj, "EntitySetName", target.ListDisplayName);

        // Re-serialize. Use serializer options that match Power Apps'
        // emission style (no escaping of slashes; PascalCase preserved).
        return inner.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        });
    }

    private static void SetIfPresent(JsonObject obj, string key, string value)
    {
        if (obj.ContainsKey(key))
        {
            obj[key] = value;
        }
    }

    private static bool IsSharePointSiteUrl(string s) =>
        s.Contains("sharepoint.com", StringComparison.OrdinalIgnoreCase);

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
