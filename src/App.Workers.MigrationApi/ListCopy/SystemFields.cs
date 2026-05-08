namespace LINKK.Workers.MigrationApi.ListCopy;

/// <summary>
/// SharePoint internal/system fields we never copy from source to target. They are
/// either auto-managed by SP, file-related (handled separately for libraries), or tied
/// to the source environment (workflow, copy origin, virus scan, etc.).
/// </summary>
internal static class SystemFields
{
    public static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        // Identity / version metadata
        "ID", "GUID", "ContentTypeId", "ContentType", "_UIVersionString", "_UIVersion",
        "_Level", "_IsCurrentVersion", "_ModerationStatus", "_ModerationComments",
        "owshiddenversion", "ContentVersion", "ParentVersionString", "ParentLeafName",
        "_HasCopyDestinations", "_CopySource", "_SourceUrl", "_SharedFileIndex",

        // Author / dates (auto by SP, optional preservation handled elsewhere)
        "Created", "Modified", "Author", "Editor", "AppAuthor", "AppEditor",
        "Modified_x0020_By", "Created_x0020_By", "Last_x0020_Modified", "Created_x0020_Date",

        // File / folder metadata (handled by file copy)
        "FileLeafRef", "FileRef", "FileDirRef", "FSObjType", "DocIcon", "ServerUrl",
        "EncodedAbsUrl", "BaseName", "FileSizeDisplay", "File_x0020_Type",
        "HTML_x0020_File_x0020_Type", "MetaInfo", "ProgId", "ScopeId", "PermMask",
        "_CheckinComment", "TemplateUrl", "xd_ProgID", "xd_Signature", "_HasEncryptedContent",
        "_VirusStatus", "_VirusVendorID", "_VirusInfo", "_dlc_DocId", "_dlc_DocIdUrl",
        "_dlc_DocIdPersistId", "Restricted",

        // View / UI helpers
        "Edit", "Type", "Order", "SelectTitle", "SelectFilename",
        "LinkTitleNoMenu", "LinkTitle", "LinkTitle2",
        "LinkFilenameNoMenu", "LinkFilename", "LinkFilename2",
        "ItemChildCount", "FolderChildCount", "_CommentCount", "_LikeCount",
        "Combine", "RepairDocument", "ShowRepairView",

        // Workflow / instance / system
        "WorkflowVersion", "InstanceID", "WorkflowInstanceID", "NoExecute", "OriginatorId",
    };
}
