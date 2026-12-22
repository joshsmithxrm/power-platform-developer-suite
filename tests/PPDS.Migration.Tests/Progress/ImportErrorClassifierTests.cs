using FluentAssertions;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Migration.Tests.Progress;

/// <summary>
/// The one classifier behind the console's error pattern, the errors file, the summary's pattern counts and the
/// error report (#2058).
/// </summary>
[Trait("Category", "Unit")]
public class ImportErrorClassifierTests
{
    private const int ObjectDoesNotExist = unchecked((int)0x80040217);
    private const int PrivilegeDenied = unchecked((int)0x80040220);
    private const int DuplicateKey = unchecked((int)0x80040237);
    private const int DuplicateRecordsFound = unchecked((int)0x80040333);
    private const int DuplicateRecordEntityKey = unchecked((int)0x80060892);
    private const int IsvAborted = unchecked((int)0x80040265);
    private const int InvalidArgument = unchecked((int)0x80040203);

    private const string PrivilegeMessage =
        "Principal user (Id=8f1e3c52-1b7a-4c1e-9a52-6f0d0c1b2a33, type=8, roleCount=1, privilegeCount=500, accessMode=0), " +
        "is missing prvReadDuplicateRule privilege (Id=0a1b2c3d-1111-2222-3333-444455556666) on OTC=4414 for entity 'duplicaterule'.";

    private static readonly Guid Id = Guid.Parse("6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e");

    private static string Classify(string message, int? code = null, string? pattern = null) =>
        ImportErrorClassifier.Classify(new MigrationError { Message = message, ErrorCode = code, Pattern = pattern });

    #region The examples in #2058

    [Fact]
    public void ImportStopMessage_NamingDuplicateRulePublication_IsNotADuplicateRecord()
    {
        var stop = "Import stopped after the records were written and before any deferred lookup, file upload, " +
                   "state or status change, duplicate rule publication or many-to-many association was applied: " +
                   "1 record(s) have a lookup that could not be resolved.";

        Classify(stop).Should().BeEmpty("no Dataverse code or phrase identifies it");
        Classify(stop, pattern: "UNRESOLVED_LOOKUP").Should().Be("UNRESOLVED_LOOKUP");
    }

