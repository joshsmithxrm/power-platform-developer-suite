using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using Xunit;

namespace PPDS.Migration.Tests.Export;

/// <summary>An exported file keeps the name Dataverse stores it under, so that an import uploads it with that name.</summary>
[Trait("Category", "Unit")]
public sealed class ParallelExporterFileNameTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ppds-export-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("Contract 2026.pdf", "Contract 2026.pdf")]
    [InlineData(null, "new_contract.bin")]
    public async Task ExportedFile_KeepsItsStoredName(string? stored, string expected)
    {
        var row = new Entity("new_demo", Guid.NewGuid()) { ["new_contract"] = Guid.NewGuid() };
        var client = new Mock<IPooledClient>();
        Task<EntityCollection> Rows(QueryBase query) => Task.FromResult(((FetchExpression)query).Query.Contains("aggregate")
            ? new EntityCollection()
            : new EntityCollection(new List<Entity> { row }));
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>())).Returns(Rows);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns((QueryBase query, CancellationToken _) => Rows(query));
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) =>
            {
                var response = new OrganizationResponse();
                if (request.RequestName == "DownloadBlock")
                {
                    response.Results["Data"] = new byte[] { 1, 2, 3 };
                }
                else
                {
                    response.Results["FileContinuationToken"] = "token";
                    response.Results["FileSizeInBytes"] = 3L;
                    if (stored != null) response.Results["FileName"] = stored;
                }

                return response;
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var schema = new MigrationSchema
        {
            Entities = new[]
            {
                new EntitySchema
                {
                    LogicalName = "new_demo",
                    PrimaryIdField = "new_demoid",
                    Fields = new[] { new FieldSchema { LogicalName = "new_contract", Type = "file" } }
                }
            }
        };
        var path = Path.Combine(_directory, "files.zip");
        var exporter = new ParallelExporter(pool.Object, new CmtSchemaReader(), new CmtDataWriter(), new JsonDataWriter(),
            fileTransferHelper: new FileColumnTransferHelper(pool.Object));

        var result = await exporter.ExportAsync(schema, path, new ExportOptions { IncludeFileData = true });

        Assert.True(result.Success);
        var data = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(path);
        Assert.Equal(expected, Assert.Single(data.FileData["new_demo"]).FileName);
    }
}
