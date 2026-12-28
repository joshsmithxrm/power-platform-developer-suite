using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.WebResources;

/// <summary>
/// #2010 for pull and push: a failed read is never taken for "does not exist" or "no conflict", so pull reports an
/// error instead of skipping the resource as having no content, and push never writes (and never creates) after a
/// read it could not complete. Runs the real sync service over the real <see cref="WebResourceService"/> and a fake
/// pooled client, so every Dataverse request the two make is observed.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WebResourceSyncReadFailureTests : IDisposable
{
    private const string EnvUrl = "https://org.crm.dynamics.com";
    private const string Name = "new_/scripts/app.js";
    private static readonly Guid Id = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTime ModifiedOn = new(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ppds-2010-sync-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IPooledClient> _client = new(MockBehavior.Strict);
    private readonly WebResourceSyncService _sync;

    // What the fake environment does with each read.
    private Exception? _contentReadFailure;
    private Exception? _modifiedOnReadFailure;
    private string? _modifiedOnIncompleteReply;
    private Exception? _metadataReadFailure;
    private Exception? _listFailure;
    private bool _goneFromServer;

    public WebResourceSyncReadFailureTests()
    {
        Directory.CreateDirectory(_folder);

        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
        _client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns((QueryBase q, CancellationToken _) => Task.FromResult(Answer((QueryExpression)q)));
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() => _contentReadFailure is { } failure
                ? Task.FromException<OrganizationResponse>(failure)
                : Task.FromResult<OrganizationResponse>(Draft("alert('server');")));
        _client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new UpdateResponse());
        _client.Setup(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var service = new WebResourceService(pool.Object, new Mock<ISolutionService>().Object,
            new InactiveFakeShakedownGuard(), NullLogger<WebResourceService>.Instance);
        _sync = new WebResourceSyncService(service, NullLogger<WebResourceSyncService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
    }

    private string LocalFile => Path.Combine(_folder, "new_", "scripts", "app.js");

    public static TheoryData<string> Kinds => new()
    {
        "throttled: number of requests",
        "sign-in expired (raw fault)",
        "missing privilege (PrivilegeDenied fault)",
        "sign-in expired (pooled client)",
        "connection: HTTP request failed",
        "connection: no token, network error hidden",
        "timeout",
        "timeout: HTTP request cancelled by its own timer",
        "other Dataverse fault",
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Pull_FailedList_SaysWhatCouldNotBeRead_AndCreatesNothing(string kind)
    {
        _listFailure = WebResourceContentReadFailureTests.Make(kind);

        var error = await Assert.ThrowsAnyAsync<PpdsException>(() => _sync.PullAsync(PullOpts(), null));

        Assert.Contains("the list of web resources", error.UserMessage);
        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Pull_FailedUnpublishedRead_IsAnError_NotASkipForNoContent(string kind)
    {
        _contentReadFailure = WebResourceContentReadFailureTests.Make(kind);

        var result = await _sync.PullAsync(PullOpts(), null);

        var error = Assert.Single(result.Errors);
        Assert.Equal(Name, error.Name);
        Assert.Contains("the unpublished content of the web resource", error.Error);
        Assert.DoesNotContain(result.Skipped, s => s.Reason == "no content");
        Assert.Empty(result.Pulled);
        Assert.False(File.Exists(LocalFile));
    }

    [Fact]
    public async Task Pull_IncompleteDraftReply_IsAnError_AndCreatesNoLocalFile()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetrieveUnpublishedResponse());

        var result = await _sync.PullAsync(PullOpts(), null);

        Assert.Equal(Name, Assert.Single(result.Errors).Name);
        Assert.Empty(result.Skipped);
        Assert.Empty(result.Pulled);
        Assert.False(File.Exists(LocalFile));
        VerifyNoWrite();
    }

    [Fact]
    public async Task Pull_TextDraftWithoutContent_IsAnError_NotASkipOrAnEmptyFile()
    {
        // #2084: an existing text resource whose draft reply lacks its content.
        var row = Row();
        var response = new RetrieveUnpublishedResponse();
        response.Results["Entity"] = row;
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var result = await _sync.PullAsync(PullOpts(), null);

        var error = Assert.Single(result.Errors);
        Assert.Equal(Name, error.Name);
        Assert.Contains("without its content", error.Error);
        Assert.Empty(result.Skipped);
        Assert.Empty(result.Pulled);
        Assert.False(File.Exists(LocalFile));
        VerifyNoWrite();
    }

    public static TheoryData<string> FailedReReads => new()
    {
        "timeout",
        "throttled: number of requests",
        "missing content",
        "null reply",
        "entity-less reply",
    };

    [Theory]
    [MemberData(nameof(FailedReReads))]
    public async Task Pull_FailedReadOfAPulledResource_LeavesTheLocalFileAndItsTrackingUnchanged(string kind)
    {
        var first = await _sync.PullAsync(PullOpts(), null);
        Assert.Single(first.Pulled);
        var before = await File.ReadAllTextAsync(LocalFile);
        var trackedBefore = (await WebResourceTrackingFile.ReadAsync(_folder, CancellationToken.None))!.Resources[Name];

        switch (kind)
        {
            case "missing content":
                var noContent = new RetrieveUnpublishedResponse();
                noContent.Results["Entity"] = Row();
                _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(noContent);
                break;
            case "null reply":
                _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((OrganizationResponse)null!);
                break;
            case "entity-less reply":
                _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new RetrieveUnpublishedResponse());
                break;
            default:
                _contentReadFailure = WebResourceContentReadFailureTests.Make(kind);
                break;
        }

        // --overwrite: the pull would overwrite the file if the read succeeded.
        var result = await _sync.PullAsync(PullOpts(force: true), null);

        Assert.Equal(Name, Assert.Single(result.Errors).Name);
        Assert.Empty(result.Pulled);
        Assert.Equal(before, await File.ReadAllTextAsync(LocalFile));
        var trackedAfter = (await WebResourceTrackingFile.ReadAsync(_folder, CancellationToken.None))!.Resources[Name];
        Assert.Equal(trackedBefore, trackedAfter);
        VerifyNoWrite();
    }

    /// <summary>#2534: the file held replacement characters and the pull reported success.</summary>
    [Fact]
    public async Task Pull_DraftThatIsNotUtf8_IsAnError_AndCreatesNoLocalFile()
    {
        var draft = Draft(string.Empty);
        ((Entity)draft.Results["Entity"])[WebResource.Fields.Content] = Convert.ToBase64String(System.Text.Encoding.Latin1.GetBytes("alert('Größe');"));
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(draft);

        var result = await _sync.PullAsync(PullOpts(), null);

        var error = Assert.Single(result.Errors);
        Assert.Equal(Name, error.Name);
        Assert.Contains("not valid UTF-8 text", error.Error);
        Assert.Empty(result.Pulled);
        Assert.False(File.Exists(LocalFile));
    }

    [Fact]
    public async Task Pull_EmptyText_IsPulledAsAnEmptyFile()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveUnpublishedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Draft(string.Empty));

        var result = await _sync.PullAsync(PullOpts(), null);

        Assert.Empty(result.Errors);
        Assert.Equal(Name, Assert.Single(result.Pulled).Name);
        Assert.True(File.Exists(LocalFile));
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(LocalFile));
    }

    [Fact]
    public async Task Pull_ResourceDeletedBeforeItsRead_IsSkipped_NotAnError()
    {
        _contentReadFailure = WebResourceContentReadFailureTests.DoesNotExist();

        var result = await _sync.PullAsync(PullOpts(), null);

        Assert.Contains(result.Skipped, s => s.Name == Name && s.Reason == "no content");
        Assert.Empty(result.Errors);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Push_FailedConflictRead_WritesNothing(string kind)
    {
        await PullThenEditAsync();
        _modifiedOnReadFailure = WebResourceContentReadFailureTests.Make(kind);

        var result = await _sync.PushAsync(PushOpts(overwriteConflicts: false), null);

        Assert.Contains(result.Errors, e => e.Name == Name && e.Error.Contains("the modified time of the web resource"));
        Assert.Empty(result.Pushed);
        Assert.Empty(result.Conflicts);
        VerifyNoWrite();
    }

    [Fact]
    public async Task Push_TimedOutConflictReadWithInnerFault_DoesNotWriteOrReportADeletion()
    {
        await PullThenEditAsync();
        _modifiedOnReadFailure = new InvalidOperationException("Read failed",
            new TimeoutException("Timed out", WebResourceContentReadFailureTests.DoesNotExist()));

        var result = await _sync.PushAsync(PushOpts(overwriteConflicts: false), null);

        var error = Assert.Single(result.Errors);
        Assert.Equal(Name, error.Name);
        Assert.Contains("timed out", error.Error);
        Assert.Contains("the modified time of the web resource", error.Error);
        Assert.Empty(result.Pushed);
        Assert.Empty(result.Conflicts);
        VerifyNoWrite();
    }

    /// <summary>
    /// #2084, the conflict check of <c>ppds webresources push</c> (PushCommand runs this sync service): a modified-time
    /// reply that is null, lacks the time or is for another record is a per-resource error, never a conflict
    /// ("deleted" or "changed") and never a write, with or without <c>--dry-run</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(IncompleteConflictReads))]
    public async Task Push_IncompleteConflictRead_IsAnError_NotAConflict_AndWritesNothing(string kind, bool dryRun)
    {
        await PullThenEditAsync();
        _modifiedOnIncompleteReply = kind;

        var result = await _sync.PushAsync(new PushOptions(_folder, EnvUrl, false, false, dryRun, false), null);

        var error = Assert.Single(result.Errors);
        Assert.Equal(Name, error.Name);
        Assert.Contains("the modified time of the web resource", error.Error);
        Assert.Empty(result.Pushed);
        Assert.Empty(result.Conflicts);
        VerifyNoWrite();
    }

    public static TheoryData<string, bool> IncompleteConflictReads => new()
    {
        { "null collection", false },
        { "row without modifiedon", false },
        { "row with null modifiedon", false },
        { "modifiedon of the wrong kind", false },
        { "row for another id", false },
        { "row for another table", false },
        { "null collection", true },
        { "row without modifiedon", true },
    };

    [Fact]
    public async Task Push_ResourceGoneFromServer_IsAConflict_NotACreate()
    {
        await PullThenEditAsync();
        _goneFromServer = true;

        var result = await _sync.PushAsync(PushOpts(overwriteConflicts: false), null);

        Assert.Contains(result.Conflicts, c => c.Name == Name);
        Assert.Empty(result.Pushed);
        VerifyNoWrite();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Push_OverwriteConflicts_FailedReadBeforeTheWrite_WritesNothing(string kind)
    {
        await PullThenEditAsync();
        _metadataReadFailure = WebResourceContentReadFailureTests.Make(kind);

        var result = await _sync.PushAsync(PushOpts(overwriteConflicts: true), null);

        var error = Assert.Single(result.Errors);
        Assert.Equal(Name, error.Name);
        Assert.Contains("the web resource", error.Error);
        Assert.Empty(result.Pushed);
        VerifyNoWrite();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Push_FailedUpload_SaysWhenTheChangeMayHaveBeenMade(bool unanswered)
    {
        await PullThenEditAsync();
        var failure = new TimeoutException("no answer");
        // The pooled client sets this on a write that Dataverse did not answer.
        if (unanswered) failure.Data[ExceptionMapper.WriteNotAnsweredKey] = true;
        _client.Setup(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var result = await _sync.PushAsync(PushOpts(overwriteConflicts: true), null);

        var error = Assert.Single(result.Errors);
        Assert.StartsWith("no answer", error.Error);
        Assert.Equal(unanswered, error.Error.Contains("may have been made", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Push_OverwriteConflicts_ResourceGoneFromServer_IsNotFound_NotACreate()
    {
        await PullThenEditAsync();
        _goneFromServer = true;

        var result = await _sync.PushAsync(PushOpts(overwriteConflicts: true), null);

        Assert.Contains(result.Errors, e => e.Name == Name && e.Error == "Web resource not found.");
        Assert.Empty(result.Pushed);
        VerifyNoWrite();
    }

    [Fact]
    public async Task Push_RowVersionMismatchReportsConflictAndRestoresTracking()
    {
        await PullThenEditAsync();
        var before = (await WebResourceTrackingFile.ReadAsync(_folder))!;
        _client.Setup(c => c.ExecuteAsync(It.Is<UpdateRequest>(r => r.Target.RowVersion == "444"
                && r.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.ServiceModel.FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = -2147088254 }));

        var result = await _sync.PushAsync(PushOpts(overwriteConflicts: false), null);

        Assert.Equal(Name, Assert.Single(result.Conflicts).Name);
        Assert.Empty(result.Pushed);
        Assert.Empty(result.Errors);
        var after = (await WebResourceTrackingFile.ReadAsync(_folder))!;
        Assert.Equal(before.Resources[Name], after.Resources[Name]);
    }

    [Fact]
    public async Task Push_ReadsSucceed_Writes()
    {
        // Control for the tests above: the same setup does write when every read succeeds.
        await PullThenEditAsync();

        var result = await _sync.PushAsync(PushOpts(overwriteConflicts: false), null);

        Assert.Contains(result.Pushed, p => p.Name == Name);
        _client.Verify(c => c.ExecuteAsync(It.Is<UpdateRequest>(r => r.Target.Id == Id && r.Target.RowVersion == "444" && r.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches), It.IsAny<CancellationToken>()), Times.Once);
    }

    private async Task PullThenEditAsync()
    {
        var pulled = await _sync.PullAsync(PullOpts(), null);
        Assert.Single(pulled.Pulled);
        await File.WriteAllTextAsync(LocalFile, "alert('local edit');");
    }

    private void VerifyNoWrite()
    {
        _client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.ExecuteAsync(It.IsAny<CreateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private PullOptions PullOpts(bool force = false) => new(_folder, EnvUrl, null, null, null, null, false, force);

    private PushOptions PushOpts(bool overwriteConflicts) => new(_folder, EnvUrl, overwriteConflicts, false, false, false);

    private EntityCollection Answer(QueryExpression query)
    {
        var columns = query.ColumnSet.Columns;

        // GetModifiedOnAsync: the push conflict read and the tracking refresh.
        if (columns.Count == 2 && columns.Contains(WebResource.Fields.ModifiedOn) && columns.Contains("versionnumber"))
        {
            if (_modifiedOnReadFailure is { } failure) throw failure;
            if (_modifiedOnIncompleteReply is { } kind)
            {
                return WebResourceContentReadFailureTests.IncompleteModifiedOnReply(kind, Id)!;
            }
            return _goneFromServer ? new EntityCollection() : new EntityCollection([Row()]);
        }

        // GetAsync: the metadata read UpdateContentAsync makes before it writes.
        if (query.TopCount == 1)
        {
            if (_metadataReadFailure is { } failure) throw failure;
            return _goneFromServer ? new EntityCollection() : new EntityCollection([Row()]);
        }

        // ListAsync.
        if (_listFailure is { } listFailure) throw listFailure;
        return new EntityCollection([Row()]);
    }

    private static Entity Row() => new(WebResource.EntityLogicalName, Id)
    {
        RowVersion = "444",
        [WebResource.Fields.Name] = Name,
        [WebResource.Fields.WebResourceType] = new OptionSetValue(3),
        [WebResource.Fields.IsManaged] = false,
        [WebResource.Fields.ModifiedOn] = ModifiedOn,
    };

    private static RetrieveUnpublishedResponse Draft(string content)
    {
        var entity = Row();
        entity[WebResource.Fields.Content] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(content));
        var response = new RetrieveUnpublishedResponse();
        response.Results["Entity"] = entity;
        return response;
    }
}
