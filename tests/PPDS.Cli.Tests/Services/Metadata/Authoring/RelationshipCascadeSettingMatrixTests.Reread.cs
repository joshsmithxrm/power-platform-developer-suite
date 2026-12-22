using System.Runtime.Serialization;
using System.ServiceModel;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using Xunit;
using AuthoringUpdateRelationshipRequest = PPDS.Dataverse.Metadata.Authoring.UpdateRelationshipRequest;
using SdkUpdateRelationshipRequest = Microsoft.Xrm.Sdk.Messages.UpdateRelationshipRequest;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>
/// #1919: what the environment holds after the service returns, proved by an SDK reread that does not go through PPDS.
/// The store keeps serialized snapshots only, so no object is shared between the service, the store and the test.
/// </summary>
public sealed partial class RelationshipCascadeSettingMatrixTests
{
    /// <summary>The published values, in the order of <see cref="Eight"/>: each differs from the unpublished "mixed" one.</summary>
    private static readonly CascadeType[] PublishedValues =
        [CascadeType.NoCascade, CascadeType.Cascade, CascadeType.Cascade, CascadeType.Active, CascadeType.NoCascade, CascadeType.Cascade, CascadeType.NoCascade, CascadeType.Cascade];

    [Theory]
    [InlineData("Assign", CascadeBehavior.UserOwned, CascadeType.UserOwned)]
    [InlineData("Delete", CascadeBehavior.RemoveLink, CascadeType.RemoveLink)]
    [InlineData("Merge", CascadeBehavior.Cascade, CascadeType.Cascade)]
    [InlineData("Reparent", CascadeBehavior.Cascade, CascadeType.Cascade)]
    [InlineData("Share", CascadeBehavior.Active, CascadeType.Active)]
    [InlineData("Unshare", CascadeBehavior.Active, CascadeType.Active)]
    public async Task Reread_EachSettingAlone_OnlyThatSettingChangedInTheStore_AndARepeatWritesNothing(
        string setting, CascadeBehavior given, CascadeType expectedValue)
    {
        var env = new DetachedEnvironment(Serialize(UnpublishedDefinition(Kinds["mixed"])));
        var expected = Kinds["mixed"].ToArray();
        expected[Array.IndexOf(Eight, setting)] = expectedValue;
        var expectedSnapshot = Serialize(UnpublishedDefinition(expected));

        var result = await env.Service.UpdateRelationshipAsync(Request(Dto((setting, given))));

        Assert.True(result.WasSent);
        Assert.Equal((1, 1, 1), env.Counts);
        var reread = await env.RereadAsync(asIfPublished: true);
        Assert.Equal(expected, Values(reread.CascadeConfiguration));
        Assert.Equal("new_children_unpublished", reread.ReferencedEntityNavigationPropertyName);
        Assert.Equal("new_parentid_unpublished", reread.ReferencingEntityNavigationPropertyName);
        Assert.False(reread.IsCustomizable.Value);
        Assert.Equal(42, reread.AssociatedMenuConfiguration.Order);
        Assert.Equal([(1033, "Children unpublished"), (1036, "Enfants unpublished")],
            reread.AssociatedMenuConfiguration.Label.LocalizedLabels.Select(l => (l.LanguageCode, l.Label)).ToArray());
        await AssertStoreAsync(env, expectedSnapshot);
        Assert.Equal((4, 1, 1), env.Counts); // the service's read, plus three rereads

        var repeat = await env.Service.UpdateRelationshipAsync(Request(Dto((setting, given))));

        Assert.False(repeat.WasSent);
        Assert.Equal((5, 1, 1), env.Counts);
        await AssertStoreAsync(env, expectedSnapshot);
    }

    [Theory]
    [InlineData(true, CascadeBehavior.Cascade)] // a real change, dry run
    [InlineData(false, CascadeBehavior.Restrict)] // the unpublished value, already current
    public async Task Reread_DryRunOrNoOp_WritesNothing(bool dryRun, CascadeBehavior delete)
    {
        var snapshot = Serialize(UnpublishedDefinition(Kinds["mixed"]));
        var env = new DetachedEnvironment(snapshot);

        var result = await env.Service.UpdateRelationshipAsync(new AuthoringUpdateRelationshipRequest
        {
            SolutionUniqueName = "SyntheticSolution",
            SchemaName = "new_parent_child",
            CascadeConfiguration = Dto(("Delete", delete)),
            DryRun = dryRun
        });

        Assert.Equal((dryRun, false), (result.HasChanges, result.WasSent));
        Assert.Equal((1, 0, 0), env.Counts);
        await AssertStoreAsync(env, snapshot);
    }

    [Theory]
    [InlineData("Assign")]
    [InlineData("Delete")]
    [InlineData("Merge")]
    [InlineData("Reparent")]
    [InlineData("Share")]
    [InlineData("Unshare")]
    public async Task Reread_IncompleteCurrentState_IsNotWritten_EvenWhenTheMissingSettingIsGiven(string missing)
    {
        var incomplete = UnpublishedDefinition(Kinds["mixed"]);
        typeof(CascadeConfiguration).GetProperty(missing)!.SetValue(incomplete.CascadeConfiguration, null);
        var snapshot = Serialize(incomplete);
        var env = new DetachedEnvironment(snapshot);

        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateRelationshipAsync(Request(Dto((missing, CascadeBehavior.Cascade)))));