    [Fact]
    public void PrivilegeError_NamingADuplicateRulePrivilege_IsPermissionDenied()
    {
        Classify(PrivilegeMessage).Should().Be("PERMISSION_DENIED");
        Classify(PrivilegeMessage, PrivilegeDenied).Should().Be("PERMISSION_DENIED");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ObjectDoesNotExist)]
    public void MissingRecordOfATableWhoseNameContainsTeam_IsAMissingReference(int? code)
    {
        Classify($"Entity 'teamtemplate' With Id = {Id} Does Not Exist", code).Should().Be("MISSING_REFERENCE");
    }

    [Fact]
    public void MissingRecordOfATableWhoseNameContainsSystemuser_IsNotAMissingUser()
    {
        Classify($"Entity 'systemuserprofiles' With Id = {Id} Does Not Exist").Should().Be("MISSING_REFERENCE");
        Classify($"teammembership With Id = {Id} Does Not Exist").Should().Be("MISSING_REFERENCE");
    }

    #endregion

    #region Classified by the Dataverse code, whatever the text

    [Theory]
    [InlineData(PrivilegeDenied, "PERMISSION_DENIED")]
    [InlineData(DuplicateKey, "DUPLICATE_RECORD")]
    [InlineData(DuplicateRecordsFound, "DUPLICATE_RECORD")]
    [InlineData(DuplicateRecordEntityKey, "DUPLICATE_RECORD")]
    public void ListedCode_DecidesThePattern_ForATextNotInEnglish(int code, string expected)
    {
        Classify("Un enregistrement avec ces valeurs existe déjà.", code).Should().Be(expected);
    }

    [Fact]
    public void DuplicateCode_WinsOverAPermissionWordInTheText()
    {
        Classify("A record with these values already exists; the privilege check passed.", DuplicateKey)
            .Should().Be("DUPLICATE_RECORD");
    }

    [Fact]
    public void ObjectDoesNotExistCode_WithATextThatNamesNoRecord_GetsNoPattern()
    {
        // The same code is returned for objects other than records, such as a solution name.
        Classify("The given solution unique name (contoso) is not valid", ObjectDoesNotExist).Should().BeEmpty();
    }

    [Fact]
    public void ObjectDoesNotExistCode_DoesNotLetTheTextReadAsAnotherPattern()
    {
        Classify("A record with these values already exists", ObjectDoesNotExist).Should().BeEmpty();
    }

    #endregion

    #region Existing categories keep their pattern

    [Theory]
    [InlineData("Entity 'systemuser' With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_USER")]
    [InlineData("systemuser With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_USER")]
    [InlineData("Entity 'team' With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_TEAM")]
    [InlineData("team With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_TEAM")]
    [InlineData("Entity 'contact' With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_REFERENCE")]
    [InlineData("account With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_REFERENCE")]
    [InlineData("account With Ids = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e, 7b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Do Not Exist", "MISSING_REFERENCE")]
    [InlineData("A record with these values already exists. A duplicate record cannot be created.", "DUPLICATE_RECORD")]
    [InlineData("A record with this key already exists", "DUPLICATE_RECORD")]
    [InlineData("A record that has the attribute values 42 already exists. The entity key k requires unique values.", "DUPLICATE_RECORD")]
    [InlineData("Cannot insert duplicate key.", "DUPLICATE_RECORD")]
    [InlineData("A record was not created or updated because a duplicate of the current record already exists.", "DUPLICATE_RECORD")]
    [InlineData("SecLib::CheckPrivilege failed. User: x, PrivilegeName: prvCreateAccount", "PERMISSION_DENIED")]
    [InlineData("Connection pool exhausted after 30s", "POOL_EXHAUSTION")]
    [InlineData("PPDS.Dataverse.Pooling.PoolExhaustedException: no connection", "POOL_EXHAUSTION")]
    [InlineData("CreateMultiple is not enabled on the entity msdyn_x", "BULK_NOT_SUPPORTED")]
    [InlineData("UpsertMultiple is not supported for this table", "BULK_NOT_SUPPORTED")]
    public void TextWithoutAListedCode_KeepsItsPattern(string message, string expected)
    {
        Classify(message).Should().Be(expected);
        Classify(message, -1).Should().Be(expected, "-1 is the code of an error that carried none");
    }

    [Theory]
    [InlineData("Entity 'systemuser' With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_USER")]
    [InlineData("Entity 'team' With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_TEAM")]
    [InlineData("Entity 'contact' With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_REFERENCE")]
    [InlineData("account With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist", "MISSING_REFERENCE")]
    public void DoesNotExist_WithTheObjectDoesNotExistCode_KeepsItsPattern(string message, string expected)
    {
        Classify(message, ObjectDoesNotExist).Should().Be(expected);
    }

    [Fact]
    public void AccessCheckFailure_WithoutAPrivilegeWord_IsPermissionDenied()
    {
        // Not recognised before: the message names neither a privilege nor a permission.
        Classify("SecLib::AccessCheckEx failed. Returned hr = -2147187962, ObjectID: x").Should().Be("PERMISSION_DENIED");
    }

    [Fact]
    public void AssignedPattern_WinsOverCodeAndText()
    {
        Classify(PrivilegeMessage, PrivilegeDenied, pattern: "MISSING_RECORD").Should().Be("MISSING_RECORD");
    }

    #endregion

    [Fact]
    public void ConflictingFaultPhrases_WithoutCode_GiveNoPattern()
    {
        Classify(PrivilegeMessage + " Cannot insert duplicate key").Should().BeEmpty();
        Classify($"contact With Id = {Id} Does Not Exist. account With Id = {Id} Does Not Exist").Should().BeEmpty();
    }

    [Fact]
    public void ConflictingSpecificFaults_DoNotSuggestRepairsOrAssignAnUpdateTarget()
    {
        var missing = $"contact With Id = {Id} Does Not Exist";
        Classify(missing, DuplicateKey).Should().BeEmpty();
        Classify("Cannot insert duplicate key", PrivilegeDenied).Should().BeEmpty();
        Classify(PrivilegeMessage, DuplicateRecordEntityKey).Should().BeEmpty();
        var ambiguous = missing + ". Cannot insert duplicate key";
        Classify(ambiguous, ObjectDoesNotExist).Should().BeEmpty();
        ImportErrorClassifier.MissingRecordPatternFor(
            null, ambiguous, "contact", Id, new HashSet<Guid> { Id }).Should().BeNull();
    }

    #region Not recognised: no label

    [Theory]
    [InlineData("")]
    [InlineData("Bulk operation failed for this record")]
    [InlineData("The duplicate detection job is still running")]
    [InlineData("The record already exists in the queue")]
    [InlineData("Generic SQL error.")]
    public void UnrecognisedError_GetsNoPattern(string message)
    {
        Classify(message).Should().BeEmpty();
        Classify(message, 400).Should().BeEmpty("an elastic table's per-record status code is not a Dataverse fault code");
    }

    // Single words no longer decide PERMISSION_DENIED or REQUIRED_FIELD (review of #2149).
    [Theory]
    [InlineData("Access denied", null)]
    [InlineData("You do not have permission to update this record", null)]
    [InlineData("Required field 'lastname' is missing", null)]
    [InlineData("The required field mapping is missing for this queue", null)]
    [InlineData("You need permission from your manager to close this opportunity.", IsvAborted)]
    [InlineData("Only users with elevated privileges may change the status.", IsvAborted)]
    [InlineData("'roleprivileges' entity doesn't contain attribute with Name = 'privilegedepthmask'", InvalidArgument)]
    public void WordsAlone_GiveNoPattern(string message, int? code)
    {
        Classify(message, code).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Entity 'account' With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist")]
    [InlineData("A record with these values already exists")]
    [InlineData("Principal user (Id=x), is missing prvCreateAccount privilege")]
    public void AnotherDataverseCode_TheTextIsNotRead(string message)
    {
        // A plug-in's own message with IsvAborted says what the plug-in decided, not what the words suggest.
        Classify(message, IsvAborted).Should().BeEmpty();
        Classify(message).Should().NotBeEmpty("the same text without a Dataverse code is recognised");
    }

    #endregion

    #region Update of a record that does not exist (#2129)

    [Fact]
    public void MissingRecordPatternFor_ThisRecord_IsMissingRecord()
    {
        var sent = new HashSet<Guid> { Id };

        ImportErrorClassifier.MissingRecordPatternFor(
            ObjectDoesNotExist, $"Entity 'contact' With Id = {Id} Does Not Exist", "contact", Id, sent).Should().Be("MISSING_RECORD");
        ImportErrorClassifier.MissingRecordPatternFor(
            -1, $"contact With Id = {Id} Does Not Exist", "contact", Id, sent).Should().Be("MISSING_RECORD");
    }

    [Fact]
    public void MissingRecordPatternFor_AnotherRecordOfTheBatch_IsMissingRecordInBatch()
    {
        var other = Guid.NewGuid();
        var sent = new HashSet<Guid> { Id, other };

        ImportErrorClassifier.MissingRecordPatternFor(
            ObjectDoesNotExist, $"Entity 'contact' With Id = {Id} Does Not Exist", "contact", other, sent)
            .Should().Be("MISSING_RECORD_IN_BATCH");
    }

    [Fact]
    public void MissingRecordPatternFor_AnotherTableARecordNotSentOrAnotherCode_IsNull()
    {
        var sent = new HashSet<Guid> { Id };

        ImportErrorClassifier.MissingRecordPatternFor(
            ObjectDoesNotExist, $"Entity 'account' With Id = {Id} Does Not Exist", "contact", Id, sent).Should().BeNull();
        ImportErrorClassifier.MissingRecordPatternFor(
            ObjectDoesNotExist, $"Entity 'contact' With Id = {Guid.NewGuid()} Does Not Exist", "contact", Id, sent).Should().BeNull();
        ImportErrorClassifier.MissingRecordPatternFor(
            PrivilegeDenied, $"Entity 'contact' With Id = {Id} Does Not Exist", "contact", Id, sent).Should().BeNull();
        ImportErrorClassifier.MissingRecordPatternFor(
            IsvAborted, $"Entity 'contact' With Id = {Id} Does Not Exist", "contact", Id, sent).Should().BeNull();
    }

    #endregion
}
