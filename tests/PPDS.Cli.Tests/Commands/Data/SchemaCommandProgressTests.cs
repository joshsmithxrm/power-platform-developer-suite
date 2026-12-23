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

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 6)]
    public async Task The_result_says_what_was_read_and_what_was_not(int missing, int expected)
    {
        var generator = new Mock<ISchemaGenerator>();
        generator.Setup(g => g.GenerateAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<SchemaGeneratorOptions>(), It.IsAny<IProgressReporter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MigrationSchema { Entities = missing == 2 ? [] : [new EntitySchema { LogicalName = "account", Fields = [new FieldSchema { LogicalName = "name" }] }] });
        await using var provider = new ServiceCollection().AddSingleton(generator.Object).AddSingleton(Mock.Of<ICmtSchemaWriter>()).BuildServiceProvider();
        var reporter = new RecordingReporter();
        using var stdout = new StringWriter();

        var exit = await SchemaCommand.GenerateAndWriteAsync(provider, ["Account", "nosuchtable"], Output, new SchemaGeneratorOptions(),
            new JsonOutputWriter(stdout), reporter, CancellationToken.None);

        exit.Should().Be(expected);
        using var result = System.Text.Json.JsonDocument.Parse(stdout.ToString());
        if (missing == 2)
        {
            result.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("Operation.NotFound");
            return;
        }

        var data = result.RootElement.GetProperty("data");
        data.GetProperty("outputPath").GetString().Should().Be(Output.FullName);
        data.GetProperty("entityCount").GetInt32().Should().Be(1);
        data.GetProperty("fieldCount").GetInt32().Should().Be(1);
        data.GetProperty("entitiesNotRead").EnumerateArray().Select(e => e.GetString()).Should().Equal("nosuchtable");
        reporter.Messages.Should().ContainSingle(m => m.StartsWith("Warning: 1 of 2 entities", StringComparison.Ordinal));
    }

    // Not "not found": nothing is known about the table, and a schema without it would look complete.
    [Fact]
    public async Task A_connection_lost_while_a_table_is_read_writes_no_schema()
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns((OrganizationRequest request, CancellationToken _) =>
            {
                var name = ((RetrieveEntityRequest)request).LogicalName;
                if (name == "contact") return Task.FromException<OrganizationResponse>(new HttpRequestException("lost"));
                var response = new RetrieveEntityResponse();
                response.Results["EntityMetadata"] = new EntityMetadata { LogicalName = name };
                return Task.FromResult<OrganizationResponse>(response);
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<PPDS.Dataverse.Client.DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var writer = new Mock<ICmtSchemaWriter>();
        await using var provider = new ServiceCollection().AddSingleton<ISchemaGenerator>(new DataverseSchemaGenerator(pool.Object))
            .AddSingleton(writer.Object).BuildServiceProvider();

        var act = () => SchemaCommand.GenerateAndWriteAsync(provider, ["account", "contact"], Output, new SchemaGeneratorOptions(),
            Mock.Of<IOutputWriter>(), new RecordingReporter(), CancellationToken.None);

        var failure = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        ExceptionMapper.ToExitCode(failure).Should().Be(4);
        writer.VerifyNoOtherCalls();
    }

    private static AttributeMetadataDto Column(string name, string type) => new()
    {
        LogicalName = name, DisplayName = name, SchemaName = name, AttributeType = type,
    };

    /// <summary>The same column name and the same value on two tables; only the tables' metadata differs.</summary>
    private static SchemaGeneratorOptions SameColumnOnTwoTables() => new()
    {
        EntityFilters = new Dictionary<string, string>
        {
            ["account"] = FilterTranspiler.TranspileToFetchXmlFilter("account", "new_amount = '1,5'"),
            ["contact"] = FilterTranspiler.TranspileToFetchXmlFilter("contact", "new_amount = '1,5'"),
        },
    };

    private static (ServiceProvider Provider, Mock<ISchemaGenerator> Generator, Mock<ICmtSchemaWriter> Writer)
        ServicesWithMetadata(Mock<IMetadataQueryService> metadata)
    {
        var generator = new Mock<ISchemaGenerator>();
        var writer = new Mock<ICmtSchemaWriter>();
        var provider = new ServiceCollection()
            .AddSingleton(generator.Object)
            .AddSingleton(writer.Object)
            .AddSingleton(metadata.Object)
            .BuildServiceProvider();
        return (provider, generator, writer);
    }

    [Fact]
    public async Task Each_filter_is_checked_against_its_own_table_when_the_column_name_is_shared()
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetAttributesAsync("account", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Column("new_amount", "String") });
        metadata.Setup(m => m.GetAttributesAsync("contact", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Column("new_amount", "Money") });
        var (provider, generator, writer) = ServicesWithMetadata(metadata);
        await using var _ = provider;
        var reporter = new RecordingReporter();
        var output = new Mock<IOutputWriter>();

        var exit = await SchemaCommand.GenerateAndWriteAsync(
            provider, new List<string> { "account", "contact" }, Output, SameColumnOnTwoTables(), output.Object,
            reporter, CancellationToken.None);

        exit.Should().Be(ExitCodes.InvalidArguments);
        // The text column on account takes '1,5'; only the currency column on contact refuses it.
        output.Verify(o => o.WriteError(It.Is<StructuredError>(e =>
            e.Code == ErrorCodes.Validation.InvalidValue && e.Target == "--filter"
            && e.Message.Contains("filter for 'contact'") && e.Message.Contains("column 'new_amount' with '1,5'"))),
            Times.Once);
        output.VerifyNoOtherCalls();
        metadata.Invocations.Select(i => (string?)i.Arguments[0]).Should().Equal("account", "contact");
        reporter.Messages.Should().BeEmpty();
        generator.VerifyNoOtherCalls();
        writer.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Integer", "new_amount = '1.5'", "compares the whole number column 'new_amount' with '1.5'", "for example new_amount = 1500. ")]
    [InlineData("BigInt", "new_amount NOT IN (1, '+5')", "compares the big whole number column 'new_amount' with '+5'", "for example new_amount = 1500. ")]
    [InlineData("Decimal", "new_amount BETWEEN '1,5' AND 10", "compares the decimal column 'new_amount' with '1,5'", "for example new_amount = 1500.25. ")]
    [InlineData("Double", "NOT (new_amount LIKE 'zq7%')", "uses LIKE on the floating point column 'new_amount'", "for example new_amount >= 1500.25. ")]
    [InlineData("Money", "new_amount LIKE 'zq7%'", "uses LIKE on the currency column 'new_amount'", "for example new_amount >= 1500.25. ")]
    [InlineData("Money", "new_missing = 1", "names the column 'new_missing'", "ppds metadata attributes lead")]
    public async Task A_refusal_on_the_last_of_three_tables_says_what_to_write_and_touches_nothing(
        string type, string lastFilter, string refusal, string recovery)
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetAttributesAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Column("name", "String"), Column("new_amount", type) });
        var (provider, generator, writer) = ServicesWithMetadata(metadata);
        await using var _ = provider;
        var reporter = new RecordingReporter();
        var options = new SchemaGeneratorOptions
        {
            EntityFilters = new Dictionary<string, string>
            {
                ["account"] = FilterTranspiler.TranspileToFetchXmlFilter("account", "name = '+5'"),
                ["contact"] = FilterTranspiler.TranspileToFetchXmlFilter("contact", "new_amount IN (1,5)"),
                ["lead"] = FilterTranspiler.TranspileToFetchXmlFilter("lead", lastFilter),
            },
        };

        var directory = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"ppds-schema-filter-{Guid.NewGuid():N}"));
        try
        {
            var existing = new FileInfo(Path.Combine(directory.FullName, "existing.xml"));
            var missing = new FileInfo(Path.Combine(directory.FullName, "missing.xml"));
            var bytes = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'<', (byte)'a', (byte)'/', (byte)'>', 0x0D, 0x0A };
            File.WriteAllBytes(existing.FullName, bytes);

            foreach (var file in new[] { existing, missing })
            {
                metadata.Invocations.Clear();
                var output = new Mock<IOutputWriter>();

                var exit = await SchemaCommand.GenerateAndWriteAsync(
                    provider, new List<string> { "account", "contact", "lead" }, file, options, output.Object,
                    reporter, CancellationToken.None);

                exit.Should().Be(3);
                var error = output.Invocations.Should().ContainSingle().Which.Arguments[0]
                    .Should().BeOfType<StructuredError>().Which;
                error.Code.Should().Be("Validation.InvalidValue");
                error.Target.Should().Be("--filter");
                error.Message.Should().Contain("filter for 'lead'").And.Contain(refusal).And.Contain(recovery)
                    .And.Contain("the schema file was not written").And.NotContain("zq7");
                metadata.Invocations.Select(i => (string?)i.Arguments[0]).Should().Equal("account", "contact", "lead");
            }

            reporter.Messages.Should().BeEmpty();
            generator.VerifyNoOtherCalls();
            writer.VerifyNoOtherCalls();
            directory.GetFiles().Select(f => f.Name).Should().Equal("existing.xml");
            File.ReadAllBytes(existing.FullName).Should().Equal(bytes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_later_table_whose_columns_cannot_be_read_generates_and_writes_nothing()
    {
        var metadata = new Mock<IMetadataQueryService>();
        metadata.Setup(m => m.GetAttributesAsync("account", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Column("new_amount", "String") });
        metadata.Setup(m => m.GetAttributesAsync("contact", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("metadata unavailable"));
        var (provider, generator, writer) = ServicesWithMetadata(metadata);
        await using var _ = provider;
        var reporter = new RecordingReporter();
        var output = new Mock<IOutputWriter>();

        var act = () => SchemaCommand.GenerateAndWriteAsync(
            provider, new List<string> { "account", "contact" }, Output, SameColumnOnTwoTables(), output.Object,
            reporter, CancellationToken.None);

        // Not an invalid filter value, so it is left to the command's own error handling.
        var ex = (await act.Should().ThrowAsync<PpdsException>()).Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Query.ExecutionFailed);
        ex.UserMessage.Should().Contain("columns of 'contact' could not be read").And.Contain("metadata unavailable");
        metadata.Invocations.Select(i => (string?)i.Arguments[0]).Should().Equal("account", "contact");
        output.VerifyNoOtherCalls();
        reporter.Messages.Should().BeEmpty();
        generator.VerifyNoOtherCalls();
        writer.VerifyNoOtherCalls();
    }
}
