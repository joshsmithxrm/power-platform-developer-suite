using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Metadata.Models;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Metadata;

/// <summary>
/// #2000: 'metadata optionset &lt;name&gt; &lt;verb&gt;' binds &lt;name&gt; to the parent's read-lookup
/// argument, which no verb reads, so the verb acted on the set named by --name. It must be refused
/// at parse time, before any connection or service call.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class MetadataOptionSetNameBeforeVerbTests
{
    private const string Misplaced = "new_x";

    /// <summary>Each optionset verb with arguments that parse cleanly once the misplaced name is removed.</summary>
    public static TheoryData<string, string, string> Verbs => new()
    {
        { "create", "--solution S --name new_y --display-name Z --options A,B", "'optionset create --name <schema name> ...'" },
        { "update", "--solution S --name new_y --display-name Z", "'optionset update --name <option set> ...'" },
        { "delete", "--solution S --name new_y --force", "'optionset delete --name <option set> ...'" },
        { "add-option", "--solution S --name new_y --label L", "'optionset add-option --name <option set> ...'" },
        { "update-option", "--solution S --name new_y --value 1 --new-label L", "'optionset update-option --name <option set> ...'" },
        { "remove-option", "--solution S --name new_y --value 1 --force", "'optionset remove-option --name <option set> ...'" },
        { "reorder", "--solution S --name new_y --order 2,1", "'optionset reorder --name <option set> ...'" },
    };

    /// <summary>The deprecated 'choice' verbs with arguments that parse cleanly on their own.</summary>
    public static TheoryData<string, string> ChoiceVerbs => new()
    {
        { "create", "--solution S --name new_y --display-name Z --options A=1,B=2" },
        { "update", "--solution S --name new_y --display-name Z" },
        { "delete", "--solution S --name new_y --force" },
        { "add-option", "--solution S --name new_y --label L" },
        { "update-option", "--solution S --name new_y --value 1 --label L" },
        { "remove-option", "--solution S --name new_y --value 1 --force" },
        { "reorder", "--solution S --name new_y --order 2,1" },
    };

    [Theory]
    [MemberData(nameof(Verbs))]
    public async Task NameBeforeVerb_IsRefusedAtParseTime_WithoutAnyServiceCall(string verb, string rest, string supportedForm)
    {
        var (provider, calls, authoring, query) = StrictProvider();
        var parsed = MetadataCommandGroup.Create(provider).Parse(Split($"optionset {Misplaced} {verb} {rest}"));

        // The misplaced name is the only problem with the command line, and it is reported.
        var error = Assert.Single(parsed.Errors);
        Assert.Equal(verb, parsed.CommandResult.Command.Name);
        Assert.Contains($"A name placed before the verb ('optionset {Misplaced} {verb}') is not supported.", error.Message);
        Assert.Contains(supportedForm, error.Message);

        var (exit, _, stderr) = await InvokeCaptured(parsed);

        // System.CommandLine's parse-error exit code, the same as every other usage error on these verbs.
        Assert.Equal(1, exit);
        Assert.Contains("is not supported", stderr);
        Assert.Equal(0, calls());
        Assert.Empty(authoring.Invocations);
        Assert.Empty(query.Invocations);
    }

    [Theory]
    [MemberData(nameof(Verbs))]
    public void NameBeforeVerb_IsRefusedThroughTheRealRootCommand(string verb, string rest, string _)
    {
        var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: true)
            .Parse(Split($"metadata optionset {Misplaced} {verb} {rest}"));

        var error = Assert.Single(parsed.Errors);
        Assert.Equal(verb, parsed.CommandResult.Command.Name);
        Assert.Contains($"('optionset {Misplaced} {verb}') is not supported", error.Message);
    }

    [Theory]
    [MemberData(nameof(ChoiceVerbs))]
    public async Task DeprecatedChoice_HasNoPositional_AndRefusesANameBeforeTheVerb(string verb, string rest)
    {
        var (provider, calls, authoring, query) = StrictProvider();
        var command = MetadataCommandGroup.Create(provider);

        // The supported form parses cleanly, so the only error below comes from the misplaced name.
        Assert.Empty(command.Parse(Split($"choice {verb} {rest}")).Errors);
        Assert.DoesNotContain(command.Subcommands.Single(c => c.Name == "choice").Arguments, _ => true);

        var parsed = command.Parse(Split($"choice {Misplaced} {verb} {rest}"));
        Assert.NotEmpty(parsed.Errors);
        Assert.Contains(parsed.Errors, e => e.Message.Contains(Misplaced, StringComparison.Ordinal));

        var (exit, _, _) = await InvokeCaptured(parsed);

        Assert.Equal(1, exit);
        Assert.Equal(0, calls());
        Assert.Empty(authoring.Invocations);
        Assert.Empty(query.Invocations);
    }

    [Fact]
    public async Task OptionSetReadLookup_StillReadsTheNamedSet()
    {
        var query = new Mock<IMetadataQueryService>(MockBehavior.Strict);
        query.Setup(q => q.GetOptionSetAsync(Misplaced, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OptionSetMetadataDto { Name = Misplaced, DisplayName = "X", OptionSetType = "Picklist", IsGlobal = true });

        var parsed = MetadataCommandGroup.Create(_ => Task.FromResult(ConnectedServices().AddSingleton(query.Object).BuildServiceProvider()))
            .Parse(["optionset", Misplaced]);
        Assert.Empty(parsed.Errors);
        Assert.Equal("optionset", parsed.CommandResult.Command.Name);

        var (exit, stdout, _) = await InvokeCaptured(parsed);

        Assert.Equal(0, exit);
        Assert.Contains($"Option Set: {Misplaced}", stdout);
        query.Verify(q => q.GetOptionSetAsync(Misplaced, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OptionSetUpdate_SupportedForm_StillUpdatesTheSetNamedByName()
    {
        var authoring = new Mock<IMetadataAuthoringService>(MockBehavior.Strict);
        UpdateGlobalChoiceRequest? sent = null;
        authoring.Setup(s => s.UpdateGlobalChoiceAsync(It.IsAny<UpdateGlobalChoiceRequest>(), It.IsAny<IMetadataAuthoringProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Callback((UpdateGlobalChoiceRequest r, IMetadataAuthoringProgressReporter? _, CancellationToken _) => sent = r)
            .ReturnsAsync(MetadataLabelWriteResult.None);

        var parsed = MetadataCommandGroup.Create(_ => Task.FromResult(ConnectedServices().AddSingleton(authoring.Object).BuildServiceProvider()))
            .Parse(Split("optionset update --solution S --name new_y --display-name Z"));
        Assert.Empty(parsed.Errors);

        var (exit, _, _) = await InvokeCaptured(parsed);

        Assert.Equal(0, exit);
        Assert.NotNull(sent);
        Assert.Equal("new_y", sent!.Name);
        Assert.Equal("S", sent.SolutionUniqueName);
    }

    /// <summary>
    /// Every command in the real CLI tree that takes a positional argument and also has subcommands must refuse
    /// an argument placed before a subcommand: otherwise the argument is silently dropped, as in #1651 and #2000.
    /// </summary>
    [Fact]
    public void EveryParentWithAPositionalAndSubcommands_RefusesANameBeforeEachVerb()
    {
        var root = PPDS.Cli.Program.CreateRootCommand(includeInternal: true);
        var parents = new List<string>();

        foreach (var (path, command) in Walk(root, []))
        {
            if (command.Arguments.Count == 0 || command.Subcommands.Count == 0)
                continue;

            parents.Add(string.Join(' ', path));
            foreach (var verb in command.Subcommands)
            {
                var parsed = root.Parse([.. path, Misplaced, verb.Name]);
                Assert.True(
                    parsed.Errors.Any(e => e.Message.Contains("is not supported", StringComparison.Ordinal)),
                    $"'{string.Join(' ', path)} {Misplaced} {verb.Name}' is not refused.");
            }
        }

        // The check found the two command groups built this way; a new one must be guarded the same way.
        Assert.Equal(["metadata entity", "metadata optionset"], parents.Order(StringComparer.Ordinal));
    }

    private static IEnumerable<(string[] Path, Command Command)> Walk(Command command, string[] path)
    {
        foreach (var child in command.Subcommands)
        {
            string[] childPath = [.. path, child.Name];
            yield return (childPath, child);
            foreach (var descendant in Walk(child, childPath))
                yield return descendant;
        }
    }

    private static string[] Split(string commandLine) => commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static IServiceCollection ConnectedServices() => new ServiceCollection().AddEnvironmentConfirmation()
        .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" });

    private static (Func<CancellationToken, Task<ServiceProvider>> Provider, Func<int> Calls, Mock<IMetadataAuthoringService> Authoring, Mock<IMetadataQueryService> Query) StrictProvider()
    {
        var authoring = new Mock<IMetadataAuthoringService>(MockBehavior.Strict);
        var query = new Mock<IMetadataQueryService>(MockBehavior.Strict);
        var calls = 0;
        Task<ServiceProvider> Provider(CancellationToken _)
        {
            calls++;
            return Task.FromResult(ConnectedServices().AddSingleton(authoring.Object).AddSingleton(query.Object).BuildServiceProvider());
        }

        return (Provider, () => calls, authoring, query);
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> InvokeCaptured(ParseResult parsed)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldError = Console.Error;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await parsed.InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }
}
