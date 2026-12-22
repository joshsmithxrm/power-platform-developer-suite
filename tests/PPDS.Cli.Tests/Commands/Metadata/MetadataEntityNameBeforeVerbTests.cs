using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata.Authoring;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Metadata;

/// <summary>
/// #1651: 'metadata entity &lt;name&gt; &lt;verb&gt;' binds &lt;name&gt; to the parent's read-lookup
/// argument, which no verb reads. It must be refused at parse time, before any service call.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class MetadataEntityNameBeforeVerbTests
{
    /// <summary>Each entity verb with arguments that parse cleanly once the misplaced name is removed.</summary>
    public static TheoryData<string, string, string> Verbs => new()
    {
        { "create", "--solution MySol --name new_gadget --display-name Gadget --plural-name Gadgets --ownership UserOwned", "--name <schema name>" },
        { "update", "new_gadget --solution MySol --display-name Renamed", "'entity update <entity>') or pass --entity <entity>" },
        { "delete", "new_gadget --solution MySol --force", "'entity delete <entity>') or pass --entity <entity>" },
        { "add-statusreason", "new_gadget --label Active2 --state Active --solution MySol", "'entity add-statusreason <entity>') or pass --entity <entity>" },
        { "list-statusreasons", "new_gadget", "'entity list-statusreasons <entity>') or pass --entity <entity>" },
        { "update-statusreason", "new_gadget --value 5 --new-label Renamed", "'entity update-statusreason <entity>') or pass --entity <entity>" },
        { "remove-statusreason", "new_gadget --value 5 --force", "'entity remove-statusreason <entity>') or pass --entity <entity>" },
    };

    [Theory]
    [MemberData(nameof(Verbs))]
    public async Task NameBeforeVerb_IsRefusedAtParseTime_WithoutAnyServiceCall(string verb, string rest, string supportedForm)
    {
        var service = new Mock<IMetadataAuthoringService>(MockBehavior.Strict);
        var providerCalls = 0;
        Task<ServiceProvider> Provider(CancellationToken _)
        {
            providerCalls++;
            return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(service.Object).BuildServiceProvider());
        }

        var args = $"entity new_widget {verb} {rest}".Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var parsed = MetadataCommandGroup.Create(Provider).Parse(args);

        // The misplaced name is the only problem with the command line, and it is reported.
        var error = Assert.Single(parsed.Errors);
        Assert.Equal(verb, parsed.CommandResult.Command.Name);
        Assert.Contains($"A name placed before the verb ('entity new_widget {verb}') is not supported.", error.Message);
        Assert.Contains(supportedForm, error.Message);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldError = Console.Error;
        int exit;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            exit = await parsed.InvokeAsync();
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }

        // System.CommandLine's parse-error exit code, the same as every other usage error on these verbs.
        Assert.Equal(1, exit);
        Assert.Contains("is not supported", stderr.ToString());
        Assert.Equal(0, providerCalls);
        Assert.Empty(service.Invocations);
    }

    [Fact]
    public async Task EntityCreate_SupportedForm_StillCreatesTheTableNamedByName()
    {
        var service = new Mock<IMetadataAuthoringService>(MockBehavior.Strict);
        CreateTableRequest? sent = null;
        service.Setup(s => s.CreateTableAsync(It.IsAny<CreateTableRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns((CreateTableRequest r, IMetadataAuthoringProgressReporter? _, CancellationToken _) =>
            {
                sent = r;
                return Task.FromResult(new CreateTableResult { LogicalName = "new_gadget", ValidationMessages = [] });
            });
        var providerCalls = 0;
        Task<ServiceProvider> Provider(CancellationToken _)
        {
            providerCalls++;
            return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(service.Object)
                .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
                .BuildServiceProvider());
        }

        var parsed = MetadataCommandGroup.Create(Provider).Parse(
            ["entity", "create", "--solution", "MySol", "--name", "new_gadget", "--display-name", "Gadget", "--plural-name", "Gadgets", "--ownership", "UserOwned"]);
        Assert.Empty(parsed.Errors);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldError = Console.Error;
        int exit;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            exit = await parsed.InvokeAsync();
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }

        Assert.Equal(0, exit);
        Assert.Equal(1, providerCalls);
        Assert.NotNull(sent);
        Assert.Equal("new_gadget", sent!.SchemaName);
        Assert.Equal("MySol", sent.SolutionUniqueName);
    }

    [Fact]
    public void EntityUpdate_SupportedForms_StillParse()
    {
        var command = MetadataCommandGroup.Create(_ => throw new InvalidOperationException("Parsing must not connect."));

        Assert.Empty(command.Parse(["entity", "update", "new_gadget", "--solution", "MySol", "--display-name", "Renamed"]).Errors);
        Assert.Empty(command.Parse(["entity", "update", "--entity", "new_gadget", "--solution", "MySol", "--display-name", "Renamed"]).Errors);
    }

    [Fact]
    public void EntityReadLookup_StillAcceptsTheName()
    {
        var command = MetadataCommandGroup.Create(_ => throw new InvalidOperationException("Parsing must not connect."));

        var parsed = command.Parse(["entity", "account"]);

        Assert.Empty(parsed.Errors);
        Assert.Equal("entity", parsed.CommandResult.Command.Name);
    }
}
