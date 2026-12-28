using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>
/// #1948: a minimum or maximum the column type cannot hold is refused on create and update. A cast used to clamp an
/// Integer bound to 32 bits, cut 10.9 to 10 and ignore a bound on a String column, and report success.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Issue", "1948")]
public sealed class ColumnBoundsTests
{
    private const double Billion100 = 100_000_000_000;
    private const double MoneyLimit = 922_337_203_685_477;

    private readonly Mock<IPooledClient> _client = new();
    private readonly DataverseMetadataAuthoringService _service;
    private AttributeMetadata _existing = new IntegerAttributeMetadata();

    public ColumnBoundsTests()
    {
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(_client.Object);
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) => new EntityCollection([
                ((QueryExpression)q).EntityName == "solution"
                    ? new Entity("solution") { ["publisherid"] = new EntityReference("publisher", Guid.NewGuid()) }
                    : new Entity("publisher") { ["customizationprefix"] = "new" }]));
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) => r switch
            {
                RetrieveAttributeRequest => new RetrieveAttributeResponse { Results = new ParameterCollection { ["AttributeMetadata"] = _existing } },
                CreateAttributeRequest => new CreateAttributeResponse { Results = new ParameterCollection { ["AttributeId"] = Guid.NewGuid() } },
                _ => new OrganizationResponse()
            });
        LabelWriteStore.Attach(_client);
        _service = new DataverseMetadataAuthoringService(pool.Object, new SchemaValidator(), new InactiveFakeShakedownGuard(),
            baseLanguage: new FixedOrganizationBaseLanguage(1033));
    }

    private List<T> Sent<T>() => _client.Invocations.Select(i => i.Arguments.FirstOrDefault()).OfType<T>().ToList();

    private Task Create(SchemaColumnType type, double? min, double? max, bool dryRun = false)
        => _service.CreateColumnAsync(new CreateColumnRequest
        {
            SolutionUniqueName = "Sol", EntityLogicalName = "new_table", SchemaName = "new_Number", DisplayName = "Number",
            ColumnType = type, MinValue = min, MaxValue = max, DryRun = dryRun
        });

    private Task Update(SchemaColumnType type, double? min, double? max, bool dryRun = false)
    {
        _existing = type switch
        {
            SchemaColumnType.Integer => new IntegerAttributeMetadata(),
            SchemaColumnType.Decimal => new DecimalAttributeMetadata(),
            SchemaColumnType.Double => new DoubleAttributeMetadata(),
            SchemaColumnType.Money => new MoneyAttributeMetadata(),
            _ => new StringAttributeMetadata()
        };
        _existing.LogicalName = "new_number";
        _existing.SchemaName = "new_Number";
        return _service.UpdateColumnAsync(new UpdateColumnRequest
        {
            SolutionUniqueName = "Sol", EntityLogicalName = "new_table", ColumnLogicalName = "new_number",
            MinValue = min, MaxValue = max, DryRun = dryRun
        });
    }

    private static (double? Min, double? Max) Bounds(AttributeMetadata column) => column switch
    {
        IntegerAttributeMetadata i => (i.MinValue, i.MaxValue),
        DecimalAttributeMetadata d => ((double?)d.MinValue, (double?)d.MaxValue),
        DoubleAttributeMetadata d => (d.MinValue, d.MaxValue),
        MoneyAttributeMetadata m => (m.MinValue, m.MaxValue),
        _ => throw new InvalidOperationException()
    };

    [Theory]
    [InlineData(SchemaColumnType.Integer, int.MinValue, int.MaxValue)]
    [InlineData(SchemaColumnType.Integer, 5, 5)]
    [InlineData(SchemaColumnType.Decimal, -Billion100, Billion100)]
    [InlineData(SchemaColumnType.Decimal, 0.25, 10.9)]
    [InlineData(SchemaColumnType.Decimal, 0.123456789012345, 1234567890.12345)]
    [InlineData(SchemaColumnType.Double, -Billion100, Billion100)]
    [InlineData(SchemaColumnType.Money, -MoneyLimit, MoneyLimit)]
    public async Task BoundsTheTypeSupports_AreSentAsGiven(SchemaColumnType type, double min, double max)
    {
        // The update first: LabelWriteStore answers an unpublished read after a create with its own copy of the column.
        await Update(type, min, max);
        await Create(type, min, max);

        Assert.Equal((min, max), Bounds(Assert.Single(Sent<CreateAttributeRequest>()).Attribute));
        Assert.Equal((min, max), Bounds(Assert.Single(Sent<UpdateAttributeRequest>()).Attribute));
    }

    public static TheoryData<SchemaColumnType, double?, double?, string> NotAccepted => new()
    {
        { SchemaColumnType.Integer, null, 2147483648d, "MaxValue (2147483648) is not valid for a column of type Integer. Give a whole number from -2147483648 to 2147483647." },
        { SchemaColumnType.Integer, -2147483649d, null, "MinValue (-2147483649)" },
        { SchemaColumnType.Integer, null, 10.9, "MaxValue (10.9) is not valid for a column of type Integer. Give a whole number" },
        { SchemaColumnType.Decimal, null, Billion100 + 1, "from -100000000000 to 100000000000" },
        { SchemaColumnType.Decimal, -1e300, null, "MinValue (-1E+300)" },
        // Dataverse stored 1234567890.12346 for this one.
        { SchemaColumnType.Decimal, null, 1234567890.123456, "MaxValue (1234567890.123456) cannot be kept exactly for a column of type Decimal" },
        { SchemaColumnType.Decimal, 1e-30, null, "Give at most 15 significant digits and 28 decimals" },
        { SchemaColumnType.Double, -Billion100 - 1, null, "MinValue (-100000000001)" },
        { SchemaColumnType.Money, null, MoneyLimit + 1, "from -922337203685477 to 922337203685477" },
        { SchemaColumnType.String, 1d, null, "MinValue does not apply to a column of type String" },
        { SchemaColumnType.String, null, 1d, "MaxValue does not apply to a column of type String" },
    };

    [Theory]
    [MemberData(nameof(NotAccepted))]
    public async Task BoundTheTypeDoesNotTake_IsRefusedAndNothingIsWritten(SchemaColumnType type, double? min, double? max, string text)
    {
        foreach (var dryRun in new[] { false, true })
        {
            AssertRefusal(await Assert.ThrowsAsync<MetadataValidationException>(() => Create(type, min, max, dryRun)), text);
            Assert.Empty(_client.Invocations);
        }

        AssertRefusal(await Assert.ThrowsAsync<MetadataValidationException>(() => Update(type, min, max)), text);
        Assert.Single(Sent<RetrieveAttributeRequest>());
        Assert.Empty(Sent<UpdateAttributeRequest>());
    }

    [Theory]
    [InlineData(double.NaN, null, "MinValue must be a finite number")]
    [InlineData(null, double.PositiveInfinity, "MaxValue must be a finite number")]
    [InlineData(10d, 9d, "MinValue (10) cannot be greater than MaxValue (9)")]
    public async Task BoundsNoTypeAccepts_AreRefusedBeforeAnyRequest(double? min, double? max, string text)
    {
        foreach (var dryRun in new[] { false, true })
        {
            AssertRefusal(await Assert.ThrowsAsync<MetadataValidationException>(() => Create(SchemaColumnType.Double, min, max, dryRun)), text);
            AssertRefusal(await Assert.ThrowsAsync<MetadataValidationException>(() => Update(SchemaColumnType.Double, min, max, dryRun)), text);
        }

        Assert.Empty(_client.Invocations);
    }

    private static void AssertRefusal(MetadataValidationException ex, string text)
    {
        Assert.Equal(MetadataErrorCodes.InvalidConstraint, ex.ErrorCode);
        Assert.Contains(text, ex.Message);
        Assert.EndsWith("Nothing was changed.", ex.Message);
    }

    /// <summary>A multi-select choice was created "with" a default that Dataverse drops; other types never sent it.</summary>
    [Theory]
    [InlineData(SchemaColumnType.Choices, "Dataverse drops it for a multi-select choice")]
    [InlineData(SchemaColumnType.String, "Only Choice and Boolean columns keep a default")]
    public async Task DefaultValueTheTypeDoesNotKeep_IsRefusedAndNothingIsSent(SchemaColumnType type, string text)
    {
        foreach (var dryRun in new[] { false, true })
        {
            var refusal = await Assert.ThrowsAsync<MetadataValidationException>(() => _service.CreateColumnAsync(new CreateColumnRequest
            {
                SolutionUniqueName = "Sol", EntityLogicalName = "new_table", SchemaName = "new_Kind", DisplayName = "Kind",
                ColumnType = type, DefaultValue = 1, DryRun = dryRun,
                Options = [new OptionDefinition { Label = "One", Value = 1 }]
            }));

            Assert.Equal(MetadataErrorCodes.InvalidConstraint, refusal.ErrorCode);
            Assert.Contains($"DefaultValue does not apply to a column of type {type}", refusal.Message);
            Assert.Contains(text, refusal.Message);
            Assert.Contains("Nothing was changed.", refusal.Message);
        }

        Assert.Empty(_client.Invocations); // refused before anything is read
    }

    [Theory]
    [InlineData(SchemaColumnType.Choice)]
    [InlineData(SchemaColumnType.Boolean)]
    public async Task DefaultValueOnAChoiceOrBoolean_IsStillSent(SchemaColumnType type)
    {
        await _service.CreateColumnAsync(new CreateColumnRequest
        {
            SolutionUniqueName = "Sol", EntityLogicalName = "new_table", SchemaName = "new_Kind", DisplayName = "Kind",
            ColumnType = type, DefaultValue = 1,
            Options = type == SchemaColumnType.Choice ? [new OptionDefinition { Label = "One", Value = 1 }] : null
        });

        var sent = Assert.Single(Sent<CreateAttributeRequest>()).Attribute;
        if (sent is PicklistAttributeMetadata choice) Assert.Equal(1, choice.DefaultFormValue);
        else Assert.True(Assert.IsType<BooleanAttributeMetadata>(sent).DefaultValue);
    }
}
