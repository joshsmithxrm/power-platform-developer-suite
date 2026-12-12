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
using PPDS.Migration.Import;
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

        // Reported once, through Error, never as a "completed" export.
        Assert.Empty(progress.Completed);
        var reported = Assert.Single(progress.Errors);
        Assert.StartsWith("No output file was written: 1 table(s) could not be read completely (account).", reported);
        Assert.Contains("  account: " + RefusedMessage, reported);
        Assert.DoesNotContain(progress.Messages, m => m.Contains("No output file", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FileColumnsAreNotDownloadedAfterATableFailed()
    {
        var contact = Entity("contact");
        contact.Fields = new[]
        {
            new FieldSchema { LogicalName = "contactid", Type = "uniqueidentifier" },
            new FieldSchema { LogicalName = "photo", Type = "file" }
        };
        var harness = new Harness(entity => entity == "account" ? throw Refused() : Rows(entity, 2), withFileTransfer: true);

        var result = await harness.Exporter.ExportAsync(
            Schema(Entity("account"), contact), OutputPath,
            new ExportOptions { IncludeFileData = true, DegreeOfParallelism = 1 });

        Assert.False(result.Success);
        Assert.Equal(0, harness.FileRequests);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task FileColumnsAreDownloadedWhenEveryTableWasRead()
    {
        var contact = Entity("contact");
        contact.Fields = new[]
        {
            new FieldSchema { LogicalName = "contactid", Type = "uniqueidentifier" },
            new FieldSchema { LogicalName = "photo", Type = "file" }
        };
        var harness = new Harness(entity => Rows(entity, 2), withFileTransfer: true);

        var result = await harness.Exporter.ExportAsync(
            Schema(contact), OutputPath, new ExportOptions { IncludeFileData = true });

        Assert.True(result.Success);
        Assert.Equal(2, harness.FileRequests);
    }

    [Fact]
    public async Task WriteFailureNamesTheOutputPathNotTheTemporaryFile()
    {
        var writer = new Mock<ICmtDataWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns((MigrationData _, string path, IProgressReporter? _, CancellationToken _) =>
                throw new IOException($"No space left on device : '{path}'"));
        var harness = new Harness(entity => Rows(entity, 1), writer.Object);

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.False(result.Success);
        var message = Assert.Single(result.Errors).Message;
        Assert.Contains(OutputPath, message);
        Assert.DoesNotContain(".tmp", message);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [UnixFact]
    public async Task FolderThatAllowsNoNewFilesIsNamedInTheError()
    {
        File.WriteAllText(OutputPath, "previous archive");
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            if (CanCreateFileIn(_directory))
                return; // running with privileges that ignore the folder's mode; nothing to check here

            var harness = new Harness(entity => Rows(entity, 1));

            var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

            Assert.False(result.Success);
            var message = Assert.Single(result.Errors).Message;
            Assert.Contains($"in the folder {_directory} ", message);
            Assert.Contains("does not allow creating files", message);
            Assert.DoesNotContain(".tmp", message);
            Assert.Equal("previous archive", File.ReadAllText(OutputPath));
        }
        finally
        {
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [UnixFact]
    public async Task ReplacedArchiveKeepsTheExistingPermissions()
    {
        File.WriteAllText(OutputPath, "previous archive");
        var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(OutputPath, ownerOnly);
        var harness = new Harness(entity => Rows(entity, 1));

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.True(result.Success);
        Assert.Equal(ownerOnly, File.GetUnixFileMode(OutputPath));
        using var archive = ZipFile.OpenRead(OutputPath);
        Assert.Contains(archive.Entries, e => e.FullName == "data.xml");
    }

    [UnixFact]
    public async Task SymbolicLinkAtOutputPathKeepsPointingToItsTarget()
    {
        var targetDirectory = Directory.CreateDirectory(Path.Combine(_directory, "archives")).FullName;
        var target = Path.Combine(targetDirectory, "real.zip");
        File.WriteAllText(target, "previous archive");
        File.CreateSymbolicLink(OutputPath, target);
        var harness = new Harness(entity => Rows(entity, 1));

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.True(result.Success);
        Assert.Equal(target, new FileInfo(OutputPath).LinkTarget);
        using (var archive = ZipFile.OpenRead(target))
            Assert.Contains(archive.Entries, e => e.FullName == "data.xml");
        Assert.Equal(new[] { target }, Directory.GetFiles(targetDirectory));
    }

    private static bool CanCreateFileIn(string directory)
    {
        var probe = Path.Combine(directory, "probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A fact that runs only where Unix file modes and symbolic links apply.</summary>
    private sealed class UnixFactAttribute : FactAttribute
    {
        public UnixFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Unix file modes and symbolic links only.";
        }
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
        public List<string> Errors { get; } = new();
        public string OperationName { get; set; } = "Export";

        public void Report(ProgressEventArgs args)
        {
            if (!string.IsNullOrEmpty(args.Message))
                lock (Messages) Messages.Add(args.Message);
        }

        public void Complete(MigrationResult result) => Completed.Add(result);
        public void Error(Exception exception, string? context = null) => Errors.Add(exception.Message);
        public void Reset() { }
    }

    private sealed class Harness
    {
        private int _fileRequests;

        public ParallelExporter Exporter { get; }

        /// <summary>File-column download requests sent (InitializeFileBlocksDownload).</summary>
        public int FileRequests => _fileRequests;

        public Harness(Func<string, EntityCollection> rows, ICmtDataWriter? writer = null, bool withFileTransfer = false)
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
            client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .Returns((OrganizationRequest _, CancellationToken _) =>
                {
                    Interlocked.Increment(ref _fileRequests);
                    var response = new OrganizationResponse();
                    response.Results["FileContinuationToken"] = "token";
                    response.Results["FileSizeInBytes"] = 0L;
                    return Task.FromResult(response);
                });
            client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
            var pool = new Mock<IDataverseConnectionPool>();
            pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(client.Object);

            Exporter = new ParallelExporter(pool.Object, new CmtSchemaReader(), writer ?? new CmtDataWriter(), new JsonDataWriter(),
                fileTransferHelper: withFileTransfer ? new FileColumnTransferHelper(pool.Object) : null);
        }
    }
}
