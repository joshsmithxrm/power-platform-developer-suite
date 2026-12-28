using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using Xunit;
using static PPDS.Cli.Tests.Services.Data.ColumnValueTestSupport;

namespace PPDS.Cli.Tests.Services.Data;

/// <summary>
/// A read before a data command writes can be the first request to the environment. When the connection fails there, the
/// code is <c>Connection.Failed</c>, as for a connection that fails elsewhere, and not that of a failed query (#2551).
/// </summary>
[Trait("Category", "Unit")]
public sealed class FailedConnectionCodeTests
{
    private const string Reason = "Failed to create seed after 3 attempts";
    private const string RecordId = "11111111-2222-3333-4444-555555555555";
    private static readonly DataverseConnectionException Failure = new("profile", Reason, new InvalidOperationException());

    private static DataQueryService Query(ICachedMetadataProvider? metadata = null)
        => new(Unreachable(), metadata ?? FilterTestColumns.Provider(), NullLogger<DataQueryService>.Instance);

    private static IDataverseConnectionPool Unreachable()
    {
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Failure);
        return pool.Object;
    }

    private static ICachedMetadataProvider UnreachableMetadata()
    {
        var metadata = new Mock<ICachedMetadataProvider>();
        metadata.Setup(m => m.GetAttributesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(Failure);
        return metadata.Object;
    }

    private static async Task ReadIdFileAsync()
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetEntityAsync("account", false, false, false, false, It.IsAny<CancellationToken>())).ThrowsAsync(Failure);
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, $"accountid\n{RecordId}\n");
            await new RecordIdFileService(metadata.Object, NullLogger<RecordIdFileService>.Instance).ReadIdsAsync(file, "account", null);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static Task CheckExportFilterAsync()
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetAttributesAsync("account", null, It.IsAny<CancellationToken>())).ThrowsAsync(Failure);
        return FilterTranspiler.CheckColumnsAsync(metadata.Object,
            new Dictionary<string, string> { ["account"] = FilterTranspiler.TranspileToFetchXmlFilter("account", "statecode = 0") },
            CancellationToken.None);
    }

    private static readonly Dictionary<string, Func<Task>> Reads = new()
    {
        ["update values"] = () => new DataUpdateValueService(Unreachable()).ConvertSetValuesAsync("account", "name=x"),
        ["currency places"] = () => CurrencyPlacesReader.ReadIfNeededAsync(Unreachable(), [(Currency("revenue", 2, 2), ["1.5"])], CancellationToken.None),
        ["alternate key"] = () => Query().ResolveByAlternateKeyAsync("account", "accountnumber=TEST"),
        ["filter columns"] = () => Query(UnreachableMetadata()).QueryIdsByFilterAsync("account", "name = 'x'", limit: null),
        ["filter records"] = () => Query().QueryIdsByFilterAsync("account", "name = 'x'", limit: null),
        ["preview"] = () => Query().PreviewChangeAsync(new DataChange(DataChangeKind.Delete, "account", [new Entity("account", Guid.Parse(RecordId))])),
        ["batch"] = () => Query().FetchBatchIdsAsync("account", 100),
        ["count"] = () => Query().CountRecordsAsync("account"),
        ["id file"] = ReadIdFileAsync,
        ["export filter"] = CheckExportFilterAsync,
    };

    public static TheoryData<string> Names => new(Reads.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public async Task AReadThatCannotConnect_IsAFailedConnection_AndGivesTheReason(string read)
    {
        var failure = (await Reads[read].Should().ThrowAsync<PpdsException>()).Which;

        failure.ErrorCode.Should().Be(ErrorCodes.Connection.Failed);
        ExceptionMapper.ToExitCode(failure).Should().Be(ExitCodes.ConnectionError);
        failure.UserMessage.Should().Contain(Reason).And.NotContain("does the table exist");
    }
}
