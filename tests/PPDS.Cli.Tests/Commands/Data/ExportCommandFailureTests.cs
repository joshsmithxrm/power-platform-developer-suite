using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// A failed <c>data export</c> says that no file was written and names each table that failed and why (#2087).
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class ExportCommandFailureTests
{
    private const string OutputPath = "/exports/n1.zip";

    private static ExportResult FailedResult() => new()
    {
        Success = false,
        EntityResults = new[]
        {
            new EntityExportResult { EntityLogicalName = "account", Success = false, ErrorMessage = "account.revenue refused" },
            new EntityExportResult { EntityLogicalName = "contact", Success = true, RecordCount = 2 }
        },
        Errors = new[]
        {
            new MigrationError { Phase = MigrationPhase.Exporting, EntityLogicalName = "contact", Message = "M2M relationship 'contactleads' export failed: denied" },
            new MigrationError { Phase = MigrationPhase.Exporting, EntityLogicalName = "account", Message = "account.revenue refused" }
        }
    };

    [Theory]
    [InlineData(OutputFormat.Json, false, false, false)]
    [InlineData(OutputFormat.Json, true, true, false)]
    [InlineData(OutputFormat.Text, false, true, false)]
    [InlineData(OutputFormat.Text, true, false, false)]
    [InlineData(OutputFormat.Json, true, false, true)]
    [InlineData(OutputFormat.Text, false, false, true)]
    public async Task FailedReadStopsPublicationAndReportsOnce(
        OutputFormat format, bool existing, bool bounded, bool failLaterProgress)
    {
        var directory = Directory.CreateTempSubdirectory("ppds-export-");
        var output = Path.Combine(directory.FullName, "export.zip");
        byte[] prior = [0x50, 0x4b, 0x03, 0x04, 0x17];
        try
        {
            if (existing) await File.WriteAllBytesAsync(output, prior);
            var (code, stdout, stderr) = await ExportAsync(output, format, failAccount: true, bounded, failLaterProgress);

            Assert.Equal(2, code);
            if (existing) Assert.Equal(prior, await File.ReadAllBytesAsync(output));
            else Assert.False(File.Exists(output));
            Assert.Empty(directory.GetFiles("*.tmp"));
            Assert.DoesNotContain("Writing output file", stderr);
            Assert.DoesNotContain("Export completed", stderr);
            Assert.Contains("No output file was written", stderr);
            Assert.Contains("Any existing file", stderr);
            Assert.Contains("left unchanged", stderr);
            Assert.Equal(2, stderr.Split("account.revenue refused").Length);
            if (format == OutputFormat.Json)
            {
                // Parse the whole stream. A preceding log line or a second document must fail.
                using var document = JsonDocument.Parse(stdout);
                var root = document.RootElement;
                Assert.False(root.GetProperty("success").GetBoolean());
                var error = root.GetProperty("error");
                Assert.Equal("Data.ExportFailed", error.GetProperty("code").GetString());
                Assert.Equal(output, error.GetProperty("target").GetString());
                Assert.Contains("Any existing file", error.GetProperty("message").GetString());
                var item = Assert.Single(root.GetProperty("results").EnumerateArray());
                Assert.Equal("account", item.GetProperty("name").GetString());
                Assert.Equal("account.revenue refused", item.GetProperty("error").GetProperty("message").GetString());

                var events = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
                var terminal = Assert.Single(events, e => e.GetProperty("phase").GetString() is "complete" or "error");
                Assert.Equal("error", terminal.GetProperty("phase").GetString());
                Assert.Equal(events[^1], terminal);
            }
            else
            {
                Assert.Empty(stdout);
                Assert.Equal(2, stderr.Split("ERROR:").Length);
                Assert.Contains("account: account.revenue refused", stderr);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task SuccessfulReadsPublishTheArchiveAndReturnSuccess()
    {
        var directory = Directory.CreateTempSubdirectory("ppds-export-");
        var output = Path.Combine(directory.FullName, "export.zip");
        try
        {
            var (code, _, stderr) = await ExportAsync(output, OutputFormat.Text, failAccount: false, bounded: false);

            Assert.Equal(0, code);
            Assert.DoesNotContain("ERROR:", stderr);
            using var archive = ZipFile.OpenRead(output);
            Assert.NotNull(archive.GetEntry("data.xml"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ASuccessfulExport_WritesItsCountsToStdout()
    {
        var directory = Directory.CreateTempSubdirectory("ppds-export-");
        var output = Path.Combine(directory.FullName, "export.zip");
        try
        {
            var (code, stdout, _) = await ExportAsync(output, OutputFormat.Json, failAccount: false, bounded: false);

            Assert.Equal(0, code);
            using var result = JsonDocument.Parse(stdout);
            Assert.True(result.RootElement.GetProperty("success").GetBoolean());
            var data = result.RootElement.GetProperty("data");
            Assert.Equal(output, data.GetProperty("outputPath").GetString());
            Assert.Equal(2, data.GetProperty("entitiesExported").GetInt32());
            Assert.Equal(2, data.GetProperty("recordsExported").GetInt32());
            Assert.Equal(["account", "contact"], data.GetProperty("entities").EnumerateArray().Select(e => e.GetProperty("entity").GetString()));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(OutputFormat.Json, true)]
    [InlineData(OutputFormat.Json, false)]
    [InlineData(OutputFormat.Text, false)]
    public void AnErrorThatStopsTheCommand_IsTheResult_WithItsCode(OutputFormat format, bool byUser)
    {
        using var cancellation = new CancellationTokenSource();
        if (byUser) cancellation.Cancel();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var (previousOut, previousError) = (Console.Out, Console.Error);
        int exit;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            exit = DataCommandFailure.Report(new TaskCanceledException(), "Export",
                ServiceFactory.CreateProgressReporter(format, "Export"), format, debug: false, cancellation.Token);
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }

        // A cancellation that nobody asked for is a request without an answer.
        var code = byUser ? "Operation.Cancelled" : "Connection.Timeout";
        Assert.Equal(byUser ? 2 : 4, exit);
        if (format == OutputFormat.Json)
        {
            using var result = JsonDocument.Parse(stdout.ToString());
            Assert.Equal(code, result.RootElement.GetProperty("error").GetProperty("code").GetString());
            using var line = JsonDocument.Parse(stderr.ToString());
            Assert.Equal("error", line.RootElement.GetProperty("phase").GetString());
        }
        else
        {
            Assert.Empty(stdout.ToString());
            Assert.Contains($"  Code: {code}", stderr.ToString());
        }
    }

    private sealed class FailingProgress(IProgressReporter inner) : IProgressReporter
    {
        public bool Triggered { get; private set; }
        public string OperationName { get => inner.OperationName; set => inner.OperationName = value; }

        public void Report(ProgressEventArgs args)
        {
            if (args.Message == "Exporting M2M relationships...")
            {
                Triggered = true;
                throw new IOException("Progress unavailable");
            }
            inner.Report(args);
        }

        public void Complete(MigrationResult result) => inner.Complete(result);
        public void Error(Exception exception, string? context = null) => inner.Error(exception, context);
        public void Reset() => inner.Reset();
    }

    // Exercise the production stage, schema reader, reporter and archive writer without a profile.
    private static async Task<(int Code, string Stdout, string Stderr)> ExportAsync(
        string output, OutputFormat format, bool failAccount, bool bounded, bool failLaterProgress = false)
    {
        var schema = Path.ChangeExtension(output, ".xml");
        await File.WriteAllTextAsync(schema, """
            <entities>
              <entity name="contact"><fields><field name="contactid" type="uniqueidentifier" /></fields></entity>
              <entity name="account"><fields><field name="accountid" type="uniqueidentifier" /></fields></entity>
            </entities>
            """);
        var reads = new List<string>();
        EntityCollection Read(QueryBase query)
        {
            var fetch = XElement.Parse(((FetchExpression)query).Query);
            if (fetch.Attribute("aggregate") != null) return new EntityCollection();
            var name = fetch.Element("entity")!.Attribute("name")!.Value;
            reads.Add(name);
            if (failAccount && name == "account") throw new InvalidOperationException("account.revenue refused");
            return new EntityCollection(new List<Entity> { new(name, Guid.NewGuid()) });
        }

        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
            .Returns((QueryBase q) => Task.FromResult(Read(q)));
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns((QueryBase q, CancellationToken _) => Task.FromResult(Read(q)));
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var logger = new Mock<ILogger<ParallelExporter>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns((LogLevel level) => level >= LogLevel.Warning);
        var exporter = new ParallelExporter(pool.Object, new CmtSchemaReader(), new CmtDataWriter(), logger: logger.Object);
        var options = new ExportOptions { DegreeOfParallelism = 1, MaxRecordsPerEntity = bounded ? 5 : null };
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var (previousOut, previousError) = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var reporter = ServiceFactory.CreateProgressReporter(format, "Export");
            var failing = failLaterProgress ? new FailingProgress(reporter) : null;
            var code = await ExportCommand.RunExportStageAsync(exporter, schema, output, options,
                failing ?? reporter, format, CancellationToken.None);
            if (failing != null) Assert.True(failing.Triggered);
            Assert.Contains("contact", reads);
            Assert.Contains("account", reads);
            // The default profile also sends Warning and higher logs to stderr.
            Assert.DoesNotContain(logger.Invocations, call => call.Method.Name == "Log" &&
                call.Arguments[0] is LogLevel level && level >= LogLevel.Warning);
            return (code, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    [Theory]
    [InlineData(false, "accountleads", "timed out")]
    [InlineData(true, "document", "I/O")]
    public async Task FailedRelatedRead_PreservesContextAcrossOutputs(bool file, string name, string reason)
    {
        var directory = Directory.CreateTempSubdirectory("ppds-related-");
        try
        {
            var table = new EntitySchema
            {
                LogicalName = "account",
                PrimaryIdField = "accountid",
                Fields = [new FieldSchema { LogicalName = "accountid", Type = "uniqueidentifier" }]
            };
            if (file)
                table.Fields = table.Fields.Append(new FieldSchema { LogicalName = name, Type = "file" }).ToArray();
            else
                table.Relationships = [new RelationshipSchema
                    { Name = name, IsManyToMany = true, Entity2 = "lead", IntersectEntity = name }];
            var client = new Mock<IPooledClient>();
            EntityCollection Read(QueryBase query)
            {
                var fetch = XElement.Parse(((FetchExpression)query).Query);
                if (fetch.Attribute("aggregate") != null) return new EntityCollection();
                if (fetch.Element("entity")!.Attribute("name")!.Value == name)
                    throw new TimeoutException("Synthetic provider detail");
                return new EntityCollection(new List<Entity> { new("account", Guid.NewGuid()) });
            }
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
                .Returns((QueryBase q) => Task.FromResult(Read(q)));
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .Returns((QueryBase q, CancellationToken _) => Task.FromResult(Read(q)));
            client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Synthetic provider detail"));
            client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
            var pool = new Mock<IDataverseConnectionPool>();
            pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(client.Object);
            var exporter = new ParallelExporter(pool.Object, new CmtSchemaReader(), new CmtDataWriter(),
                fileTransferHelper: new FileColumnTransferHelper(pool.Object));
            var path = Path.Combine(directory.FullName, "export.zip");
            using var stderr = new StringWriter();
            var original = Console.Error;
            ExportResult result;
            try
            {
                Console.SetError(stderr);
                result = await exporter.ExportAsync(new MigrationSchema { Entities = [table] }, path,
                    new ExportOptions { IncludeFileData = file }, ServiceFactory.CreateProgressReporter(OutputFormat.Text, "Export"));
            }
            finally { Console.SetError(original); }

            Assert.False(result.Success);
            Assert.Empty(directory.GetFiles());
            using var stdout = new StringWriter();
            ExportCommand.WriteFailure(ExportCommand.BuildFailure(result, path), OutputFormat.Json, stdout);
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
            foreach (var output in new[] { stderr.ToString(), stdout.ToString() })
            {
                Assert.Contains(name, output);
                Assert.Contains(reason, output);
                Assert.DoesNotContain("Synthetic provider detail", output);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void FailureIsCodedAndNamesEachFailedTable()
    {
        var failure = ExportCommand.BuildFailure(FailedResult(), OutputPath);

        Assert.False(failure.Success);
        Assert.Equal(ErrorCodes.Data.ExportFailed, failure.Error!.Code);
        Assert.Contains("no file was written to " + OutputPath, failure.Error.Message);
        Assert.Contains("2 table(s) could not be read completely: account, contact.", failure.Error.Message);
        Assert.Equal(new[] { "account", "contact" }, failure.Results!.Select(r => r.Name));
        Assert.All(failure.Results!, r => Assert.Equal(ErrorCodes.Data.ExportFailed, r.Error!.Code));
        Assert.Equal("account.revenue refused", failure.Results![0].Error!.Message);
    }

    [Fact]
    public void ErrorsWithoutATableAreReportedAsTheExport()
    {
        var result = new ExportResult
        {
            Success = false,
            Errors = new[] { new MigrationError { Phase = MigrationPhase.Exporting, Message = "disk full" } }
        };

        var failure = ExportCommand.BuildFailure(result, OutputPath);

        Assert.EndsWith("left unchanged. disk full", failure.Error!.Message);
        Assert.Equal(ExportCommand.NoTableItemName, Assert.Single(failure.Results!).Name);
    }

    [Fact]
    public void JsonOutputCarriesTheCodeAndEachFailedTableOnStdout()
    {
        var stdout = new StringWriter();

        ExportCommand.WriteFailure(ExportCommand.BuildFailure(FailedResult(), OutputPath), OutputFormat.Json, stdout);

        using var json = JsonDocument.Parse(stdout.ToString());
        var root = json.RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal("Data.ExportFailed", root.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(OutputPath, root.GetProperty("error").GetProperty("target").GetString());
        var results = root.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(new[] { "account", "contact" }, results.Select(r => r.GetProperty("name").GetString()));
        Assert.Equal("account.revenue refused", results[0].GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void TextOutputAddsNothingToWhatTheReporterPrinted()
    {
        // With text output the exporter's progress reporter has already said, once on stderr, that no file was
        // written and named each table and why (ParallelExporterFailedTableTests); the command adds nothing.
        var stdout = new StringWriter();

        ExportCommand.WriteFailure(ExportCommand.BuildFailure(FailedResult(), OutputPath), OutputFormat.Text, stdout);

        Assert.Equal(string.Empty, stdout.ToString());
    }

}
