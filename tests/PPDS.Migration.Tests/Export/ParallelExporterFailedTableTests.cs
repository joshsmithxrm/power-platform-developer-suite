using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Migration.Tests.Export;

/// <summary>
/// An export in which a table cannot be read leaves no archive at the output path (#2087).
/// </summary>
public sealed class ParallelExporterFailedTableTests : IDisposable
{
    private const string RefusedMessage = "A System.FormatException was thrown while converting the input value to attribute 'account.revenue'.";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-export-" + Guid.NewGuid().ToString("N"));

    public ParallelExporterFailedTableTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private string OutputPath => Path.Combine(_directory, "n1.zip");

    [Theory]
    [InlineData(ExportDataFormat.Cmt)]
    [InlineData(ExportDataFormat.Json)]
    public async Task FailedTableLeavesNoArchiveAndNamesTheTable(ExportDataFormat format)
    {
        var harness = new Harness(entity => entity == "account" ? throw Refused() : Rows(entity, 2));
        var progress = new RecordingProgress();

        var result = await harness.Exporter.ExportAsync(
            Schema(Entity("account"), Entity("contact")), OutputPath,
            new ExportOptions { Format = format, DegreeOfParallelism = 1 }, progress);

        Assert.False(result.Success);
        Assert.False(File.Exists(OutputPath));
        Assert.Empty(Directory.GetFiles(_directory));
        Assert.Null(result.OutputPath);
        var error = Assert.Single(result.Errors);
        Assert.Equal("account", error.EntityLogicalName);
        Assert.Contains("account.revenue", error.Message);
        Assert.Contains(result.EntityResults, r => r.EntityLogicalName == "contact" && r.Success);

        var completed = Assert.Single(progress.Completed);
        Assert.False(completed.Success);
        Assert.Equal("account", Assert.Single(completed.Errors).EntityLogicalName);
        Assert.Contains(progress.Messages, m => m.StartsWith("No output file was written", StringComparison.Ordinal) && m.Contains("(account)"));
    }

    [Fact]
    public async Task FailedTableLeavesAnExistingFileUnchanged()
    {
        File.WriteAllText(OutputPath, "previous archive");
        var harness = new Harness(_ => throw Refused());

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.False(result.Success);
        Assert.Equal("previous archive", File.ReadAllText(OutputPath));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task FailedRelationshipLeavesNoArchive()
    {
        var account = Entity("account");
        account.Relationships = new[]
        {
            new RelationshipSchema { Name = "accountleads", IsManyToMany = true, Entity2 = "lead", IntersectEntity = "accountleads" }
        };
        var harness = new Harness(entity => entity == "accountleads" ? throw Refused() : Rows(entity, 1));

        var result = await harness.Exporter.ExportAsync(Schema(account), OutputPath);

        Assert.False(result.Success);
        Assert.False(File.Exists(OutputPath));
        Assert.Empty(Directory.GetFiles(_directory));
        Assert.Contains("accountleads", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task CompleteExportReplacesTheFileAndLeavesNoTemporaryFile()
    {
        File.WriteAllText(OutputPath, "previous archive");
        var harness = new Harness(entity => Rows(entity, 2));

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account"), Entity("contact")), OutputPath);

        Assert.True(result.Success);
        Assert.Equal(OutputPath, result.OutputPath);
        Assert.Equal(new[] { OutputPath }, Directory.GetFiles(_directory));
        using var archive = ZipFile.OpenRead(OutputPath);
        Assert.Contains(archive.Entries, e => e.FullName == "data.xml");
    }

    [Fact]
    public async Task WriterFailureLeavesNoPartialFileAndAnExistingFileUnchanged()
    {
        File.WriteAllText(OutputPath, "previous archive");
        var writer = new Mock<ICmtDataWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns(async (MigrationData _, string path, IProgressReporter? _, CancellationToken _) =>
            {
                await File.WriteAllTextAsync(path, "half an archive");
                throw new IOException("disk full");
            });
        var harness = new Harness(entity => Rows(entity, 1), writer.Object);

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.False(result.Success);
        Assert.Equal("previous archive", File.ReadAllText(OutputPath));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task CancelledWriteLeavesNoPartialFile()
    {
        var writer = new Mock<ICmtDataWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns(async (MigrationData _, string path, IProgressReporter? _, CancellationToken _) =>
            {
                await File.WriteAllTextAsync(path, "half an archive");
                throw new OperationCanceledException();
            });
        var harness = new Harness(entity => Rows(entity, 1), writer.Object);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath));

        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task UnboundedAndBoundedFailuresReportTheTableTheSameWay()
    {
        foreach (var options in new[] { new ExportOptions(), new ExportOptions { MaxRecordsPerEntity = 10 } })
        {
            var harness = new Harness(_ => throw Refused());

            var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath, options);

            Assert.False(result.Success);
            Assert.False(File.Exists(OutputPath));
            Assert.Null(result.OutputPath);
            Assert.Equal("account", Assert.Single(result.Errors).EntityLogicalName);
        }
    }

    private static FaultException<OrganizationServiceFault> Refused() =>
        new(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040203), Message = RefusedMessage }, RefusedMessage);

    private static EntityCollection Rows(string entity, int count) =>
        new(Enumerable.Range(0, count).Select(_ => new Entity(entity, Guid.NewGuid())).ToList()) { MoreRecords = false };

    private static EntitySchema Entity(string name) => new()
    {
        LogicalName = name,
        PrimaryIdField = name + "id",
        Fields = new[] { new FieldSchema { LogicalName = name + "id", Type = "uniqueidentifier" } }
    };

    private static MigrationSchema Schema(params EntitySchema[] entities) => new() { Entities = entities };

    private sealed class RecordingProgress : IProgressReporter
    {
        public List<string> Messages { get; } = new();
        public List<MigrationResult> Completed { get; } = new();
        public string OperationName { get; set; } = "Export";

        public void Report(ProgressEventArgs args)
        {
            if (!string.IsNullOrEmpty(args.Message))
                lock (Messages) Messages.Add(args.Message);
        }

        public void Complete(MigrationResult result) => Completed.Add(result);
        public void Error(Exception exception, string? context = null) { }
        public void Reset() { }
    }

    private sealed class Harness
    {
        public ParallelExporter Exporter { get; }

        public Harness(Func<string, EntityCollection> rows, ICmtDataWriter? writer = null)
        {
            EntityCollection Answer(QueryBase query)
            {
                var xml = XDocument.Parse(((FetchExpression)query).Query);
                // Record-count queries: answer with no count so every table is read sequentially.
                if (xml.Root!.Attribute("aggregate") != null)
                    return new EntityCollection();
                return rows((string)xml.Root.Element("entity")!.Attribute("name")!);
            }

            var client = new Mock<IPooledClient>();
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
                .Returns((QueryBase query) => Task.FromResult(Answer(query)));
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .Returns((QueryBase query, CancellationToken _) => Task.FromResult(Answer(query)));
            client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
            var pool = new Mock<IDataverseConnectionPool>();
            pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(client.Object);

            Exporter = new ParallelExporter(pool.Object, new CmtSchemaReader(), writer ?? new CmtDataWriter(), new JsonDataWriter());
        }
    }
}
