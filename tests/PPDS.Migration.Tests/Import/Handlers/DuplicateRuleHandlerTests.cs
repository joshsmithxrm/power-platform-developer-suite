using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Import;
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using Xunit;

namespace PPDS.Migration.Tests.Import.Handlers;

[Trait("Category", "Unit")]
public class DuplicateRuleHandlerTests
{
    private readonly Mock<IDataverseConnectionPool> _connectionPool;
    private readonly DuplicateRuleHandler _handler;
    private readonly ImportContext _context;

    public DuplicateRuleHandlerTests()
    {
        _connectionPool = new Mock<IDataverseConnectionPool>();
        _handler = new DuplicateRuleHandler(_connectionPool.Object);
        _context = new ImportContext(
            new MigrationData(),
            new ExecutionPlan(),
            new ImportOptions(),
            new IdMappingCollection(),
            new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
    }

    [Fact]
    public void CanHandle_DuplicateRule_ReturnsTrue()
    {
        _handler.CanHandle("duplicaterule").Should().BeTrue();
    }

    [Fact]
    public void CanHandle_OtherEntity_ReturnsFalse()
    {
        _handler.CanHandle("account").Should().BeFalse();
    }

    [Fact]
    public async Task UnwrittenRule_CannotPublishWithOnlyAnIdMapping()
    {
        var source = Guid.NewGuid();
        var target = Guid.NewGuid();
        _context.WrittenRecords = new WrittenRecordSet();
        _context.IdMappings.AddMapping("duplicaterule", source, target);
        Assert.False(_context.TryGetWrittenId("duplicaterule", source, out _));

        await _handler.ExecuteAsync("duplicaterule", _context, CancellationToken.None);

        _connectionPool.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PublishesRulesPostImport()
    {
        // Set up ID mappings for two imported duplicate rules
        var sourceId1 = Guid.NewGuid();
        var targetId1 = Guid.NewGuid();
        var sourceId2 = Guid.NewGuid();
        var targetId2 = Guid.NewGuid();

        _context.IdMappings.AddMapping("duplicaterule", sourceId1, targetId1);
        _context.IdMappings.AddMapping("duplicaterule", sourceId2, targetId2);

        // Set up mock pooled client
        var mockClient = new Mock<IPooledClient>();
        mockClient.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrganizationResponse());
        mockClient.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _connectionPool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);

        // Act
        await _handler.ExecuteAsync("duplicaterule", _context, CancellationToken.None);

        // Verify PublishDuplicateRule was called for each rule
        mockClient.Verify(
            c => c.ExecuteAsync(It.Is<OrganizationRequest>(r =>
                r.RequestName == "PublishDuplicateRule" &&
                (Guid)r["DuplicateRuleId"] == targetId1),
                It.IsAny<CancellationToken>()),
            Times.Once);

        mockClient.Verify(
            c => c.ExecuteAsync(It.Is<OrganizationRequest>(r =>
                r.RequestName == "PublishDuplicateRule" &&
                (Guid)r["DuplicateRuleId"] == targetId2),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // Dataverse: 0/0 Unpublished, 0/1 Publishing, 1/2 Published.
    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0, 1, true)]
    [InlineData(1, 2, true)]
    [InlineData(null, null, true)]
    public async Task PublishesARuleUnlessTheFileHasItAsUnpublished(int? state, int? status, bool published)
    {
        var sourceId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var rule = new Entity("duplicaterule", sourceId) { ["name"] = "R" };
        if (state is { } s) rule["statecode"] = new OptionSetValue(s);
        if (status is { } r) rule["statuscode"] = new OptionSetValue(r);
        var context = new ImportContext(
            new MigrationData { EntityData = new Dictionary<string, IReadOnlyList<Entity>> { ["duplicaterule"] = [rule] } },
            new ExecutionPlan(),
            new ImportOptions(),
            new IdMappingCollection(),
            new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        context.IdMappings.AddMapping("duplicaterule", sourceId, targetId);
        var requests = new List<OrganizationRequest>();
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((request, _) => requests.Add(request))
            .ReturnsAsync(new OrganizationResponse());
        _connectionPool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);

        await _handler.ExecuteAsync("duplicaterule", context, CancellationToken.None);

        requests.Count(request => request.RequestName == "PublishDuplicateRule").Should().Be(published ? 1 : 0);
        context.HandlerErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_NoMappings_DoesNotCallPool()
    {
        // No mappings added — should not attempt to get a client
        await _handler.ExecuteAsync("duplicaterule", _context, CancellationToken.None);

        _connectionPool.Verify(
            p => p.GetClientAsync(It.IsAny<Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
