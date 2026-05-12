using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace LINKK.Workers.PowerPlatform;

/// <summary>
/// Builds a minimal Power Platform solution zip that wraps a single
/// rewritten <c>.msapp</c> as a Canvas App component. Used as the
/// publish-on-target step when the direct REST upload paths fail —
/// the existing <see cref="IPowerPlatformDiscoveryService.StartImportSolutionAsync"/>
/// pipeline accepts this zip and imports the app onto the target env.
///
/// The structure follows what <c>pac solution unpack/pack</c> produces
/// for a Canvas-App-only solution:
///   solution.zip
///   ├── [Content_Types].xml
///   ├── solution.xml          (publisher + root components list)
///   ├── customizations.xml    (per-component metadata)
///   └── CanvasApps/{logicalName}_DocumentKey/
///       ├── CanvasManifest.json
///       └── {logicalName}.msapp
///
/// Pure static helper — no I/O beyond the in-memory zip stream.
/// </summary>
public static class SolutionPackager
{
    private const string PublisherPrefix = "linkk";
    private const string PublisherUniqueName = "linkkmigration";
    private const string PublisherDisplayName = "LINKK Migration";
    private const string SolutionVersion = "1.0.0.0";

    /// <summary>
    /// Build a solution.zip blob containing a single Canvas App built
    /// from <paramref name="msappBytes"/>. The solution gets a unique
    /// name + the canvas app gets a logical name derived from
    /// <paramref name="displayName"/>; both are guaranteed Dataverse-
    /// valid (lowercase alnum + publisher prefix).
    /// </summary>
    public static byte[] PackMsappAsSolution(byte[] msappBytes, string displayName)
    {
        var (logicalName, solutionUnique) = BuildIdentifiers(displayName);
        var nowIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        using var ms = new MemoryStream();
        // leaveOpen=true so we can flush + read ToArray after the using block.
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddText(zip, "[Content_Types].xml", BuildContentTypesXml());
            AddText(zip, "solution.xml", BuildSolutionXml(solutionUnique, displayName, logicalName));
            AddText(zip, "customizations.xml", BuildCustomizationsXml(logicalName, displayName, nowIso));
            AddText(zip, $"CanvasApps/{logicalName}_DocumentKey/CanvasManifest.json",
                BuildCanvasManifest(logicalName, displayName, nowIso));
            AddBytes(zip, $"CanvasApps/{logicalName}_DocumentKey/{logicalName}.msapp", msappBytes);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Derive Dataverse-valid (logicalName, solutionUniqueName) from the
    /// user-provided display name. Logical names must be lowercase
    /// alphanumeric and prefixed with the publisher prefix; we suffix a
    /// timestamp to keep names unique across re-runs.
    /// </summary>
    public static (string logicalName, string solutionUniqueName) BuildIdentifiers(string displayName)
    {
        var safe = Regex.Replace((displayName ?? "form").ToLowerInvariant(), "[^a-z0-9]", "");
        if (string.IsNullOrEmpty(safe)) safe = "form";
        if (safe.Length > 30) safe = safe[..30];
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var logicalName = $"{PublisherPrefix}_{safe}{stamp}";
        var solutionUniqueName = $"LINKKFormMigration_{safe}_{stamp}";
        return (logicalName, solutionUniqueName);
    }

    private static void AddText(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private static void AddBytes(ZipArchive zip, string path, byte[] data)
    {
        var entry = zip.CreateEntry(path);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    private static string BuildContentTypesXml() =>
        """
        <?xml version="1.0" encoding="utf-8"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
          <Default Extension="xml" ContentType="application/octet-stream" />
          <Default Extension="msapp" ContentType="application/octet-stream" />
          <Default Extension="json" ContentType="application/octet-stream" />
        </Types>
        """;

    /// <summary>
    /// solution.xml — manifests the solution + the publisher + the root
    /// components included. The Canvas App is RootComponent type=300.
    /// Behavior=0 means "Include" (vs. "Subcomponent only"). schemaName
    /// for canvas apps is the same as the logical name.
    /// </summary>
    private static string BuildSolutionXml(string solutionUniqueName, string displayName, string canvasAppLogicalName)
    {
        var escapedDisplay = System.Security.SecurityElement.Escape(displayName) ?? displayName;
        return $"""
        <?xml version="1.0" encoding="utf-8"?>
        <ImportExportXml version="9.2.0.0" SolutionPackageVersion="9.2" languagecode="1033" generatedBy="LINKK" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
          <SolutionManifest>
            <UniqueName>{solutionUniqueName}</UniqueName>
            <LocalizedNames>
              <LocalizedName description="{escapedDisplay}" languagecode="1033" />
            </LocalizedNames>
            <Descriptions>
              <Description description="Form migrated by LINKK" languagecode="1033" />
            </Descriptions>
            <Version>{SolutionVersion}</Version>
            <Managed>0</Managed>
            <Publisher>
              <UniqueName>{PublisherUniqueName}</UniqueName>
              <LocalizedNames>
                <LocalizedName description="{PublisherDisplayName}" languagecode="1033" />
              </LocalizedNames>
              <Descriptions>
                <Description description="LINKK form migration tool" languagecode="1033" />
              </Descriptions>
              <EMailAddress xsi:nil="true" />
              <SupportingWebsiteUrl xsi:nil="true" />
              <CustomizationPrefix>{PublisherPrefix}</CustomizationPrefix>
              <CustomizationOptionValuePrefix>10000</CustomizationOptionValuePrefix>
              <Addresses>
                <Address>
                  <AddressNumber>1</AddressNumber>
                  <AddressTypeCode>1</AddressTypeCode>
                  <City xsi:nil="true" />
                  <County xsi:nil="true" />
                  <Country xsi:nil="true" />
                  <Fax xsi:nil="true" />
                  <FreightTermsCode xsi:nil="true" />
                  <ImportSequenceNumber xsi:nil="true" />
                  <Latitude xsi:nil="true" />
                  <Line1 xsi:nil="true" />
                  <Line2 xsi:nil="true" />
                  <Line3 xsi:nil="true" />
                  <Longitude xsi:nil="true" />
                  <Name xsi:nil="true" />
                  <PostalCode xsi:nil="true" />
                  <PostOfficeBox xsi:nil="true" />
                  <PrimaryContactName xsi:nil="true" />
                  <ShippingMethodCode>1</ShippingMethodCode>
                  <StateOrProvince xsi:nil="true" />
                  <Telephone1 xsi:nil="true" />
                  <Telephone2 xsi:nil="true" />
                  <Telephone3 xsi:nil="true" />
                  <TimeZoneRuleVersionNumber xsi:nil="true" />
                  <UPSZone xsi:nil="true" />
                  <UTCOffset xsi:nil="true" />
                  <UTCConversionTimeZoneCode xsi:nil="true" />
                </Address>
                <Address>
                  <AddressNumber>2</AddressNumber>
                  <AddressTypeCode>1</AddressTypeCode>
                  <City xsi:nil="true" />
                  <County xsi:nil="true" />
                  <Country xsi:nil="true" />
                  <Fax xsi:nil="true" />
                  <FreightTermsCode xsi:nil="true" />
                  <ImportSequenceNumber xsi:nil="true" />
                  <Latitude xsi:nil="true" />
                  <Line1 xsi:nil="true" />
                  <Line2 xsi:nil="true" />
                  <Line3 xsi:nil="true" />
                  <Longitude xsi:nil="true" />
                  <Name xsi:nil="true" />
                  <PostalCode xsi:nil="true" />
                  <PostOfficeBox xsi:nil="true" />
                  <PrimaryContactName xsi:nil="true" />
                  <ShippingMethodCode>1</ShippingMethodCode>
                  <StateOrProvince xsi:nil="true" />
                  <Telephone1 xsi:nil="true" />
                  <Telephone2 xsi:nil="true" />
                  <Telephone3 xsi:nil="true" />
                  <TimeZoneRuleVersionNumber xsi:nil="true" />
                  <UPSZone xsi:nil="true" />
                  <UTCOffset xsi:nil="true" />
                  <UTCConversionTimeZoneCode xsi:nil="true" />
                </Address>
              </Addresses>
            </Publisher>
            <RootComponents>
              <RootComponent type="300" schemaName="{canvasAppLogicalName}" behavior="0" />
            </RootComponents>
            <MissingDependencies />
          </SolutionManifest>
        </ImportExportXml>
        """;
    }

    /// <summary>
    /// customizations.xml — per-component metadata. The CanvasApp must
    /// reference its asset files (the .msapp) so the importer knows
    /// where to find them. Without &lt;SourceFiles&gt; / &lt;DocumentKey&gt; MS
    /// errors with "should contain at least one asset file" even when
    /// the msapp is physically present in the zip.
    /// </summary>
    private static string BuildCustomizationsXml(string canvasAppLogicalName, string displayName, string nowIso)
    {
        var escapedDisplay = System.Security.SecurityElement.Escape(displayName) ?? displayName;
        var msappFileName = $"{canvasAppLogicalName}.msapp";
        // Minimal CanvasApp element — only the Dataverse-known attributes.
        // Previous attempts with <DocumentKey>, <BackgroundColor>,
        // <CreatedTime>, <LastModifiedTime> all triggered schema
        // validation errors ("doesn't contain attribute with Name = X").
        // We keep just the three guaranteed-valid ones; asset references
        // live in CanvasManifest.json inside the _DocumentKey folder.
        return $"""
        <?xml version="1.0" encoding="utf-8"?>
        <ImportExportXml xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" version="9.2.0.0">
          <CanvasApps>
            <CanvasApp>
              <Name>{canvasAppLogicalName}</Name>
              <DisplayName>{escapedDisplay}</DisplayName>
              <Description></Description>
            </CanvasApp>
          </CanvasApps>
          <EntityMaps />
          <EntityRelationships />
          <OrganizationSettings />
          <optionsets />
          <Templates />
          <EntityDataProviders />
          <Languages>
            <Language>1033</Language>
          </Languages>
        </ImportExportXml>
        """;
    }

    /// <summary>
    /// CanvasManifest.json — sits alongside the .msapp inside the
    /// CanvasApps/{logicalName}_DocumentKey/ folder. The
    /// <c>FileEntries</c> array is REQUIRED — Dataverse's solution
    /// importer reads it to know what asset files (the .msapp) are
    /// part of the canvas app. Without it the importer errors with
    /// "The request to import a canvas app should contain at least
    /// one asset file."
    /// </summary>
    private static string BuildCanvasManifest(string canvasAppLogicalName, string displayName, string nowIso)
    {
        var jsonDisplay = System.Text.Json.JsonEncodedText.Encode(displayName);
        var jsonName = System.Text.Json.JsonEncodedText.Encode(canvasAppLogicalName);
        var msappFileName = $"{canvasAppLogicalName}.msapp";
        var jsonMsappFile = System.Text.Json.JsonEncodedText.Encode(msappFileName);
        return $$"""
        {
          "FormatVersion": "1.328",
          "Name": "{{jsonName}}",
          "DisplayName": "{{jsonDisplay}}",
          "AppDescription": "",
          "AppCreatedTime": "{{nowIso}}",
          "AppLastModifiedTime": "{{nowIso}}",
          "BackgroundColor": "rgba(0, 176, 240, 1)",
          "AuthorName": "LINKK",
          "Owner": "LINKK",
          "AppVersion": "{{nowIso}}",
          "DocumentLayoutWidth": 640.0,
          "DocumentLayoutHeight": 1136.0,
          "DocumentLayoutOrientation": "Portrait",
          "FileEntries": [
            {
              "Name": "{{jsonMsappFile}}",
              "FileType": "MsApp"
            }
          ]
        }
        """;
    }
}
