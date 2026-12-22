using System.Globalization;
using System.ServiceModel;
using System.Text.Json.Nodes;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Metadata.Authoring;
using Xunit;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>
/// #2272 and #2247: Dataverse ignores the required level in an organization service update, and resets the level of a file
/// column in every one. An update that changes the level, or any setting of a file column, therefore goes through the Web
/// API: the whole definition is read, the given settings are changed in it, and it is put back in one request.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Issue", "2272")]
public sealed class ColumnRequiredLevelWebApiTests
{
    private static readonly string[] ReadGetPutConfirm =
        ["RetrieveAttribute", FakeColumnEnvironment.WebGet, FakeColumnEnvironment.WebPut, "RetrieveAttribute"];

    [Theory]
    [InlineData("Required", "ApplicationRequired")]
    [InlineData(" required ", "ApplicationRequired")]
    [InlineData("none", "None")]
    [InlineData("SystemRequired", "SystemRequired")]
    public async Task ChangedLevel_IsPutInTheDefinitionAndReadBack(string text, string expected)
    {
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.Recommended), Text(Enum.Parse<AttributeRequiredLevel>(expected)));
        env.Definition = """
            { "@odata.context": "x", "LogicalName": "new_thing", "MaxLength": 100, "IsSecured": true,
              "RequiredLevel": { "Value": "Recommended", "CanBeChanged": true, "ManagedPropertyLogicalName": "canmodifyrequirementlevelsettings" },
              "DisplayName": { "LocalizedLabels": [ { "Label": "Thing", "LanguageCode": 1033 }, { "Label": "Chose", "LanguageCode": 1036 } ] } }
            """;

        await env.Service.UpdateColumnAsync(Update(r => r.RequiredLevel = text));

        Assert.Equal(ReadGetPutConfirm, env.Requests.Select(r => r.RequestName));
        var expectedBody = JsonNode.Parse(env.Definition)!;
        expectedBody["RequiredLevel"]!["Value"] = expected;
        var put = env.SinglePut();
        Assert.True(JsonNode.DeepEquals(expectedBody, put.Json), "Only the level may differ from the definition that was read.");
        Assert.Equal("EntityDefinitions(LogicalName='new_table')/Attributes(LogicalName='new_thing')/Microsoft.Dynamics.CRM.StringAttributeMetadata", put.Path);
        Assert.Equal("true", put.Headers["MSCRM.MergeLabels"]);
        Assert.Equal("SyntheticSolution", put.Headers["MSCRM.SolutionUniqueName"]);
        var get = env.WebRequests[0];
        Assert.Equal((put.Path, null, "Strong"), (get.Path, get.Body, get.Headers["Consistency"]));
        Assert.True(Assert.IsType<RetrieveAttributeRequest>(env.Requests[^1]).RetrieveAsIfPublished);
    }

    [Fact]
    public async Task UnchangedLevel_UsesTheOrganizationServiceAndSendsNoLevel()
    {
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.Recommended), Text(AttributeRequiredLevel.Recommended));

        await env.Service.UpdateColumnAsync(Update(r => { r.RequiredLevel = "recommended"; r.IsAuditEnabled = true; }));

        Assert.Empty(env.WebRequests);
        Assert.Null(env.SingleUpdate().RequiredLevel);
        Assert.True(env.SingleUpdate().IsAuditEnabled!.Value);
    }

    [Theory]
    [InlineData(AttributeRequiredLevel.None)]
    [InlineData(AttributeRequiredLevel.Recommended)]
    [InlineData(AttributeRequiredLevel.ApplicationRequired)]
    public async Task FileColumn_KeepsItsLevelWhenAnotherSettingIsUpdated(AttributeRequiredLevel level)
    {
        var after = FileColumn(level);
        after.Description = new Label("Revised", 1033);
        var env = new FakeColumnEnvironment(FileColumn(level), after);

        await env.Service.UpdateColumnAsync(Update(r => { r.Description = "Revised"; r.IsAuditEnabled = true; }));

        Assert.DoesNotContain(env.Requests, r => r is UpdateAttributeRequest);
        var body = env.SinglePut().Json;
        Assert.Equal(level.ToString(), (string?)body["RequiredLevel"]!["Value"]);
        Assert.True((bool)body["IsAuditEnabled"]!["Value"]!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "LocalizedLabels": [ { "Label": "Revised", "LanguageCode": 1033 } ] }"""), body["Description"]));
        Assert.EndsWith("/Microsoft.Dynamics.CRM.FileAttributeMetadata", env.SinglePut().Path);
    }

    [Fact]
    public async Task FileColumn_WhoseLevelIsLostAnyway_IsNotReportedAsUpdated()
    {
        var env = new FakeColumnEnvironment(FileColumn(AttributeRequiredLevel.Recommended), FileColumn(AttributeRequiredLevel.None));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r => { r.IsAuditEnabled = true; r.Publish = true; })));

        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, ex.ErrorCode);
        Assert.Contains("The previous required level", ex.UserMessage);
        Assert.Contains("was Recommended. Dataverse has None", ex.UserMessage);
        Assert.DoesNotContain(env.Requests, r => r.RequestName == "PublishXml");
    }

    /// <summary>Column type, settings given, and the settings the definition must then hold.</summary>
    public static TheoryData<string, Action<UpdateColumnRequest>, string> SettingsPerType() => new()
    {
        { "String", r => { r.MaxLength = 50; r.Format = "email"; r.AutoNumberFormat = "X-{SEQNUM:4}"; },
            """{ "MaxLength": 50, "FormatName": { "Value": "Email" }, "AutoNumberFormat": "X-{SEQNUM:4}" }""" },
        { "Memo", r => r.MaxLength = 500, """{ "MaxLength": 500 }""" },
        { "Integer", r => { r.MinValue = -5; r.MaxValue = 2000000000; r.Format = "duration"; }, """{ "MinValue": -5, "MaxValue": 2000000000, "Format": "Duration" }""" },
        { "Decimal", r => { r.MinValue = -1000.5; r.MaxValue = 1000000.25; r.Precision = 3; }, """{ "MinValue": -1000.5, "MaxValue": 1000000.25, "Precision": 3 }""" },
        { "Double", r => { r.MinValue = -1000.5; r.MaxValue = 1000000.25; r.Precision = 3; }, """{ "MinValue": -1000.5, "MaxValue": 1000000.25, "Precision": 3 }""" },
        { "Money", r => { r.MinValue = 0; r.MaxValue = 1000000.25; r.Precision = 2; }, """{ "MinValue": 0, "MaxValue": 1000000.25, "Precision": 2 }""" },
        { "DateTime", r => r.Format = "dateonly", """{ "Format": "DateOnly" }""" },
        { "Boolean", r => { r.IsAuditEnabled = false; r.IsSecured = true; r.IsValidForAdvancedFind = false; },
            """{ "IsAuditEnabled": { "Value": false }, "IsSecured": true, "IsValidForAdvancedFind": { "Value": false } }""" },
    };

    [Theory]
    [MemberData(nameof(SettingsPerType))]
    public async Task SettingsGivenWithALevel_ArePutInTheSameRequest(string type, Action<UpdateColumnRequest> set, string expected)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var env = new FakeColumnEnvironment(Column(type, AttributeRequiredLevel.None), Column(type, AttributeRequiredLevel.ApplicationRequired));
            var wanted = JsonNode.Parse(env.Definition)!.AsObject();
            wanted["RequiredLevel"]!["Value"] = "ApplicationRequired";
            foreach (var (name, value) in JsonNode.Parse(expected)!.AsObject())
                wanted[name] = value?.DeepClone();

            await env.Service.UpdateColumnAsync(Update(r => { r.RequiredLevel = "Required"; set(r); }));

            Assert.DoesNotContain(env.Requests, r => r is UpdateAttributeRequest);
            Assert.True(JsonNode.DeepEquals(wanted, env.SinglePut().Json), env.SinglePut().Body);
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Revised")]
    public async Task LevelDataverseDidNotStore_IsReportedBeforePublish(string? description)
    {
        // Seen for big integer and image columns: the request succeeds and the level stays.
        var after = Text(AttributeRequiredLevel.Recommended);
        if (description != null) after.Description = new Label(description, 1033);
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.Recommended), after);

        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r =>
        {
            r.RequiredLevel = "Required";
            r.Description = description;
            r.Publish = true;
        })));

        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, ex.ErrorCode);
        Assert.Contains("The requested required level", ex.UserMessage);
        Assert.Contains("was ApplicationRequired. Dataverse has Recommended", ex.UserMessage);
        Assert.Contains("Nothing was published", ex.UserMessage);
        Assert.Equal(ReadGetPutConfirm, env.Requests.Select(r => r.RequestName));
    }

    [Fact]
    public async Task ReadBackWithoutMetadata_ReportsAnUnconfirmedWriteBeforePublish()
    {
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.None));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r => { r.RequiredLevel = "Required"; r.Publish = true; })));

        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, ex.ErrorCode);
        Assert.Contains("required level could not be confirmed", ex.UserMessage);
        Assert.Contains("Publication (--publish) was not attempted", ex.UserMessage);
        Assert.Equal(ReadGetPutConfirm, env.Requests.Select(r => r.RequestName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "RequiredLevel": { "Value": "None" } }""")]
    [InlineData("""{ "LogicalName": "new_other", "RequiredLevel": { "Value": "None" } }""")]
    [InlineData("""{ "LogicalName": "new_thing" }""")]
    [InlineData("""{ "LogicalName": "new_thing", "RequiredLevel": null }""")]
    public async Task AnswerThatIsNotThisColumnsDefinition_IsNeverPutBack(string definition)
    {
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.None)) { Definition = definition };

        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r => r.RequiredLevel = "Required")));

        Assert.Equal(MetadataErrorCodes.SdkOperationFailed, ex.ErrorCode);
        Assert.Contains("Nothing was changed", ex.UserMessage);
        Assert.Equal(HttpMethod.Get, Assert.Single(env.WebRequests).Method);
    }

    [Fact]
    public async Task RefusedDefinitionRead_WritesNothingAndSaysSo()
    {
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.None));
        env.WebFaults[FakeColumnEnvironment.WebGet] = Fault("SENTINEL");

        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r => r.RequiredLevel = "Required")));

        Assert.Contains("Nothing was changed", ex.UserMessage);
        Assert.DoesNotContain("SENTINEL", ex.UserMessage);
        Assert.Equal(HttpMethod.Get, Assert.Single(env.WebRequests).Method);
    }

    [Fact]
    public async Task RefusedPut_IsAFailureLikeARefusedSdkUpdate_AndIsNotReadBack()
    {
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.None), Text(AttributeRequiredLevel.ApplicationRequired));
        var fault = Fault("refused");
        env.WebFaults[FakeColumnEnvironment.WebPut] = fault;

        var ex = await Assert.ThrowsAsync<FaultException<OrganizationServiceFault>>(
            () => env.Service.UpdateColumnAsync(Update(r => { r.RequiredLevel = "Required"; r.Publish = true; })));

        Assert.Same(fault, ex);
        Assert.Equal(ReadGetPutConfirm[..3], env.Requests.Select(r => r.RequestName));
    }

    public static TheoryData<Exception, string, string> UnansweredPuts() => new()
    {
        { new TimeoutException("SENTINEL"), "timed out", MetadataErrorCodes.WriteNotConfirmed },
        { new HttpRequestException("SENTINEL", null, System.Net.HttpStatusCode.BadGateway), "failed without an answer", MetadataErrorCodes.WriteNotConfirmed },
        { new HttpRequestException("SENTINEL", null, System.Net.HttpStatusCode.RequestTimeout), "failed without an answer", MetadataErrorCodes.WriteNotConfirmed },
        { new HttpRequestException("SENTINEL"), "failed without an answer", MetadataErrorCodes.WriteNotConfirmed },
        { new OperationCanceledException("SENTINEL"), "was cancelled", MetadataErrorCodes.WriteNotConfirmed },
    };

    [Theory]
    [MemberData(nameof(UnansweredPuts))]
    public async Task PutWithoutAnAnswer_SaysTheColumnMayHaveChanged(Exception failure, string what, string code)
    {
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.None));
        env.WebFaults[FakeColumnEnvironment.WebPut] = failure;

        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r => { r.RequiredLevel = "Required"; r.Publish = true; })));

        Assert.Equal(code, ex.ErrorCode);
        Assert.Contains(what, ex.UserMessage);
        Assert.Contains("may already have changed", ex.UserMessage);
        Assert.DoesNotContain("SENTINEL", ex.UserMessage);
        Assert.Equal(ReadGetPutConfirm[..3], env.Requests.Select(r => r.RequestName));
    }

    [Fact]
    public async Task ReadThatTimedOut_IsATimeoutAndChangedNothing()
    {
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.None));
        env.WebFaults[FakeColumnEnvironment.WebGet] = new TimeoutException("SENTINEL");

        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r => r.RequiredLevel = "Required")));

        Assert.Equal(ErrorCodes.Connection.Timeout, ex.ErrorCode);
        Assert.Contains("Nothing was changed", ex.UserMessage);
    }

    [Fact]
    public async Task PutRefusedByAGateway_NamesTheStatusAndChangedNothing()
    {
        var env = new FakeColumnEnvironment(Text(AttributeRequiredLevel.None));
        env.WebFaults[FakeColumnEnvironment.WebPut] = new HttpRequestException("SENTINEL", null, System.Net.HttpStatusCode.Forbidden);

        var ex = await Assert.ThrowsAnyAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r => r.RequiredLevel = "Required")));

        Assert.Equal(ErrorCodes.Auth.InsufficientPermissions, ex.ErrorCode);
        Assert.Contains("403", ex.UserMessage);
        Assert.Contains("Nothing was changed", ex.UserMessage);
    }

    private static FaultException<OrganizationServiceFault> Fault(string message)
        => new(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80060888), Message = message }, new FaultReason(message));

    private static UpdateColumnRequest Update(Action<UpdateColumnRequest> set)
    {
        var request = new UpdateColumnRequest { SolutionUniqueName = "SyntheticSolution", EntityLogicalName = "new_table", ColumnLogicalName = "new_thing" };
        set(request);
        return request;
    }

    private static AttributeMetadata Text(AttributeRequiredLevel level) => Column("String", level);

    private static AttributeMetadata FileColumn(AttributeRequiredLevel level) => Column("File", level);

    private static AttributeMetadata Column(string type, AttributeRequiredLevel level)
    {
        AttributeMetadata column = type switch
        {
            "String" => new StringAttributeMetadata(),
            "Memo" => new MemoAttributeMetadata(),
            "Integer" => new IntegerAttributeMetadata(),
            "Decimal" => new DecimalAttributeMetadata(),
            "Double" => new DoubleAttributeMetadata(),
            "Money" => new MoneyAttributeMetadata(),
            "DateTime" => new DateTimeAttributeMetadata(),
            "Boolean" => new BooleanAttributeMetadata(),
            "File" => new FileAttributeMetadata(),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        column.LogicalName = "new_thing";
        column.SchemaName = "new_Thing";
        column.RequiredLevel = new AttributeRequiredLevelManagedProperty(level);
        return column;
    }
}
