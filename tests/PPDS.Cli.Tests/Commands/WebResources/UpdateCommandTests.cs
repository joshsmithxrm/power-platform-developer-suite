using System.CommandLine;
using System.ServiceModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.WebResources;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.WebResources;

/// <summary>
/// Tests for 'ppds webresources update': its arguments (#1207, AC-WR-59), and that it does not overwrite a change made
/// since it read the resource (#2278). The latter run the real service over a fake client, so no sign-in can start.
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public class UpdateCommandTests
{
    private readonly Command _command = UpdateCommand.Create();

    [Fact]
    public void Create_CommandNameIsUpdate()
    {
        Assert.Equal("update", _command.Name);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("file")]
    public void Create_HasArgument(string argumentName)
    {
        Assert.NotNull(_command.Arguments.FirstOrDefault(a => a.Name == argumentName));
    }

    [Fact]
    public void Create_HasPublishOption()
    {
        Assert.NotNull(_command.Options.FirstOrDefault(o => o.Name == "--publish"));
    }

    [Fact]
    public void Parse_ValidArgs_HasNoErrors()
    {
        var result = _command.Parse("hsl_vet_icon.svg icon.svg --publish");
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_MissingFile_HasErrors()
    {
        var result = _command.Parse("hsl_vet_icon.svg");
        Assert.NotEmpty(result.Errors);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(5, false)] // A binary type goes the same way.
    public async Task Update_SendsTheRowVersionItRead(int type, bool byId)
    {
        var client = ClientReturning(type, "444");

        var (exit, error) = await RunAsync(client, byId ? Id.ToString() : Name);

        Assert.True(exit == ExitCodes.Success, error);
        client.Verify(c => c.ExecuteAsync(It.Is<UpdateRequest>(r => r.Target.Id == Id && r.Target.RowVersion == "444"
            && r.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.RetrieveMultipleAsync(It.Is<QueryBase>(q => ((QueryExpression)q).ColumnSet.Columns.Contains("versionnumber")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Update_ChangedSinceItWasRead_IsRefused()
    {
        var client = ClientReturning(3, "444");
        client.Setup(c => c.ExecuteAsync(It.IsAny<UpdateRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = ConditionalUpdate.ConcurrencyVersionMismatch }));

        var (exit, error) = await RunAsync(client, Name);

        Assert.Equal(ExitCodes.PreconditionFailed, exit);
        Assert.Contains("changed by someone else since it was read. Nothing was written.", error);
        Assert.DoesNotContain("Updated web resource", error);
    }

    [Fact]
    public async Task Update_WithoutARowVersion_WritesNothing()
    {
        var client = ClientReturning(3, rowVersion: null);

        var (exit, error) = await RunAsync(client, Name);

        Assert.Equal(ExitCodes.PreconditionFailed, exit);
        Assert.Contains("without a row version. Nothing was written.", error);
        client.Verify(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private const string Name = "new_/app.js";
    private static readonly Guid Id = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static Mock<IPooledClient> ClientReturning(int type, string? rowVersion)
    {
        var row = new Entity(WebResource.EntityLogicalName, Id)
        {
            RowVersion = rowVersion,
            [WebResource.Fields.Name] = Name,
            [WebResource.Fields.WebResourceType] = new OptionSetValue(type),
        };
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([row]));
        return client;
    }

    private static async Task<(int Exit, string Error)> RunAsync(Mock<IPooledClient> client, string name)
    {
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var service = new WebResourceService(pool.Object, new Mock<ISolutionService>().Object,
            new InactiveFakeShakedownGuard(), NullLogger<WebResourceService>.Instance);

        var file = Path.GetTempFileName();
        using var error = new StringWriter();
        var oldError = Console.Error;
        Console.SetError(error);
        try
        {
            var exit = await UpdateCommand.ExecuteAsync(name, file, publish: false, profile: null, environment: null,
                new GlobalOptionValues { OutputFormat = OutputFormat.Text }, CancellationToken.None,
                connect: _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
                    .AddSingleton<IWebResourceService>(service)
                    .AddSingleton(new ResolvedConnectionInfo
                    {
                        Profile = new AuthProfile { Name = "test" },
                        EnvironmentUrl = "https://example.invalid",
                    })
                    .BuildServiceProvider()));
            return (exit, error.ToString());
        }
        finally
        {
            Console.SetError(oldError);
            File.Delete(file);
        }
    }
}
