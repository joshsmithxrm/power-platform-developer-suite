using System.ServiceModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.DependencyInjection;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.Infrastructure.Safety.Fakes;
using PPDS.Dataverse.Metadata.Authoring;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// #2418, #2420: a refusal reached the panels as "Internal error in ... CorrelationId: ...", with the reason only in
/// the daemon log.
/// </summary>
[Trait("Category", "Unit")]
public class DaemonRefusalReasonTests
{
    private const string Id = "7d1a2b3c-0000-4000-8000-00000000abcd";

    private static async Task<RpcException> Refuse(Exception ex, FakeLogger<RpcMethodHandler>? log = null)
    {
        await using var auth = new ServiceCollection().AddAuthServices().BuildServiceProvider();
        using var handler = new RpcMethodHandler(Mock.Of<IDaemonConnectionPoolManager>(), auth, log);
        var thrown = await Assert.ThrowsAsync<RpcException>(() => handler.SafeExecuteAsync<int>("metadata/createTable", () => throw ex));
        Assert.Equal(thrown.Message, Assert.IsType<RpcErrorData>(thrown.ErrorData).Message);
        return thrown;
    }

    private static FaultException<OrganizationServiceFault> Fault(string text, int code = unchecked((int)0x80044363))
        => new(new OrganizationServiceFault { ErrorCode = code, Message = text }, new FaultReason(text));

    [Fact]
    public async Task ARefusalByDataverse_ShowsItsReason()
    {
        var thrown = await Refuse(Fault("The schema name new_thing for type Entity is not unique."));

        Assert.Equal(ErrorCodes.External.DataverseRefused, thrown.StructuredErrorCode);
        Assert.Equal("Dataverse refused the request: The schema name new_thing for type Entity is not unique.", thrown.Message);
    }

    /// <summary>#2155: the user must read that another account signed in, not "Internal error".</summary>
    [Theory]
    [InlineData(ErrorCodes.Auth.WrongAccount)]
    [InlineData(ErrorCodes.Auth.InteractiveSignInBlocked)]
    [InlineData(ErrorCodes.Auth.TokenCacheUnavailable)]
    [InlineData(ErrorCodes.Auth.SignInTimedOut)]
    [InlineData(ErrorCodes.Operation.Cancelled)]
    public async Task ASignInThatPpdsRefused_SaysWhy(string code)
    {
        var refusal = new AuthenticationException("What to do.", code);

        foreach (var failure in new Exception[]
        {
            refusal, new InvalidOperationException("C:\\private\\path", refusal),
            new PpdsException(ErrorCodes.Operation.Internal, "The list could not be read.", refusal)
        })
        {
            var thrown = await Refuse(failure);
            Assert.Equal((code, "What to do."), (thrown.StructuredErrorCode, thrown.Message));
        }
    }

    /// <summary>The user reads both names. The log keeps what happened, without them.</summary>
    [Fact]
    public async Task TheLog_DoesNotNameTheUsersOfAWrongAccount()
    {
        var log = new FakeLogger<RpcMethodHandler>();
        var refusal = new AuthenticationException("You signed in as 'a@example.test', but the profile is for 'b@example.test'.", ErrorCodes.Auth.WrongAccount);

        await Refuse(new PpdsException(ErrorCodes.Operation.Internal, "It is saved but not published.", refusal), log);

        var entry = Assert.Single(log.Entries, e => e.Message.Contains(ErrorCodes.Auth.WrongAccount));
        Assert.Contains("It is saved but not published.", entry.Message);
        Assert.DoesNotContain("example.test", entry.Message + entry.Exception);
    }

    // As Dataverse answered in a live run.
    [Fact]
    public async Task TheServersStackTrace_IsLeftOut()
    {
        var thrown = await Refuse(Fault("The schema name new_thing for type Entity is not unique. Look at the form.\r\n" +
            "   at Microsoft.Crm.Metadata.SchemaNameValidator.ValidateSchemaNameIsUnique(String metadataEntityName)\r\n" +
            "   at Microsoft.Crm.Metadata.EntityService.<>c__DisplayClass129_0.<CreateInternal>b__0()"));

        Assert.Equal("Dataverse refused the request: The schema name new_thing for type Entity is not unique. Look at the form.", thrown.Message);
    }

    [Fact]
    public async Task ARefusalInsideAnotherException_ShowsOnlyDataversesReason()
    {
        var thrown = await Refuse(new InvalidOperationException("C:\\private\\path", Fault("Not unique.")));

        Assert.Equal("Dataverse refused the request: Not unique.", thrown.Message);
    }

    // Dataverse's real wording. Its ids are those of the user, the business unit and the privilege.
    [Theory]
    [InlineData(unchecked((int)0x80040220))]
    [InlineData(unchecked((int)0x80042f09))]
    public async Task AMissingPrivilege_IsNamed_WithoutIds(int code)
    {
        var thrown = await Refuse(Fault($"Principal user (Id={Id}, type=8, roleCount=1, privilegeCount=20, accessMode=0, businessUnitId={Id}), " +
            $"is missing prvReadEntityDataProvider privilege (Id={Id}) on OTC=78 for entity 'entitydataprovider' (LocalizedName='Data Provider'). context.Caller={Id}.", code));

        Assert.Equal(ErrorCodes.External.MissingPrivilege, thrown.StructuredErrorCode);
        Assert.Equal("The signed-in user is missing the Dataverse privilege prvReadEntityDataProvider for the table 'entitydataprovider'. " +
            "An administrator can add it to one of the user's security roles.", thrown.Message);
    }

