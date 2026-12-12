using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Migration.Schema;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// What <c>data schema</c> reports after connecting, driven in-process with the real schema generator over a fake
/// connection pool (#2088: "Generating schema for N entities..." was reported twice, once by the command and once by
/// the generator).
/// </summary>
public class SchemaCommandProgressTests
{
    private sealed class RecordingReporter : IProgressReporter
    {
        public List<string> Messages { get; } = new();
        public string OperationName { get; set; } = "";
        public void Report(ProgressEventArgs args) => Messages.Add(args.Message ?? "");
        public void Complete(MigrationResult result) { }
        public void Error(Exception exception, string? context = null) => Messages.Add("error: " + context);
        public void Reset() { }
    }

    private static (ServiceProvider Provider, Mock<ICmtSchemaWriter> Writer) Services(
        params AttributeMetadataDto[] columns)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) =>
            {
                var response = new RetrieveEntityResponse();
                response.Results["EntityMetadata"] =
                    new EntityMetadata { LogicalName = ((RetrieveEntityRequest)request).LogicalName };
                return response;
            });

        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(
                It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);

        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetAttributesAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(columns);

        var writer = new Mock<ICmtSchemaWriter>();

        var provider = new ServiceCollection()
            .AddSingleton<ISchemaGenerator>(new DataverseSchemaGenerator(pool.Object))
            .AddSingleton(writer.Object)
            .AddSingleton(metadata.Object)
            .BuildServiceProvider();
        return (provider, writer);
    }

    private static readonly FileInfo Output = new(Path.Combine(Path.GetTempPath(), "schema-progress-test.xml"));

    [Theory]
    [InlineData(new[] { "account" }, null, null, "Generating schema for 1 entities...")]
    [InlineData(new[] { "account", "contact" }, null, null, "Generating schema for 2 entities...")]
    [InlineData(new[] { "account" }, "name,accountnumber", null, "Generating schema for 1 entities... (include: name,accountnumber)")]
    [InlineData(new[] { "account" }, null, "description", "Generating schema for 1 entities... (exclude: description)")]
    public async Task Generating_schema_is_reported_once_with_the_option_text(
        string[] entities, string? include, string? exclude, string expected)
    {
        var (provider, writer) = Services();
        await using var _ = provider;
        var reporter = new RecordingReporter();
        var options = new SchemaGeneratorOptions
        {
            IncludeAttributes = include?.Split(','),
            ExcludeAttributes = exclude?.Split(','),
        };

        var exit = await SchemaCommand.GenerateAndWriteAsync(
            provider, entities.ToList(), Output, options, Mock.Of<IOutputWriter>(), reporter, CancellationToken.None);

        exit.Should().Be(ExitCodes.Success);
        reporter.Messages.Where(m => m.StartsWith("Generating schema", StringComparison.Ordinal))
            .Should().Equal(expected);
        reporter.Messages[0].Should().Be(expected);
        reporter.Messages[1].Should().Be("Retrieving metadata for account...");
        writer.Verify(w => w.WriteAsync(It.IsAny<MigrationSchema>(), Output.FullName, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Generating_schema_is_reported_once_with_a_filter()
    {
        var (provider, _) = Services(new AttributeMetadataDto
        {
            LogicalName = "statecode", DisplayName = "statecode", SchemaName = "statecode", AttributeType = "State",
        });
        await using var __ = provider;
        var reporter = new RecordingReporter();
        var options = new SchemaGeneratorOptions
        {
            EntityFilters = new Dictionary<string, string>
            {
                ["account"] = FilterTranspiler.TranspileToFetchXmlFilter("account", "NOT (statecode = 0)"),
            },
        };

        var exit = await SchemaCommand.GenerateAndWriteAsync(
            provider, new List<string> { "account" }, Output, options, Mock.Of<IOutputWriter>(), reporter,
            CancellationToken.None);

        exit.Should().Be(ExitCodes.Success);
        reporter.Messages.Count(m => m.StartsWith("Generating schema", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task A_filter_refused_by_the_column_check_generates_and_writes_nothing()
    {
        var (provider, writer) = Services(new AttributeMetadataDto
        {
            LogicalName = "revenue", DisplayName = "revenue", SchemaName = "revenue", AttributeType = "Money",
        });
        await using var _ = provider;
        var reporter = new RecordingReporter();
        var output = new Mock<IOutputWriter>();
        var options = new SchemaGeneratorOptions
        {
            EntityFilters = new Dictionary<string, string>
            {
                ["account"] = FilterTranspiler.TranspileToFetchXmlFilter("account", "revenue = '1,5'"),
            },
        };

        var exit = await SchemaCommand.GenerateAndWriteAsync(
            provider, new List<string> { "account" }, Output, options, output.Object, reporter, CancellationToken.None);

        exit.Should().Be(ExitCodes.InvalidArguments);
        reporter.Messages.Should().BeEmpty();
        output.Verify(o => o.WriteError(It.Is<StructuredError>(e =>
            e.Code == ErrorCodes.Validation.InvalidValue && e.Target == "--filter" && e.Message.Contains("'1,5'"))),
            Times.Once);
        writer.Verify(w => w.WriteAsync(It.IsAny<MigrationSchema>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
