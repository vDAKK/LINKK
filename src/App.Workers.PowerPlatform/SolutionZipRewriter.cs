using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Rewrite SharePoint URLs inside a solution .zip before importing into a
/// target environment. Used after the user has chosen target SP sites for
/// each detected source URL — without rewriting, the connection references
/// and embedded flow URLs still point at the source tenant, so the imported
/// solution would call back into the source even when run from the target.
///
/// Strategy: re-archive the zip entry-by-entry. For <c>customizations.xml</c>
/// and any <c>Workflows/*.json</c>, do a plain text substring replace of
/// every mapped URL. Other entries are copied byte-for-byte. We deliberately
/// avoid touching binary entries (canvas-apps .msapp, plugins, etc.) — they
/// can't be safely text-edited.
/// </summary>
public static class SolutionZipRewriter
{
    /// <summary>
    /// Re-pack <paramref name="originalZip"/> with every key in
    /// <paramref name="urlMap"/> replaced by its value across text entries.
    /// Returns the new zip bytes. Comparison is case-insensitive on the
    /// host portion (SharePoint canonicalises hosts to lowercase, but
    /// URLs in flow JSON sometimes carry mixed case — easier to match
    /// case-insensitive than to normalise both sides).
    /// </summary>
    public static byte[] RewriteSharePointUrls(
        byte[] originalZip,
        IReadOnlyDictionary<string, string> urlMap,
        ILogger? logger = null)
    {
        if (urlMap.Count == 0) return originalZip;

        var output = new MemoryStream();
        using (var srcMs = new MemoryStream(originalZip))
        using (var src = new ZipArchive(srcMs, ZipArchiveMode.Read, leaveOpen: false))
        using (var dst = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in src.Entries)
            {
                var isTextTarget =
                    string.Equals(entry.FullName, "customizations.xml", StringComparison.OrdinalIgnoreCase)
                    || (entry.FullName.StartsWith("Workflows/", StringComparison.OrdinalIgnoreCase)
                        && entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase));

                var newEntry = dst.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                if (!isTextTarget)
                {
                    // Binary copy — no decode/encode round-trip.
                    using var srcStream = entry.Open();
                    using var dstStream = newEntry.Open();
                    srcStream.CopyTo(dstStream);
                    continue;
                }

                string content;
                using (var reader = new StreamReader(entry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    content = reader.ReadToEnd();
                }

                int replacements = 0;
                foreach (var (source, target) in urlMap)
                {
                    if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(target)) continue;
                    // OrdinalIgnoreCase replace via regex would be cleaner;
                    // simple Replace covers the dominant case (URLs land
                    // identically in the zip as the regex picked them up).
                    var before = content;
                    content = content.Replace(source, target, StringComparison.OrdinalIgnoreCase);
                    if (!ReferenceEquals(before, content)) replacements++;
                }
                if (replacements > 0)
                {
                    logger?.LogInformation("Zip rewriter: {Hits} URL(s) replaced in {Entry}.", replacements, entry.FullName);
                }

                using var dstWriter = new StreamWriter(newEntry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                dstWriter.Write(content);
            }
        }

        return output.ToArray();
    }

    /// <summary>
    /// Re-pack the zip after replacing the default value of each environment
    /// variable named in <paramref name="envVarValues"/> (key = schemaname).
    /// This is the correct rebinding path for parametrised solutions — the
    /// user edits values, we patch customizations.xml, the imported solution
    /// picks them up in the target environment. Variables not listed in the
    /// map are left untouched.
    /// </summary>
    public static byte[] RewriteEnvironmentVariableValues(
        byte[] originalZip,
        IReadOnlyDictionary<string, string?> envVarValues,
        ILogger? logger = null)
    {
        if (envVarValues.Count == 0) return originalZip;

        var output = new MemoryStream();
        using (var srcMs = new MemoryStream(originalZip))
        using (var src = new ZipArchive(srcMs, ZipArchiveMode.Read, leaveOpen: false))
        using (var dst = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in src.Entries)
            {
                var isCustomizations = string.Equals(entry.FullName, "customizations.xml", StringComparison.OrdinalIgnoreCase);
                var newEntry = dst.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                if (!isCustomizations)
                {
                    using var srcStream = entry.Open();
                    using var dstStream = newEntry.Open();
                    srcStream.CopyTo(dstStream);
                    continue;
                }

                XDocument doc;
                using (var rdr = entry.Open())
                {
                    doc = XDocument.Load(rdr);
                }

                int patched = 0;
                foreach (var evd in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, "environmentvariabledefinition", StringComparison.OrdinalIgnoreCase)))
                {
                    var schemaEl = evd.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, "schemaname", StringComparison.OrdinalIgnoreCase));
                    var schema = schemaEl?.Value ?? "";
                    if (string.IsNullOrEmpty(schema)) continue;
                    if (!envVarValues.TryGetValue(schema, out var newValue)) continue;

                    // Locate (or create) the <environmentvariablevalues>/<environmentvariablevalue>/<value>
                    // chain. New solutions emit it pre-populated; older ones
                    // sometimes ship without a value node — we add it.
                    var valuesContainer = evd.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, "environmentvariablevalues", StringComparison.OrdinalIgnoreCase));
                    if (valuesContainer is null)
                    {
                        valuesContainer = new XElement(evd.GetDefaultNamespace() + "environmentvariablevalues");
                        evd.Add(valuesContainer);
                    }
                    var valueContainer = valuesContainer.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, "environmentvariablevalue", StringComparison.OrdinalIgnoreCase));
                    if (valueContainer is null)
                    {
                        valueContainer = new XElement(valuesContainer.GetDefaultNamespace() + "environmentvariablevalue");
                        valuesContainer.Add(valueContainer);
                    }
                    var valueEl = valueContainer.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, "value", StringComparison.OrdinalIgnoreCase));
                    if (valueEl is null)
                    {
                        valueEl = new XElement(valueContainer.GetDefaultNamespace() + "value");
                        valueContainer.Add(valueEl);
                    }
                    valueEl.Value = newValue ?? string.Empty;
                    patched++;
                }
                logger?.LogInformation("Zip rewriter: patched {Count} environment variable value(s) in customizations.xml.", patched);

                using var writeStream = newEntry.Open();
                doc.Save(writeStream, SaveOptions.None);
            }
        }
        return output.ToArray();
    }
}