    [Fact]
    public async Task AMissingPrivilegeWithoutAName_KeepsDataversesText_WithoutIds()
    {
        var thrown = await Refuse(Fault($"SecLib::AccessCheckEx failed. ObjectID: {Id}, OwnerId: {{{Id}}}, AccessRights: WriteAccess", unchecked((int)0x80040220)));

        Assert.Equal(ErrorCodes.External.MissingPrivilege, thrown.StructuredErrorCode);
        Assert.Equal("Dataverse refused the request: SecLib::AccessCheckEx failed. ObjectID: (id), OwnerId: (id), AccessRights: WriteAccess", thrown.Message);
    }

    [Fact]
    public async Task Secrets_AndTheRestOfAVeryLongText_AreLeftOut()
    {
        var thrown = await Refuse(Fault("Plug-in failed: ClientSecret=hunter2; " + new string('x', 5000)));

        Assert.DoesNotContain("hunter2", thrown.Message);
        Assert.EndsWith("x (cut off)", thrown.Message);
        Assert.True(thrown.Message.Length < 2100);
    }

    // A plug-in can write any text. The first search took 24 seconds on 125,000 line breaks.
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\n ")]
    [InlineData("\n   at ")]
    [InlineData(" is missing prvReadThing privilege")]
    [InlineData("for entity 'x")]
    [InlineData("0123abcd-")]
    public async Task ALongText_IsReadQuickly(string repeated)
    {
        var fault = Fault("Refused." + string.Concat(Enumerable.Repeat(repeated, 250_000)));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Refuse(fault);
        await Refuse(new PpdsException(ErrorCodes.Operation.NotFound, "Not found.", fault));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"It took {watch.Elapsed}.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("\r\n   at Microsoft.Crm.Upload.Run(String name)")]
    public async Task ARefusalWithoutAReason_ShowsTheErrorCode(string text)
        => Assert.Equal("Dataverse refused the request and gave no reason (error 0x80044363).", (await Refuse(Fault(text))).Message);

    [Fact]
    public async Task ARefusalByPpds_KeepsItsCodeAndMessage()
    {
        var thrown = await Refuse(new PpdsException(ErrorCodes.Operation.NotFound, "Connection reference 'new_ref' not found.",
            new InvalidOperationException("C:\\private\\path")));

        Assert.Equal(ErrorCodes.Operation.NotFound, thrown.StructuredErrorCode);
        Assert.Equal("Connection reference 'new_ref' not found.", thrown.Message);
    }

    [Fact]
    public async Task ARefusalByPpds_AddsDataversesReason_Once()
    {
        const string reason = "Could not find an attribute new_gone with id (id)";
        var fault = Fault($"Could not find an attribute new_gone with id {Id}");
        var added = await Refuse(new PpdsException(MetadataErrorCodes.SdkOperationFailed, "Could not inspect deletion metadata or dependencies.", fault));
        var had = await Refuse(new PpdsException(MetadataErrorCodes.SdkOperationFailed, "Failed: " + fault.Message, fault));

        Assert.Equal(MetadataErrorCodes.SdkOperationFailed, added.StructuredErrorCode);
        Assert.Equal("Could not inspect deletion metadata or dependencies. Dataverse refused the request: " + reason, added.Message);
        Assert.Equal("Failed: " + reason, had.Message);
        Assert.Equal("Failed: " + reason, (await Refuse(new PpdsException(MetadataErrorCodes.SdkOperationFailed, "Failed: " + reason, fault))).Message);
    }

    [Fact]
    public async Task ATextThatIsOnlyInTheDetail_IsShown()
        => Assert.Equal("Dataverse refused the request: Not unique.",
            (await Refuse(new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { Message = "Not unique." }))).Message);

    [Fact]
    public async Task ANotFoundByPpds_IsNotRepeatedInDataversesWords()
    {
        var fault = Fault($"webresource With Id = {Id} Does Not Exist");

        Assert.Equal("Web resource 'a.js' was not found.",
            (await Refuse(new PpdsException(ErrorCodes.Operation.NotFound, "Web resource 'a.js' was not found.", fault))).Message);
    }

    [Theory]
    [InlineData(0, "Deletion is blocked by 0 component(s) across 0 dependency row(s).")]
    [InlineData(2, "Deletion is blocked by 2 component(s) across 2 dependency row(s). In use by: Form 1, Form 2.")]
    [InlineData(6, "Deletion is blocked by 6 component(s) across 6 dependency row(s). In use by: Form 1, Form 2, Form 3, Form 4, Form 5, and 1 more.")]
    public async Task ABlockedDeletion_NamesWhatBlocksIt(int blockers, string expected)
    {
        var preview = new MetadataDeletePreviewResult
        {
            Status = "blocked",
            BlockingComponents = Enumerable.Range(1, blockers)
                .Select(n => new MetadataDeleteDependency { ObjectId = Guid.NewGuid(), ComponentType = 60, Name = $"Form {n}" }).ToArray()
        };

        var thrown = await Refuse(preview.Refusal());

        Assert.Equal(MetadataErrorCodes.DependencyConflict, thrown.StructuredErrorCode);
        Assert.Equal(expected, thrown.Message);
    }
}