        Assert.Equal(MetadataErrorCodes.SdkOperationFailed, ex.ErrorCode);
        Assert.Equal((1, 0, 0), env.Counts);
        await AssertStoreAsync(env, snapshot);
    }

    [Fact]
    public async Task Reread_RefusedWrite_LeavesTheStoreUnchanged()
    {
        var snapshot = Serialize(UnpublishedDefinition(Kinds["mixed"]));
        var env = new DetachedEnvironment(snapshot) { RefuseWrites = true };

        await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateRelationshipAsync(Request(Dto(("Delete", CascadeBehavior.Cascade)))));

        Assert.Equal((1, 1, 0), env.Counts);
        await AssertStoreAsync(env, snapshot);
    }

    /// <summary>Rereads both versions: the unpublished one is as expected in full, the published one is as it started.</summary>
    private static async Task AssertStoreAsync(DetachedEnvironment env, string expectedUnpublished)
    {
        Assert.Equal(expectedUnpublished, Serialize(await env.RereadAsync(asIfPublished: true)));
        Assert.Equal(Serialize(PublishedDefinition()), Serialize(await env.RereadAsync(asIfPublished: false)));
    }

    private static OneToManyRelationshipMetadata UnpublishedDefinition(CascadeType[] values) => DetachedDefinition(values, "unpublished", 42, false);

    private static OneToManyRelationshipMetadata PublishedDefinition() => DetachedDefinition(PublishedValues, "published", 7, true);

    private static OneToManyRelationshipMetadata DetachedDefinition(CascadeType[] v, string state, int order, bool customizable)
    {
        var definition = Relationship("mixed");
        definition.CascadeConfiguration = new CascadeConfiguration
        {
            Assign = v[0], Delete = v[1], Merge = v[2], Reparent = v[3], Share = v[4], Unshare = v[5], Archive = v[6], RollupView = v[7]
        };
        definition.ReferencedEntityNavigationPropertyName = "new_children_" + state;
        definition.ReferencingEntityNavigationPropertyName = "new_parentid_" + state;
        definition.IsCustomizable = new BooleanManagedProperty(customizable);
        definition.AssociatedMenuConfiguration = new AssociatedMenuConfiguration
        {
            Behavior = AssociatedMenuBehavior.UseLabel,
            Group = AssociatedMenuGroup.Sales,
            Order = order,
            Label = new Label(new LocalizedLabel("Children " + state, 1033),
                new[] { new LocalizedLabel("Children " + state, 1033), new LocalizedLabel("Enfants " + state, 1036) })
        };
        return definition;
    }

    /// <summary>An in-memory provider that holds text only: every read is a fresh object, an accepted update is stored as a snapshot.</summary>
    private sealed class DetachedEnvironment
    {
        private readonly string _published = Serialize(PublishedDefinition());
        private string _unpublished;
        private int _reads, _writeAttempts, _commits;

        internal bool RefuseWrites { get; init; }
        internal (int Reads, int WriteAttempts, int Commits) Counts => (_reads, _writeAttempts, _commits);
        internal DataverseMetadataAuthoringService Service { get; }

        internal DetachedEnvironment(string unpublished)
        {
            _unpublished = unpublished;
            var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
            pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                var client = new Mock<IPooledClient>(MockBehavior.Strict);
                client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
                client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                    .Returns<OrganizationRequest, CancellationToken>((request, _) => ExecuteAsync(request));
                return client.Object;
            });
            var guard = new Mock<IShakedownGuard>(MockBehavior.Strict);
            guard.Setup(g => g.EnsureCanMutate(It.IsAny<string>()));
            Service = new DataverseMetadataAuthoringService(pool.Object, new SchemaValidator(), guard.Object,
                baseLanguage: new FixedOrganizationBaseLanguage(1033));
        }

        /// <summary>The test's own SDK read of the provider; neither the service nor its pool is involved.</summary>
        internal async Task<OneToManyRelationshipMetadata> RereadAsync(bool asIfPublished)
        {
            var response = await ExecuteAsync(new RetrieveRelationshipRequest { Name = "new_parent_child", RetrieveAsIfPublished = asIfPublished });
            return (OneToManyRelationshipMetadata)((RetrieveRelationshipResponse)response).RelationshipMetadata;
        }

        private Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request)
        {
            switch (request)
            {
                case RetrieveRelationshipRequest read:
                    _reads++;
                    Assert.Equal("new_parent_child", read.Name);
                    var response = new RetrieveRelationshipResponse();
                    response.Results["RelationshipMetadata"] = Materialize(read.RetrieveAsIfPublished ? _unpublished : _published);
                    return Task.FromResult<OrganizationResponse>(response);
                case SdkUpdateRelationshipRequest update:
                    _writeAttempts++;
                    if (RefuseWrites)
                        return Task.FromException<OrganizationResponse>(new FaultException<OrganizationServiceFault>(
                            new OrganizationServiceFault { ErrorCode = unchecked((int)0x80048403), Message = "synthetic refusal" }, "synthetic refusal"));
                    _unpublished = Serialize((OneToManyRelationshipMetadata)update.Relationship);
                    _commits++;
                    return Task.FromResult<OrganizationResponse>(new UpdateRelationshipResponse());
                default:
                    throw new InvalidOperationException("Unexpected SDK request: " + request.RequestName);
            }
        }

        private static OneToManyRelationshipMetadata Materialize(string snapshot)
        {
            var serializer = new DataContractSerializer(typeof(OneToManyRelationshipMetadata));
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(snapshot));
            return (OneToManyRelationshipMetadata)serializer.ReadObject(stream)!;
        }
    }
}
