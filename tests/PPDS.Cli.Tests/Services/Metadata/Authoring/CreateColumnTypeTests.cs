using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

[Trait("Category", "Unit")]
public class CreateColumnTypeTests
{
    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IPooledClient> _client = new();
    private readonly SchemaValidator _validator = new();
    private readonly DataverseMetadataAuthoringService _service;

    public CreateColumnTypeTests()
    {
        _pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);

        // Default ExecuteAsync to return a valid response (prevents NRE from await null)
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrganizationResponse());
        // The label read-back after the create is answered from the create request itself.
        LabelWriteStore.Attach(_client);

        SetupPublisherPrefixQuery("new");

        _service = new DataverseMetadataAuthoringService(_pool.Object, _validator, new InactiveFakeShakedownGuard(), baseLanguage: new FixedOrganizationBaseLanguage(1033));
    }

    private void SetupPublisherPrefixQuery(string prefix)
    {
        var publisherId = Guid.NewGuid();

        var solutionEntity = new Entity("solution")
        {
            ["publisherid"] = new EntityReference("publisher", publisherId)
        };
        var solutionCollection = new EntityCollection(new System.Collections.Generic.List<Entity> { solutionEntity });

        var publisherEntity = new Entity("publisher")
        {
            ["customizationprefix"] = prefix,
            ["customizationoptionvalueprefix"] = 71898
        };
        var publisherCollection = new EntityCollection(new System.Collections.Generic.List<Entity> { publisherEntity });

        _client.SetupSequence(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(solutionCollection)
            .ReturnsAsync(publisherCollection)
            .ReturnsAsync(solutionCollection)
            .ReturnsAsync(publisherCollection);
    }

    private CreateColumnRequest MakeRequest(SchemaColumnType columnType) => new()
    {
        SolutionUniqueName = "TestSolution",
        EntityLogicalName = "account",
        SchemaName = "new_TestField",
        DisplayName = "Test Field",
        ColumnType = columnType
    };

    private async Task<CreateAttributeRequest> CaptureCreateAttributeRequest(CreateColumnRequest request)
    {
        CreateAttributeRequest? captured = null;

        var response = new CreateAttributeResponse();
        response.Results["AttributeId"] = Guid.NewGuid();

        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is CreateAttributeRequest), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((req, _) => captured = (CreateAttributeRequest)req)
            .ReturnsAsync(response);

        await _service.CreateColumnAsync(request);

        captured.Should().NotBeNull("SDK request should have been captured");
        return captured!;
    }

    [Fact]
    public async Task String_CreatesStringAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.String);
        request.MaxLength = 250;
        request.Format = "Email";

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<StringAttributeMetadata>().Subject;
        attr.MaxLength.Should().Be(250);
        attr.FormatName.Should().Be(StringFormatName.Email);
    }

    [Fact]
    public async Task String_DefaultMaxLength100()
    {
        var request = MakeRequest(SchemaColumnType.String);

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<StringAttributeMetadata>().Subject;
        attr.MaxLength.Should().Be(100);
    }

    [Fact]
    public async Task Memo_CreatesMemoAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.Memo);
        request.MaxLength = 5000;

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<MemoAttributeMetadata>().Subject;
        attr.MaxLength.Should().Be(5000);
    }

    [Fact]
    public async Task Integer_CreatesIntegerAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.Integer);
        request.MinValue = 0;
        request.MaxValue = 1000;

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<IntegerAttributeMetadata>().Subject;
        attr.MinValue.Should().Be(0);
        attr.MaxValue.Should().Be(1000);
    }

    [Fact]
    public async Task BigInt_CreatesBigIntAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.BigInt);

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        sdkRequest.Attribute.Should().BeOfType<BigIntAttributeMetadata>();
    }

    [Fact]
    public async Task Decimal_CreatesDecimalAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.Decimal);
        request.MinValue = 0;
        request.MaxValue = 999.99;
        request.Precision = 2;

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<DecimalAttributeMetadata>().Subject;
        attr.MinValue.Should().Be(0m);
        attr.MaxValue.Should().Be(999.99m);
        attr.Precision.Should().Be(2);
    }

    [Fact]
    public async Task Double_CreatesDoubleAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.Double);
        request.MinValue = -100.5;
        request.MaxValue = 100.5;
        request.Precision = 3;

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<DoubleAttributeMetadata>().Subject;
        attr.MinValue.Should().Be(-100.5);
        attr.MaxValue.Should().Be(100.5);
        attr.Precision.Should().Be(3);
    }

    [Fact]
    public async Task Money_CreatesMoneyAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.Money);
        request.MinValue = 0;
        request.MaxValue = 1000000;
        request.Precision = 2;

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<MoneyAttributeMetadata>().Subject;
        attr.MinValue.Should().Be(0);
        attr.MaxValue.Should().Be(1000000);
        attr.Precision.Should().Be(2);
    }

    [Fact]
    public async Task Boolean_CreatesBooleanAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.Boolean);
        request.TrueLabel = "Active";
        request.FalseLabel = "Inactive";
        request.DefaultValue = 1;

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<BooleanAttributeMetadata>().Subject;
        attr.OptionSet.Should().NotBeNull();
        attr.OptionSet!.TrueOption!.Label.LocalizedLabels.Should().ContainSingle()
            .Which.Label.Should().Be("Active");
        attr.OptionSet.FalseOption!.Label.LocalizedLabels.Should().ContainSingle()
            .Which.Label.Should().Be("Inactive");
        attr.DefaultValue.Should().BeTrue();
    }

    [Fact]
    public async Task DateTime_CreatesDateTimeAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.DateTime);
        request.DateTimeBehavior = "DateOnly";
        request.Format = "DateOnly";

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<DateTimeAttributeMetadata>().Subject;
        attr.DateTimeBehavior.Should().Be(Microsoft.Xrm.Sdk.Metadata.DateTimeBehavior.DateOnly);
        attr.Format.Should().Be(DateTimeFormat.DateOnly);
    }

    [Theory]
    [InlineData(null, "UserLocal")]
    [InlineData("userlocal", "UserLocal")]
    [InlineData("dateonly", "DateOnly")]
    [InlineData(" TimeZoneIndependent ", "TimeZoneIndependent")]
    public async Task DateTime_ABehaviorName_IsSent(string? text, string expected)
    {
        var request = MakeRequest(SchemaColumnType.DateTime);
        request.DateTimeBehavior = text;

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        sdkRequest.Attribute.Should().BeOfType<DateTimeAttributeMetadata>().Subject.DateTimeBehavior!.Value.Should().Be(expected);
    }

    [Fact]
    public async Task DateTime_DateOnlyBehavior_ForcesDateOnlyFormat_WhenFormatOmitted()
    {
        // Dataverse rejects DateOnly behavior + DateAndTime format. PPDS should coerce the
        // format to DateOnly automatically so the user doesn't have to specify it explicitly.
        var request = MakeRequest(SchemaColumnType.DateTime);
        request.DateTimeBehavior = "DateOnly";
        // Format deliberately omitted — was previously defaulting to DateAndTime.

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<DateTimeAttributeMetadata>().Subject;
        attr.DateTimeBehavior.Should().Be(Microsoft.Xrm.Sdk.Metadata.DateTimeBehavior.DateOnly);
        attr.Format.Should().Be(DateTimeFormat.DateOnly);
    }

    /// <summary>#2533: Dataverse has no DateOnly column with a time format, and the format used to be ignored without a word.</summary>
    [Theory]
    [InlineData(SchemaColumnType.DateTime, "DateOnly", "DateAndTime", true)]
    [InlineData(SchemaColumnType.DateTime, "dateonly", " dateandtime ", true)]
    [InlineData(SchemaColumnType.DateTime, "DateOnly", "DateOnly", false)]
    [InlineData(SchemaColumnType.DateTime, "DateOnly", null, false)]
    [InlineData(SchemaColumnType.DateTime, "DateOnly", " ", false)]
    [InlineData(SchemaColumnType.DateTime, "TimeZoneIndependent", "DateAndTime", false)]
    [InlineData(SchemaColumnType.DateTime, null, "DateAndTime", false)]
    [InlineData(SchemaColumnType.String, "DateOnly", "Email", false)]
    public async Task DateTime_AFormatThatDateOnlyIgnores_IsNamedInAWarning(SchemaColumnType type, string? behavior, string? format, bool warns)
    {
        var response = new CreateAttributeResponse();
        response.Results["AttributeId"] = Guid.NewGuid();
        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is CreateAttributeRequest), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        foreach (var dryRun in new[] { true, false })
        {
            var request = MakeRequest(type);
            request.DateTimeBehavior = behavior;
            request.Format = format;
            request.DryRun = dryRun;

            var result = await _service.CreateColumnAsync(request);

            result.WasDryRun.Should().Be(dryRun);
            if (warns)
                result.ValidationMessages.Should().ContainSingle(m => m.Field == "Format")
                    .Which.Message.Should().ContainEquivalentOf("DateAndTime (--format) is ignored").And.Contain("--date-time-behavior");
            else
                result.ValidationMessages.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Choice_WithLocalOptions_CreatesPicklistAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.Choice);
        request.Options = new[]
        {
            new OptionDefinition { Label = "Option A", Value = 100000 },
            new OptionDefinition { Label = "Option B", Value = 100001 }
        };

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<PicklistAttributeMetadata>().Subject;
        attr.OptionSet.Should().NotBeNull();
        attr.OptionSet!.Options.Should().HaveCount(2);
    }

    [Fact]
    public async Task Choice_WithLocalOptions_SetsIsGlobalFalse() // AC-51 (#1161 bug fix)
    {
        var request = MakeRequest(SchemaColumnType.Choice);
        request.Options = new[] { new OptionDefinition { Label = "Mild", Value = 864630000 } };

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<PicklistAttributeMetadata>().Subject;
        attr.OptionSet!.IsGlobal.Should().BeFalse("local choice columns must set IsGlobal=false or Dataverse rejects with 'IsGlobal is not specified'");
        attr.OptionSet.OptionSetType.Should().Be(OptionSetType.Picklist);
    }

    [Fact]
    public async Task Choices_WithLocalOptions_SetsIsGlobalFalse() // AC-52 (#1161 bug fix)
    {
        var request = MakeRequest(SchemaColumnType.Choices);
        request.Options = new[] { new OptionDefinition { Label = "Tag 1", Value = 864630000 } };

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<MultiSelectPicklistAttributeMetadata>().Subject;
        attr.OptionSet!.IsGlobal.Should().BeFalse();
        attr.OptionSet.OptionSetType.Should().Be(OptionSetType.Picklist);
    }

    [Fact]
    public async Task Choice_WithLocalOptionColor_AppliesColor() // AC-54 (color on local options)
    {
        var request = MakeRequest(SchemaColumnType.Choice);
        request.Options = new[] { new OptionDefinition { Label = "Mild", Value = 864630000, Color = "#00FF00" } };

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<PicklistAttributeMetadata>().Subject;
        attr.OptionSet!.Options.Should().ContainSingle().Which.Color.Should().Be("#00FF00");
    }

    [Fact]
    public async Task Choice_WithGlobalOptionSet_CreatesPicklistWithGlobalRef()
    {
        var request = MakeRequest(SchemaColumnType.Choice);
        request.OptionSetName = "new_globalstatus";
        var catalog = new RetrieveAllOptionSetsResponse();
        catalog.Results["OptionSetMetadata"] = new OptionSetMetadataBase[] { new OptionSetMetadata { Name = "new_globalstatus" } };
        _client.Setup(c => c.ExecuteAsync(It.Is<OrganizationRequest>(r => r is RetrieveAllOptionSetsRequest), It.IsAny<CancellationToken>()))
            .ReturnsAsync(catalog);

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<PicklistAttributeMetadata>().Subject;
        attr.OptionSet.Should().NotBeNull();
        attr.OptionSet!.IsGlobal.Should().BeTrue();
        attr.OptionSet.Name.Should().Be("new_globalstatus");
    }

    [Fact]
    public async Task Choices_CreatesMultiSelectPicklistAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.Choices);
        request.Options = new[]
        {
            new OptionDefinition { Label = "Tag 1", Value = 100000 },
            new OptionDefinition { Label = "Tag 2", Value = 100001 }
        };

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<MultiSelectPicklistAttributeMetadata>().Subject;
        attr.OptionSet.Should().NotBeNull();
        attr.OptionSet!.Options.Should().HaveCount(2);
    }

    [Fact]
    public async Task Image_CreatesImageAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.Image);
        request.MaxSizeInKB = 10240;
        request.CanStoreFullImage = true;

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<ImageAttributeMetadata>().Subject;
        attr.MaxSizeInKB.Should().Be(10240);
        attr.CanStoreFullImage.Should().BeTrue();
    }

    [Fact]
    public async Task File_CreatesFileAttributeMetadata()
    {
        var request = MakeRequest(SchemaColumnType.File);
        request.MaxSizeInKB = 65536;

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        var attr = sdkRequest.Attribute.Should().BeOfType<FileAttributeMetadata>().Subject;
        attr.MaxSizeInKB.Should().Be(65536);
    }

    [Fact]
    public async Task Lookup_ThrowsValidationException()
    {
        var request = MakeRequest(SchemaColumnType.Lookup);

        var act = () => _service.CreateColumnAsync(request);

        await act.Should().ThrowAsync<MetadataValidationException>()
            .Where(e => e.ValidationMessages.Any(m => m.Rule == MetadataErrorCodes.UseRelationshipForLookup));
    }

    [Fact]
    public async Task AllTypes_SetSchemaNameAndDisplayName()
    {
        var request = MakeRequest(SchemaColumnType.String);
        request.DisplayName = "My Custom Name";

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        sdkRequest.Attribute.SchemaName.Should().Be("new_TestField");
        sdkRequest.Attribute.DisplayName.LocalizedLabels.Should().ContainSingle()
            .Which.Label.Should().Be("My Custom Name");
    }

    [Fact]
    public async Task AllTypes_SetRequiredLevel()
    {
        var request = MakeRequest(SchemaColumnType.String);
        request.RequiredLevel = "Required";

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        sdkRequest.Attribute.RequiredLevel!.Value.Should().Be(AttributeRequiredLevel.ApplicationRequired);
    }

    [Fact]
    public async Task AllTypes_SetDescription()
    {
        var request = MakeRequest(SchemaColumnType.Integer);
        request.Description = "A test description";

        var sdkRequest = await CaptureCreateAttributeRequest(request);

        sdkRequest.Attribute.Description.Should().NotBeNull();
        sdkRequest.Attribute.Description!.LocalizedLabels.Should().ContainSingle()
            .Which.Label.Should().Be("A test description");
    }
}
