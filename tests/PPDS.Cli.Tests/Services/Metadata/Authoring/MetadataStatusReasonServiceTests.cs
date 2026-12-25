using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Metadata.Query;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>
/// Covers AC-45 (InsertStatusValue called correctly), AC-46 (value derivation via OptionValueDeriver),
/// AC-47 (explicit collision throws), AC-48 (list projection), AC-49 (update/remove targeting + errors).
/// </summary>
[Trait("Category", "Unit")]
public class MetadataStatusReasonServiceTests
{
    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly Mock<IPooledClient> _client = new(MockBehavior.Loose);
    private readonly DataverseMetadataAuthoringService _service;

    // Captures the update that carries the Color parameter and stores the colour on the status option, as Dataverse
    // does (observed live), so the service's colour read-back sees it.
    private Microsoft.Xrm.Sdk.Messages.UpdateOptionValueRequest? _capturedAttrUpdate;

    public MetadataStatusReasonServiceTests()
    {
        _pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);

        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrganizationResponse());
        LabelWriteStore.Attach(_client); // label/colour read-backs answered from the writes

        // Registered after the blanket setup so it wins for the colour follow-up.
        _client.Setup(c => c.ExecuteAsync(It.Is<Microsoft.Xrm.Sdk.Messages.UpdateOptionValueRequest>(r => r.Parameters.ContainsKey("Color")), It.IsAny<CancellationToken>()))
            .Returns<OrganizationRequest, CancellationToken>((req, _) =>
            {
                _capturedAttrUpdate = (Microsoft.Xrm.Sdk.Messages.UpdateOptionValueRequest)req;
                var stored = _statusOptions.FirstOrDefault(o => o.Value == _capturedAttrUpdate.Value);
                if (stored is not null) stored.Color = (string)_capturedAttrUpdate["Color"];
                return Task.FromResult<OrganizationResponse>(new UpdateOptionValueResponse());
            });

        _service = new DataverseMetadataAuthoringService(
            _pool.Object,
            new SchemaValidator(),
            new InactiveFakeShakedownGuard(), baseLanguage: new FixedOrganizationBaseLanguage(1033));
    }

    private string? CapturedStatusColorFor(int value)
        => _capturedAttrUpdate is { } update && update.Value == value ? update["Color"] as string : null;

    private List<OptionMetadata> _statusOptions = [];

    private void SetupListStatusReasons(string entityLogicalName, IEnumerable<(int value, string label, int state)> options)
    {
        var statusOptions = options.Select(o =>
        {
            var opt = new StatusOptionMetadata();
            typeof(StatusOptionMetadata).GetProperty("Value")!.SetValue(opt, o.value);
            typeof(StatusOptionMetadata).GetProperty("State")!.SetValue(opt, o.state);
            opt.Label = new Label(o.label, 1033);
            return (OptionMetadata)opt;
        }).ToList();
        _statusOptions = statusOptions;

        // OptionMetadataCollection is a DataCollection<OptionMetadata> — create and add items
        var collection = new OptionMetadataCollection();
        foreach (var item in statusOptions)
            collection.Add(item);

        var optionSet = new OptionSetMetadata();
        typeof(OptionSetMetadata)
            .GetProperty("Options", BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(optionSet, collection);

        var attr = new StatusAttributeMetadata();
        (typeof(StatusAttributeMetadata).GetProperty("OptionSet")
            ?? typeof(EnumAttributeMetadata).GetProperty("OptionSet"))!
            .SetValue(attr, optionSet);

        var response = new RetrieveAttributeResponse();
        response.Results["AttributeMetadata"] = attr;

        _client.Setup(c => c.ExecuteAsync(
                It.Is<RetrieveAttributeRequest>(r =>
                    r.EntityLogicalName == entityLogicalName && r.LogicalName == "statuscode"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);
        LabelWriteStore.Attach(_client); // the read-back after a write is answered from the write
    }

    private void SetupStates(string entityLogicalName, params (int Code, string Label, string? InvariantName)[] states)
    {
        var attr = new StateAttributeMetadata { LogicalName = "statecode", OptionSet = new OptionSetMetadata() };
        foreach (var state in states)
        {
            var option = new StateOptionMetadata { Value = state.Code, Label = new Label(state.Label, 1033) };
            typeof(StateOptionMetadata).GetProperty("InvariantName")!.SetValue(option, state.InvariantName);
            attr.OptionSet.Options.Add(option);
        }
        var response = new RetrieveAttributeResponse { Results = { ["AttributeMetadata"] = attr } };
        _client.Setup(c => c.ExecuteAsync(
                It.Is<RetrieveAttributeRequest>(r => r.EntityLogicalName == entityLogicalName && r.LogicalName == "statecode"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);
    }

    private void SetupInsertStatusValue(int assignedValue)
    {
        var response = new InsertStatusValueResponse();
        response.Results["NewOptionValue"] = assignedValue;

        _client.Setup(c => c.ExecuteAsync(
                It.Is<OrganizationRequest>(r => r.RequestName == "InsertStatusValue"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);
    }

    private void SetupPublisherOptionValuePrefix(string solutionName, int prefix)
    {
        var publisherId = Guid.NewGuid();

        var solutionEntity = new Entity("solution")
        {
            ["publisherid"] = new EntityReference("publisher", publisherId)
        };
        var solutionCollection = new EntityCollection(new List<Entity> { solutionEntity });

        var publisherEntity = new Entity("publisher")
        {
            ["customizationoptionvalueprefix"] = prefix
        };
        var publisherCollection = new EntityCollection(new List<Entity> { publisherEntity });

        _client.SetupSequence(c => c.RetrieveMultipleAsync(
                It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(solutionCollection)
            .ReturnsAsync(publisherCollection);
    }

    // AC-45: InsertStatusValue is called with correct entity/attribute/stateCode

    [Fact]
    public async Task AddStatusReasonAsync_WithExplicitValue_CallsInsertStatusValue()
    {
        SetupListStatusReasons("account", [(1, "Active", 0)]);
        SetupInsertStatusValue(99);

        var request = new AddStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "NewStatus",
            StateCode = 0,
            Value = 99
        };

        var result = await _service.AddStatusReasonAsync(request);

        result.Should().Be(99);
        _client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.RequestName == "InsertStatusValue"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // AC-46: Value is derived via OptionValueDeriver when --solution provided

    [Fact]
    public async Task AddStatusReasonAsync_WithSolutionPrefix_DerivesValue()
    {
        SetupListStatusReasons("account", [(1, "Active", 0)]);
        SetupPublisherOptionValuePrefix("MySolution", 10);
        SetupInsertStatusValue(100_000);

        var request = new AddStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "NewStatus",
            StateCode = 0,
            SolutionUniqueName = "MySolution"
        };

        var result = await _service.AddStatusReasonAsync(request);

        result.Should().Be(100_000);
    }

    // AC-47: Explicit value collision throws

    [Fact]
    public async Task AddStatusReasonAsync_ExplicitValueCollision_Throws()
    {
        SetupListStatusReasons("account", [(99, "Active", 0)]);

        var request = new AddStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "Conflict",
            StateCode = 0,
            Value = 99
        };

        var act = async () => await _service.AddStatusReasonAsync(request);

        await act.Should().ThrowAsync<MetadataValidationException>()
            .Where(e => e.ErrorCode == MetadataErrorCodes.DuplicateOptionValue);
    }

    // AC-48: List projection returns correct StatusReasonInfo

    [Fact]
    public async Task ListStatusReasonsAsync_ProjectsStatusOptionMetadataCorrectly()
    {
        SetupListStatusReasons("account", [
            (1, "Active", 0),
            (2, "Inactive", 1)
        ]);
        SetupStates("account", (0, "Active", "Active"), (1, "Inactive", "Inactive"));

        var result = await _service.ListStatusReasonsAsync("account");

        result.Should().HaveCount(2);

        var active = result.First(r => r.Value == 1);
        active.Label.Should().Be("Active");
        active.StateCode.Should().Be(0);
        active.StateLabel.Should().Be("Active");

        var inactive = result.First(r => r.Value == 2);
        inactive.Label.Should().Be("Inactive");
        inactive.StateCode.Should().Be(1);
        inactive.StateLabel.Should().Be("Inactive");
    }

    [Fact]
    public async Task ListStatusReasonsAsync_ShowsTheTablesOwnStates()
    {
        SetupListStatusReasons("quote", [(1, "In Progress", 0), (3, "Open", 1), (4, "Won", 2), (5, "Lost", 3)]);
        SetupStates("quote", QuoteStates);

        var result = await _service.ListStatusReasonsAsync("quote");

        result.Select(r => r.StateLabel).Should().Equal("Draft", "Active", "Won", "Closed");
    }

    private static readonly (int, string, string?)[] QuoteStates =
        [(0, "Draft", "Draft"), (1, "Active", "Active"), (2, "Won", "Won"), (3, "Closed", "Closed")];

    [Theory]
    [InlineData("Active", 1)]
    [InlineData("draft", 0)]
    [InlineData("Won", 2)]
    public async Task ResolveStateCodeAsync_UsesTheTablesOwnStates(string state, int expected)
    {
        SetupStates("quote", QuoteStates);
        (await _service.ResolveStateCodeAsync("quote", state)).Should().Be(expected);
    }

    [Theory]
    [InlineData("Active")]
    [InlineData("Actif")]
    public async Task ResolveStateCodeAsync_AcceptsTheLabelAndTheInvariantName(string state)
    {
        SetupStates("account", (0, "Actif", "Active"), (1, "Inactif", "Inactive"));
        (await _service.ResolveStateCodeAsync("account", state)).Should().Be(0);
    }

    [Fact]
    public async Task ResolveStateCodeAsync_UnknownState_NamesTheStatesOfTheTable()
    {
        SetupStates("quote", QuoteStates);
        var error = await Assert.ThrowsAsync<PpdsException>(() => _service.ResolveStateCodeAsync("quote", "Inactive"));
        error.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidValue);
        error.UserMessage.Should().Contain("Draft (0), Active (1), Won (2), Closed (3)");
    }

    // AC-49: UpdateStatusReason targeting by label — resolves to value, then calls UpdateOptionValue

    [Fact]
    public async Task UpdateStatusReasonAsync_ByLabel_ResolvesValueAndUpdates()
    {
        SetupListStatusReasons("account", [(1, "Active", 0), (2, "Inactive", 1)]);

        var request = new UpdateStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "Active",
            NewLabel = "ActiveUpdated"
        };

        await _service.UpdateStatusReasonAsync(request);

        _client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.RequestName == "UpdateOptionValue"),
            It.IsAny<CancellationToken>()), Times.Once);
        // No color requested → no colour follow-up.
        _capturedAttrUpdate.Should().BeNull();
    }

    // Observed live: an existing status reason's colour persists only through UpdateOptionValue's Color
    // parameter; StatusOptionMetadata.Color re-sent through UpdateAttribute is accepted and ignored.
    [Fact]
    public async Task UpdateStatusReasonAsync_ColorOnly_SendsOneRequestWithNoLabel()
    {
        SetupListStatusReasons("account", [(1, "Active", 0), (2, "Inactive", 1)]);

        var request = new UpdateStatusReasonRequest
        {
            EntityLogicalName = "account",
            Value = 2,
            Color = "#3366FF"
        };

        await _service.UpdateStatusReasonAsync(request);

        // One UpdateOptionValue on statuscode carrying the Color parameter and no Label; nothing else is written.
        _client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.RequestName == "UpdateOptionValue" && !r.Parameters.ContainsKey("Color")),
            It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.RequestName == "UpdateOptionValue" && r.Parameters.ContainsKey("Color")),
            It.IsAny<CancellationToken>()), Times.Once);
        _capturedAttrUpdate.Should().NotBeNull();
        _capturedAttrUpdate!["EntityLogicalName"].Should().Be("account");
        _capturedAttrUpdate["AttributeLogicalName"].Should().Be("statuscode");
        _capturedAttrUpdate.Parameters.ContainsKey("Label").Should().BeFalse("an unrequested label is not sent");
        CapturedStatusColorFor(2).Should().Be("#3366FF");
    }

    [Fact]
    public async Task UpdateStatusReasonAsync_ByLabelNotFound_ThrowsOptionNotFound()
    {
        SetupListStatusReasons("account", [(1, "Active", 0)]);

        var request = new UpdateStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "NonExistent",
            NewLabel = "Updated"
        };

        var act = async () => await _service.UpdateStatusReasonAsync(request);

        await act.Should().ThrowAsync<MetadataValidationException>()
            .Where(e => e.ErrorCode == MetadataErrorCodes.OptionNotFound);
    }

    // AC-49: RemoveStatusReason targeting by label

    [Fact]
    public async Task RemoveStatusReasonAsync_ByLabel_ResolvesValueAndDeletes()
    {
        SetupListStatusReasons("account", [(1, "Active", 0), (2, "Inactive", 1)]);

        var request = new RemoveStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "Active"
        };

        await _service.RemoveStatusReasonAsync(request);

        _client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.RequestName == "DeleteOptionValue"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RemoveStatusReasonAsync_ByLabelNotFound_ThrowsOptionNotFound()
    {
        SetupListStatusReasons("account", [(1, "Active", 0)]);

        var request = new RemoveStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "NonExistent"
        };

        var act = async () => await _service.RemoveStatusReasonAsync(request);

        await act.Should().ThrowAsync<MetadataValidationException>()
            .Where(e => e.ErrorCode == MetadataErrorCodes.OptionNotFound);
    }

    [Fact]
    public async Task UpdateStatusReasonAsync_ByValueNotFound_ThrowsOptionNotFound()
    {
        SetupListStatusReasons("account", [(1, "Active", 0)]);

        var request = new UpdateStatusReasonRequest
        {
            EntityLogicalName = "account",
            Value = 999,
            NewLabel = "Updated"
        };

        var act = async () => await _service.UpdateStatusReasonAsync(request);

        await act.Should().ThrowAsync<MetadataValidationException>()
            .Where(e => e.ErrorCode == MetadataErrorCodes.OptionNotFound);
    }

    [Fact]
    public async Task RemoveStatusReasonAsync_ByValueNotFound_ThrowsOptionNotFound()
    {
        SetupListStatusReasons("account", [(1, "Active", 0)]);

        var request = new RemoveStatusReasonRequest
        {
            EntityLogicalName = "account",
            Value = 999
        };

        var act = async () => await _service.RemoveStatusReasonAsync(request);

        await act.Should().ThrowAsync<MetadataValidationException>()
            .Where(e => e.ErrorCode == MetadataErrorCodes.OptionNotFound);
    }

    // ---- ambiguous --label resolution on duplicate status-reason labels (#1235 follow-up) ----

    [Fact]
    public async Task UpdateStatusReasonAsync_ByDuplicateLabel_ThrowsAmbiguousListingAllValues() // #1235
    {
        // Two status reasons share the label "Pending" (legal in Dataverse). Updating by label must refuse
        // to act rather than silently update the first match.
        SetupListStatusReasons("account", [(100000000, "Pending", 0), (100000001, "Pending", 0)]);

        var act = async () => await _service.UpdateStatusReasonAsync(new UpdateStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "Pending",
            NewLabel = "InReview"
        });

        var assertion = await act.Should().ThrowAsync<PpdsException>();
        assertion.Which.ErrorCode.Should().Be(ErrorCodes.MetadataAuthoring.AmbiguousOptionLabel);
        assertion.Which.Message.Should().Contain("100000000").And.Contain("100000001");
        // Nothing was mutated — resolution threw before any SDK update.
        _client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.RequestName == "UpdateOptionValue"),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RemoveStatusReasonAsync_ByDuplicateLabel_ThrowsAmbiguousListingAllValues() // #1235
    {
        SetupListStatusReasons("account", [(100000000, "Pending", 0), (100000001, "Pending", 0)]);

        var act = async () => await _service.RemoveStatusReasonAsync(new RemoveStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "Pending"
        });

        var assertion = await act.Should().ThrowAsync<PpdsException>();
        assertion.Which.ErrorCode.Should().Be(ErrorCodes.MetadataAuthoring.AmbiguousOptionLabel);
        assertion.Which.Message.Should().Contain("100000000").And.Contain("100000001");
        // Nothing was mutated — resolution threw before any SDK delete.
        _client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.RequestName == "DeleteOptionValue"),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RemoveStatusReasonAsync_CaseInsensitiveDuplicateLabel_ThrowsAmbiguous() // #1235
    {
        // Resolution is case-insensitive, so labels differing only in case are duplicates too.
        SetupListStatusReasons("account", [(100000000, "Pending", 0), (100000001, "pending", 0)]);

        var act = async () => await _service.RemoveStatusReasonAsync(new RemoveStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "PENDING"
        });

        var assertion = await act.Should().ThrowAsync<PpdsException>();
        assertion.Which.ErrorCode.Should().Be(ErrorCodes.MetadataAuthoring.AmbiguousOptionLabel);
        assertion.Which.Message.Should().Contain("100000000").And.Contain("100000001");
    }

    [Fact]
    public async Task RemoveStatusReasonAsync_UniqueLabelAmongDuplicates_ResolvesSingleMatch() // #1235
    {
        // A label matching exactly one reason still resolves, even when others share a different label.
        SetupListStatusReasons("account", [(100000000, "Pending", 0), (100000001, "Pending", 0), (100000002, "Closed", 1)]);

        await _service.RemoveStatusReasonAsync(new RemoveStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "Closed"
        });

        _client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.RequestName == "DeleteOptionValue"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddStatusReasonAsync_DryRun_DoesNotCallSdk()
    {
        SetupListStatusReasons("account", []);

        var request = new AddStatusReasonRequest
        {
            EntityLogicalName = "account",
            Label = "Test",
            StateCode = 0,
            Value = 100,
            DryRun = true
        };

        var result = await _service.AddStatusReasonAsync(request);

        result.Should().Be(100);
        _client.Verify(c => c.ExecuteAsync(
            It.Is<OrganizationRequest>(r => r.RequestName == "InsertStatusValue"),
            It.IsAny<CancellationToken>()), Times.Never);
    }
}
