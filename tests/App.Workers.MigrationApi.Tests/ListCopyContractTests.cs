using System.Text.Json;
using LINKK.Domain;
using LINKK.Workers.MigrationApi.ListCopy;

namespace LINKK.Workers.MigrationApi.Tests;

/// <summary>
/// The decisions ListCopyService takes per item before it touches SharePoint:
/// which source fields are never copied, and how the resume guard identifies an
/// item it has already migrated.
///
/// These are the parts of a 4 400-line service that can be pinned without a
/// tenant, and they are where a silent regression is most expensive — a field
/// wrongly added to the skip list drops user data with no error.
/// </summary>
public sealed class ListCopyContractTests
{
    // ── Resume guard: source item id probe ──────────────────────────────────

    private static JsonElement Item(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("""{"Id":4312}""", 4312)]
    [InlineData("""{"ID":7}""", 7)]                       // REST surfaces both spellings
    [InlineData("""{"Title":"x","Id":1}""", 1)]
    public void Item_id_is_read_from_either_spelling(string json, int expected)
    {
        ListCopyService.TryReadSourceItemId(Item(json), out var id).Should().BeTrue();
        id.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"Title":"no id here"}""")]
    [InlineData("""{"Id":"4312"}""")]                     // string, not number
    [InlineData("""{"Id":null}""")]
    [InlineData("""{"Id":0}""")]                          // 0 is not a real item id
    [InlineData("""{"Id":-3}""")]
    public void A_missing_or_unusable_id_is_rejected(string json)
    {
        // The guard must fail CLOSED: an unreadable id means "copy it", never
        // "skip it". Skipping on a bad parse would silently drop items.
        ListCopyService.TryReadSourceItemId(Item(json), out var id).Should().BeFalse();
        id.Should().Be(0);
    }

    // ── System fields never copied from source ──────────────────────────────

    [Theory]
    [InlineData("ID")]
    [InlineData("GUID")]
    [InlineData("Created")]
    [InlineData("Modified")]
    [InlineData("Author")]
    [InlineData("Editor")]
    [InlineData("ContentType")]
    [InlineData("FileRef")]
    [InlineData("FileLeafRef")]
    [InlineData("_UIVersionString")]
    [InlineData("_ModerationStatus")]
    [InlineData("MetaInfo")]
    [InlineData("WorkflowInstanceID")]
    public void Server_managed_fields_are_never_copied_directly(string field)
    {
        // Author/Editor/Created/Modified are in this list because they are
        // written through the SystemUpdate path instead, not because they are
        // dropped — see PreserveAuthorEditor.
        SystemFields.Skip.Should().Contain(field);
    }

    [Theory]
    [InlineData("Title")]
    [InlineData("Status")]
    [InlineData("DueDate")]
    [InlineData("Owner")]
    [InlineData("Budget")]
    [InlineData("Commentaires")]
    public void User_fields_are_not_in_the_skip_list(string field)
    {
        SystemFields.Skip.Should().NotContain(field);
    }

    [Fact]
    public void The_skip_list_ignores_case()
    {
        // SharePoint is inconsistent about internal-name casing across REST
        // surfaces; a case-sensitive set would let "author" through.
        SystemFields.Skip.Should().Contain("author");
        SystemFields.Skip.Should().Contain("FILEREF");
    }

    // ── Option defaults ─────────────────────────────────────────────────────

    [Fact]
    public void Defaults_preserve_versions_and_never_resume_on_a_first_run()
    {
        var options = new ListCopyOptions();

        options.CopyItems.Should().BeTrue();
        options.PreserveVersions.Should().BeTrue();
        options.OnConflict.Should().Be(ConflictPolicy.Skip);
        options.Mode.Should().Be(ListCopyMode.StructureAndContent);

        // Off by default: the resume guard is armed by the engine only when a
        // list step is retried, so a first run behaves exactly as before it
        // existed.
        options.SkipItemsAlreadyCopied.Should().BeFalse();

        // Off by default because writing Author/Editor needs the elevated
        // SystemUpdate path and a resolved user mapping.
        options.PreserveAuthorEditor.Should().BeFalse();
    }
}
