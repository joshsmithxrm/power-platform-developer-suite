using System.ServiceModel;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using PPDS.Tests.Shared;
using Xunit;
using Authoring = PPDS.Dataverse.Metadata.Authoring;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>
/// What every metadata write says when it is interrupted (#2047), and when the publish after it fails (#2048): Dataverse
/// goes on with a request it has received, so a sent write is never a plain cancellation or a plain timeout, and a failed
/// publish never hides that the change was saved.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MetadataWriteOutcomeTests
{
    private const string Solution = "TestSolution";
    private const string Table = "new_table";

    private static readonly Dictionary<string, Func<IMetadataAuthoringService, bool, CancellationToken, Task>> Operations = new()
    {
        ["create-table"] = (s, p, ct) => s.CreateTableAsync(new() { SolutionUniqueName = Solution, SchemaName = "new_created", DisplayName = "A", PluralDisplayName = "As", Publish = p }, ct: ct),
        ["update-table"] = (s, p, ct) => s.UpdateTableAsync(new() { SolutionUniqueName = Solution, EntityLogicalName = Table, HasNotes = true, Publish = p }, ct: ct),
        ["delete-table"] = (s, _, ct) => s.DeleteTableAsync(new() { SolutionUniqueName = Solution, EntityLogicalName = Table }, ct: ct),
        ["create-column"] = (s, p, ct) => s.CreateColumnAsync(new() { SolutionUniqueName = Solution, EntityLogicalName = Table, SchemaName = "new_text", DisplayName = "A", ColumnType = SchemaColumnType.String, MaxLength = 100, Publish = p }, ct: ct),
        ["update-column"] = (s, p, ct) => s.UpdateColumnAsync(new() { SolutionUniqueName = Solution, EntityLogicalName = Table, ColumnLogicalName = "new_name", MaxLength = 200, Publish = p }, ct: ct),
        ["update-status-label"] = (s, p, ct) => s.UpdateColumnAsync(new() { SolutionUniqueName = Solution, EntityLogicalName = Table, ColumnLogicalName = "statuscode", DisplayName = "A", Publish = p }, ct: ct),
        ["delete-column"] = (s, _, ct) => s.DeleteColumnAsync(new() { SolutionUniqueName = Solution, EntityLogicalName = Table, ColumnLogicalName = "new_name" }, ct: ct),
        ["create-one-to-many"] = (s, _, ct) => s.CreateOneToManyAsync(new() { SolutionUniqueName = Solution, ReferencedEntity = Table, ReferencingEntity = "new_child", SchemaName = "new_rel", LookupSchemaName = "new_parent", LookupDisplayName = "A" }, ct: ct),
        ["create-many-to-many"] = (s, _, ct) => s.CreateManyToManyAsync(new() { SolutionUniqueName = Solution, Entity1LogicalName = Table, Entity2LogicalName = "new_child", SchemaName = "new_rel" }, ct: ct),
        ["update-relationship"] = (s, _, ct) => s.UpdateRelationshipAsync(new() { SolutionUniqueName = Solution, SchemaName = "new_rel", CascadeConfiguration = new() { Assign = CascadeBehavior.NoCascade } }, ct: ct),
        ["delete-relationship"] = (s, _, ct) => s.DeleteRelationshipAsync(new() { SolutionUniqueName = Solution, SchemaName = "new_rel" }, ct: ct),
        ["create-choice"] = (s, _, ct) => s.CreateGlobalChoiceAsync(new() { SolutionUniqueName = Solution, SchemaName = "new_created", DisplayName = "A", Options = [new() { Label = "One", Value = 100000000 }] }, ct: ct),
        ["update-choice"] = (s, _, ct) => s.UpdateGlobalChoiceAsync(new() { SolutionUniqueName = Solution, Name = "new_choice", DisplayName = "A" }, ct: ct),
        ["delete-choice"] = (s, _, ct) => s.DeleteGlobalChoiceAsync(new() { SolutionUniqueName = Solution, Name = "new_choice" }, ct: ct),
        ["add-option"] = (s, _, ct) => s.AddOptionValueAsync(new() { OptionSetName = "new_choice", Label = "A" }, ct),
        ["update-option"] = (s, _, ct) => s.UpdateOptionValueAsync(new() { OptionSetName = "new_choice", Value = 1, NewLabel = "A" }, ct),
        ["delete-option"] = (s, _, ct) => s.DeleteOptionValueAsync(new() { OptionSetName = "new_choice", Value = 1 }, ct),
        ["reorder-options"] = (s, _, ct) => s.ReorderOptionsAsync(new() { OptionSetName = "new_choice", Order = [2, 1] }, ct),
        ["update-state"] = (s, _, ct) => s.UpdateStateValueAsync(new() { EntityLogicalName = Table, AttributeLogicalName = "statecode", Value = 0, Label = "A" }, ct),
        ["create-key"] = (s, _, ct) => s.CreateKeyAsync(new() { SolutionUniqueName = Solution, EntityLogicalName = Table, SchemaName = "new_key", DisplayName = "A", KeyAttributes = ["new_name"] }, ct: ct),
        ["delete-key"] = (s, _, ct) => s.DeleteKeyAsync(new() { SolutionUniqueName = Solution, EntityLogicalName = Table, KeyLogicalName = "new_key" }, ct: ct),
        ["reactivate-key"] = (s, _, ct) => s.ReactivateKeyAsync(new() { EntityLogicalName = Table, KeyLogicalName = "new_key" }, ct),
        ["add-statusreason"] = (s, p, ct) => s.AddStatusReasonAsync(new() { EntityLogicalName = Table, Label = "A", StateCode = 0, SolutionUniqueName = Solution, Publish = p }, ct: ct),
        ["update-statusreason"] = (s, p, ct) => s.UpdateStatusReasonAsync(new() { EntityLogicalName = Table, Value = 1, NewLabel = "A", Publish = p }, ct),
        ["remove-statusreason"] = (s, p, ct) => s.RemoveStatusReasonAsync(new() { EntityLogicalName = Table, Value = 1, Publish = p }, ct),
        ["add-column-option"] = (s, p, ct) => s.AddColumnOptionAsync(new() { EntityLogicalName = Table, ColumnLogicalName = "new_pick", Label = "A", SolutionUniqueName = Solution, Publish = p }, ct),
        ["update-column-option"] = (s, p, ct) => s.UpdateColumnOptionAsync(new() { EntityLogicalName = Table, ColumnLogicalName = "new_pick", Value = 1, NewLabel = "A", Publish = p }, ct),
        ["remove-column-option"] = (s, p, ct) => s.RemoveColumnOptionAsync(new() { EntityLogicalName = Table, ColumnLogicalName = "new_pick", Value = 1, Publish = p }, ct)
    };

    private static readonly string[] Publishing =
    [
        "create-table", "update-table", "create-column", "update-column", "update-status-label", "add-statusreason", "update-statusreason",
        "remove-statusreason", "add-column-option", "update-column-option", "remove-column-option"
    ];

    public static TheoryData<string> All => new(Operations.Keys);
    public static TheoryData<string> AllPublishing => new(Publishing);

    [Theory, MemberData(nameof(All))]
    public async Task CancelledWhileDataverseWorks_SaysItMayStillFinish_AndKeepsTheClient(string path)
    {
        // The SDK does not stop a request that was sent, so the write never answers here. The caller is told anyway.
        var answer = new TaskCompletionSource<OrganizationResponse>();
        var world = new World();
        world.OnWrite = _ => { world.Cancel(); return answer.Task; };

        var error = await Assert.ThrowsAsync<PpdsException>(() => HangBackstop.WaitAsync(world.RunAsync(path), "the cancelled write to report"));

        AssertUnknown(error, "was cancelled after the request was sent");
        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, error.ErrorCode);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Single(world.Writes);
        Assert.DoesNotContain(world.Requests, r => r is PublishXmlRequest);
        Assert.True(world.CacheCleared > 0, "the write may have been applied, so cached metadata is stale");

        // The client is busy until Dataverse answers, so no other operation may get it before that.
        Assert.Equal(world.Leases - 1, world.Returned);
        answer.SetException(new InvalidOperationException("late answer"));
        await HangBackstop.WaitAsync(world.AllReturned, "the client to go back to the pool");
    }

    [Theory, MemberData(nameof(All))]
    public async Task CancelledBeforeTheWriteIsSent_IsAPlainCancellation(string path)
    {
        // Counts the leases a complete run takes before its write, then cancels as the write's own lease arrives.
        var probe = new World { OnWrite = _ => throw new InvalidOperationException("stop") };
        await Assert.ThrowsAnyAsync<Exception>(() => probe.RunAsync(path));

        var world = new World { OnWrite = _ => throw new InvalidOperationException("must not be sent") };
        world.OnLease = number => { if (number == probe.Leases) world.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.RunAsync(path));

        Assert.Empty(world.Writes);
        Assert.Equal(0, world.CacheCleared);
        Assert.Equal(world.Leases, world.Returned);
    }

    public static TheoryData<string, string> Interruptions()
    {
        var data = new TheoryData<string, string>();
        foreach (var path in Operations.Keys)
            foreach (var kind in new[] { "timeout", "connection", "http408" })
                data.Add(path, kind);
        return data;
    }

    [Theory, MemberData(nameof(Interruptions))]
    public async Task NoAnswerFromDataverse_SaysTheOutcomeIsUnknown(string path, string kind)
    {
        Exception failure = kind switch
        {
            "timeout" => new TimeoutException("secret-marker"),
            "http408" => new HttpRequestException("secret-marker", null, System.Net.HttpStatusCode.RequestTimeout),
            _ => new InvalidOperationException("secret-marker", new HttpRequestException("secret-marker", new IOException("secret-marker"))),
        };
        var world = new World { OnWrite = _ => throw failure };

        var error = await Assert.ThrowsAsync<PpdsException>(() => world.RunAsync(path));

        AssertUnknown(error, kind == "timeout" ? "timed out after the request was sent" : "failed without an answer from Dataverse after the request was sent");
        Assert.Same(failure, error.InnerException);
        Assert.DoesNotContain("secret-marker", error.Message);
        Assert.Single(world.Writes);
        Assert.True(world.CacheCleared > 0);
    }

    [Theory, MemberData(nameof(All))]
    public async Task ARefusalByDataverse_IsNotAnUnknownOutcome(string path)
    {
        var fault = Fault("Synthetic refusal");
        var world = new World { OnWrite = _ => throw fault };

        var error = await Record.ExceptionAsync(() => world.RunAsync(path));

        Assert.NotNull(error);
        Assert.Same(fault, DataverseRefusal.Find(error));
        Assert.DoesNotContain("unknown", error.Message);
        Assert.Equal(0, world.CacheCleared);
    }

    [Theory]
    [InlineData("add-option")]
    [InlineData("add-statusreason")]
    [InlineData("add-column-option")]
    public async Task AnInsertWithoutAValue_WarnsThatARetryCouldAddASecondOne(string path)
    {
        var error = await Assert.ThrowsAsync<PpdsException>(() => new World { OnWrite = _ => throw new TimeoutException() }.RunAsync(path));
        Assert.Contains("a retry could add a second one with a new value", error.Message);
    }

    [Fact]
    public async Task AnAnswerSoonAfterTheCancellation_IsUsed()
    {
        var world = new World(answerAfterCancellation: TimeSpan.FromMinutes(1));
        world.OnWrite = async request =>
        {
            world.Cancel();
            await Task.Delay(20);
            return World.Respond(request);
        };

        await world.RunAsync("delete-table"); // Deleted, and known to be: no error.
        var error = await Assert.ThrowsAsync<PpdsException>(() => new World(answerAfterCancellation: TimeSpan.FromMinutes(1)).RunCancelledDuringWriteAsync("create-table"));
        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, error.ErrorCode);
        Assert.Contains("was created", error.Message);
        Assert.Equal(world.Leases, world.Returned);
    }

    public static TheoryData<string, string> PublishFailures()
    {
        var data = new TheoryData<string, string>();
        foreach (var path in Publishing)
            foreach (var kind in new[] { "fault", "timeout", "sign-in", "cancelled", "checkout" })
                data.Add(path, kind);
        return data;
    }

    [Theory, MemberData(nameof(PublishFailures))]
    public async Task AFailedPublish_SaysTheChangeIsSaved_AndHowToPublish(string path, string kind)
    {
        var world = new World();
        Exception? failure = kind switch
        {
            "fault" => Fault("Synthetic publish refusal for 11111111-2222-3333-4444-555555555555"),
            "timeout" or "checkout" => new TimeoutException("secret-marker"),
            "sign-in" => new DataverseAuthenticationException("secret-marker", requiresReauthentication: true),
            _ => null
        };
        if (kind == "checkout")
            world.OnLease = _ => { if (world.Requests.Any(World.IsWrite) && !world.NextIsReadBack(path)) throw failure!; };
        world.OnPublish = () =>
        {
            if (failure is not null) throw failure;
            world.Cancel();
            return new TaskCompletionSource<OrganizationResponse>().Task;
        };

        var error = await Assert.ThrowsAnyAsync<PpdsException>(() => HangBackstop.WaitAsync(world.RunAsync(path, publish: true), "the publish to report"));

        Assert.StartsWith(Written(path), error.Message);
        Assert.Contains("The change is saved", error.Message);
        Assert.Contains($"Run 'ppds metadata publish {(path == "create-table" ? "new_created" : Table)}' to publish it.", error.Message);
        Assert.DoesNotContain("secret-marker", error.Message);
        Assert.Single(world.Writes);
        switch (kind)
        {
            case "fault":
                Assert.Contains("is saved but not published: publishing failed: Dataverse refused the request: Synthetic publish refusal for (id).", error.Message);
                Assert.Equal(path == "update-status-label" ? MetadataErrorCodes.SdkOperationFailed : ErrorCodes.External.DataverseRefused, error.ErrorCode);
                break;
            case "timeout":
                Assert.Contains("publication (--publish) timed out after the request was sent, so whether it is published is unknown", error.Message);
                Assert.Equal(MetadataErrorCodes.PublishNotCompleted, error.ErrorCode);
                break;
            case "checkout":
                Assert.Contains("is saved but not published", error.Message);
                Assert.Equal(ErrorCodes.Connection.Timeout, error.ErrorCode);
                break;
            case "sign-in":
                Assert.True(Assert.IsType<PpdsAuthException>(error).RequiresReauthentication);
                Assert.Equal(ExitCodes.AuthError, ExceptionMapper.ToExitCode(error));
                break;
            default:
                Assert.Equal(MetadataErrorCodes.PublishNotCompleted, error.ErrorCode);
                Assert.Contains("was cancelled, so whether it is published is unknown: Dataverse may still finish it", error.Message);
                break;
        }
    }

    [Theory]
    [InlineData("#FF0000", true)]
    [InlineData(null, false)]
    [InlineData("#00FF00", false)]
    public async Task ACreatedColumn_ConfirmsTheColoursOfItsOptions(string? stored, bool confirmed)
    {
        // #1763: the colour is part of the create, and a colour Dataverse dropped must not look applied.
        var world = new World { KeepColor = _ => stored };
        var create = world.Service.CreateColumnAsync(new()
        {
            SolutionUniqueName = Solution, EntityLogicalName = Table, SchemaName = "new_pick2", DisplayName = "A", ColumnType = SchemaColumnType.Choice,
            Options = [new() { Label = "One", Value = 100000000, Color = "#FF0000" }, new() { Label = "Two", Value = 100000001 }], Publish = true
        });
        if (confirmed)
        {
            await create;
            Assert.Contains(world.Requests, r => r is PublishXmlRequest);
            return;
        }

        var error = await Assert.ThrowsAsync<PpdsException>(() => create);
        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, error.ErrorCode);
        Assert.Contains($"Column 'new_pick2' was created on '{Table}'. Dataverse did not store its option 100000000 color: requested '#FF0000', stored '{stored ?? "none"}'.", error.Message);
        Assert.DoesNotContain("100000001", error.Message);
        Assert.DoesNotContain(world.Requests, r => r is PublishXmlRequest);
    }

    private static string Written(string path) => path switch
    {
        "create-table" => "Table 'new_created' was created.",
        "update-table" => $"Table '{Table}' was updated.",
        "create-column" => $"Column 'new_text' was created on '{Table}'.",
        "update-column" => $"Column 'new_name' was updated on '{Table}'.",
        "update-status-label" => $"Column 'statuscode' was updated on '{Table}'.",
        "add-statusreason" => "Status reason 'A' was added with value ",
        "update-statusreason" => "Status reason 1 was updated (label).",
        "remove-statusreason" => $"Status reason 1 was removed from '{Table}'.",
        "add-column-option" => "Option 'A' was added with value ",
        "update-column-option" => $"Option 1 on '{Table}.new_pick' was updated (label).",
        "remove-column-option" => $"Option 1 was removed from '{Table}.new_pick'.",
        _ => throw new ArgumentOutOfRangeException(nameof(path))
    };

    private static void AssertUnknown(PpdsException error, string interruption)
    {
        Assert.Contains(interruption, error.Message);
        Assert.Contains("Dataverse may still finish it, so whether it was", error.Message);
        Assert.Contains("is unknown.", error.Message);
    }

    private static FaultException<OrganizationServiceFault> Fault(string message)
        => new(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040203), Message = message }, message);

    /// <summary>An offline environment that answers the reads each operation needs, stores labels, and lets a test decide what a write does.</summary>
    private sealed class World
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource _allReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public World(TimeSpan? answerAfterCancellation = null)
        {
            var client = new Mock<IPooledClient>(MockBehavior.Strict);
            client.Setup(c => c.DisposeAsync()).Returns(() =>
            {
                if (++Returned == Leases) _allReturned.TrySetResult();
                return ValueTask.CompletedTask;
            });
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>())).ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                var row = new Entity(((QueryExpression)query).EntityName);
                row["publisherid"] = new EntityReference("publisher", Guid.NewGuid());
                row["customizationprefix"] = "new";
                row["customizationoptionvalueprefix"] = 10000;
                return new EntityCollection([row]);
            });
            client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .Returns<OrganizationRequest, CancellationToken>((request, _) => Answer(request));
            LabelWriteStore.Attach(client).KeepColor = color => KeepColor(color);

            var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
            pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).Returns(() =>
            {
                OnLease?.Invoke(Leases + 1);
                Leases++;
                return Task.FromResult(client.Object);
            });
            var cache = new Mock<ICachedMetadataProvider>();
            cache.Setup(c => c.InvalidateAll()).Callback(() => CacheCleared++);
            cache.Setup(c => c.InvalidateEntity(It.IsAny<string>())).Callback(() => CacheCleared++);
            cache.Setup(c => c.InvalidateEntityList()).Callback(() => CacheCleared++);
            cache.Setup(c => c.InvalidateGlobalOptionSets()).Callback(() => CacheCleared++);
            Service = new DataverseMetadataAuthoringService(pool.Object, new SchemaValidator(), new InactiveFakeShakedownGuard(),
                cacheProvider: cache.Object, baseLanguage: new FixedOrganizationBaseLanguage(1033))
            {
                AnswerAfterCancellation = answerAfterCancellation ?? TimeSpan.FromMilliseconds(1)
            };
        }

        public DataverseMetadataAuthoringService Service { get; }
        public Func<OrganizationRequest, Task<OrganizationResponse>>? OnWrite { get; set; }
        public Func<Task<OrganizationResponse>>? OnPublish { get; set; }
        public Action<int>? OnLease { get; set; }
        public Func<string, string?> KeepColor { get; init; } = color => color;
        public int Leases { get; private set; }
        public int Returned { get; private set; }
        public int CacheCleared { get; private set; }
        public Task AllReturned => _allReturned.Task;
        public List<OrganizationRequest> Requests { get; } = [];
        public IEnumerable<OrganizationRequest> Writes => Requests.Where(IsWrite);

        public void Cancel() => _cancellation.Cancel();
        public Task RunAsync(string path, bool publish = false) => Operations[path](Service, publish, _cancellation.Token);

        public Task RunCancelledDuringWriteAsync(string path)
        {
            OnWrite = async request => { Cancel(); await Task.Delay(20); return Respond(request); };
            return RunAsync(path);
        }

        public static bool IsWrite(OrganizationRequest request)
            => request is not PublishXmlRequest && !request.RequestName.StartsWith("Retrieve", StringComparison.Ordinal);

        private int _readBacks;

        /// <summary>True while a lease after the write is for a read-back, so that the next one after them is the publish.</summary>
        public bool NextIsReadBack(string path)
            => _readBacks++ < path switch { "create-table" => 2, "update-table" or "update-column" or "remove-statusreason" or "remove-column-option" => 0, _ => 1 };

        private Task<OrganizationResponse> Answer(OrganizationRequest request)
        {
            Requests.Add(request);
            if (request is PublishXmlRequest)
                return OnPublish?.Invoke() ?? Task.FromResult<OrganizationResponse>(new PublishXmlResponse());
            if (IsWrite(request))
                return OnWrite?.Invoke(request) ?? Task.FromResult(Respond(request));
            return Task.FromResult(Read(request));
        }

        public static OrganizationResponse Respond(OrganizationRequest request) => request switch
        {
            CreateEntityRequest => new CreateEntityResponse { Results = { ["EntityId"] = Guid.NewGuid(), ["AttributeId"] = Guid.NewGuid() } },
            CreateAttributeRequest => new CreateAttributeResponse { Results = { ["AttributeId"] = Guid.NewGuid() } },
            InsertStatusValueRequest i => new InsertStatusValueResponse { Results = { ["NewOptionValue"] = i.Value!.Value } },
            InsertOptionValueRequest i => new InsertOptionValueResponse { Results = { ["NewOptionValue"] = i.Value ?? 5 } },
            _ => new OrganizationResponse()
        };

        private OrganizationResponse Read(OrganizationRequest request) => request switch
        {
            RetrieveEntityRequest r => new RetrieveEntityResponse { Results = { ["EntityMetadata"] = new EntityMetadata { LogicalName = r.LogicalName, MetadataId = Guid.NewGuid() } } },
            RetrieveAttributeRequest r => new RetrieveAttributeResponse { Results = { ["AttributeMetadata"] = Attribute(r.LogicalName) } },
            RetrieveOptionSetRequest r => new RetrieveOptionSetResponse { Results = { ["OptionSetMetadata"] = new OptionSetMetadata(Options<OptionMetadata>()) { Name = r.Name, IsGlobal = true, MetadataId = Guid.NewGuid() } } },
            RetrieveEntityKeyRequest r => new RetrieveEntityKeyResponse { Results = { ["EntityKeyMetadata"] = new EntityKeyMetadata { LogicalName = r.LogicalName, MetadataId = Guid.NewGuid() } } },
            RetrieveRelationshipRequest r => new RetrieveRelationshipResponse
            {
                Results =
                {
                    ["RelationshipMetadata"] = new OneToManyRelationshipMetadata
                    {
                        SchemaName = r.Name, MetadataId = Guid.NewGuid(),
                        CascadeConfiguration = new CascadeConfiguration
                        {
                            Assign = CascadeType.Cascade, Delete = CascadeType.RemoveLink, Merge = CascadeType.Cascade,
                            Reparent = CascadeType.Cascade, Share = CascadeType.Cascade, Unshare = CascadeType.Cascade
                        }
                    }
                }
            },
            RetrieveDependenciesForDeleteRequest => new RetrieveDependenciesForDeleteResponse { Results = { ["EntityCollection"] = new EntityCollection() } },
            _ => throw new InvalidOperationException("Unexpected request: " + request.RequestName)
        };

        private static OptionMetadataCollection Options<T>() where T : OptionMetadata, new()
            => new([new T { Value = 1, Label = new Label("Open", 1033) }, new T { Value = 2, Label = new Label("Closed", 1033) }]);

        private AttributeMetadata Attribute(string logicalName)
        {
            AttributeMetadata attribute = logicalName switch
            {
                "statuscode" => new StatusAttributeMetadata { OptionSet = new OptionSetMetadata(new OptionMetadataCollection([new StatusOptionMetadata { Value = 1, State = 0, Label = new Label("Open", 1033) }])) },
                "statecode" => new StateAttributeMetadata { OptionSet = new OptionSetMetadata(Options<StateOptionMetadata>()) },
                "new_pick" => new PicklistAttributeMetadata { OptionSet = new OptionSetMetadata(Options<OptionMetadata>()) { IsGlobal = false } },
                _ => new StringAttributeMetadata { MaxLength = 100 }
            };
            attribute.LogicalName = attribute.SchemaName = logicalName;
            attribute.MetadataId = Guid.NewGuid();
            typeof(AttributeMetadata).GetProperty(nameof(AttributeMetadata.EntityLogicalName))!.SetValue(attribute, Table);
            if (logicalName == "statuscode")
                typeof(AttributeMetadata).GetProperty(nameof(AttributeMetadata.AttributeType))!.SetValue(attribute, AttributeTypeCode.Status);
            return attribute;
        }
    }
}
