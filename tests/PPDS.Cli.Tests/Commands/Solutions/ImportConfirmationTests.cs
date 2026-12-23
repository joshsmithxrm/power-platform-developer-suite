using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Solutions;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.SolutionComponents;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Solutions;

/// <summary>
/// The real command over the real solution and confirmation services: nothing reaches a protected environment until the
/// user confirmed that environment (#1015).
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class ImportConfirmationTests : IDisposable
{
    private const string Url = TestEnvironmentConfirmation.Url;
    private const string Other = "https://fabrikam.crm.dynamics.com";
    private const string Prompt = "Type the environment URL to go on, or press Enter to cancel: ";

    private readonly string _file = Path.GetTempFileName();
    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly TextReader _originalIn = Console.In;
    private readonly Func<bool> _originalCanAsk = EnvironmentConfirmation.CanAsk;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private int _sent;

    public ImportConfirmationTests()
    {
        Console.SetOut(_out);
        Console.SetError(_error);
        EnvironmentConfirmation.CanAsk = () => false;
    }

    public void Dispose()
    {
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        Console.SetIn(_originalIn);
        EnvironmentConfirmation.CanAsk = _originalCanAsk;
        File.Delete(_file);
    }

    [Theory]
    [InlineData(EnvironmentType.Production, null, ExitCodes.ConfirmationRequired)]
    [InlineData(EnvironmentType.Unknown, null, ExitCodes.ConfirmationRequired)]
    [InlineData(null, null, ExitCodes.ConfirmationRequired)]
    [InlineData(EnvironmentType.Development, null, ExitCodes.Success)]
    [InlineData(EnvironmentType.Test, null, ExitCodes.Success)]
    [InlineData(EnvironmentType.Sandbox, null, ExitCodes.Success)]
    [InlineData(EnvironmentType.Trial, null, ExitCodes.Success)]
    [InlineData(EnvironmentType.Production, Url, ExitCodes.Success)]
    [InlineData(null, "HTTPS://CONTOSO.crm.dynamics.com/", ExitCodes.Success)]
    [InlineData(EnvironmentType.Production, Other, ExitCodes.ConfirmationRequired)]
    [InlineData(EnvironmentType.Development, Other, ExitCodes.ConfirmationRequired)]
    [InlineData(EnvironmentType.Production, "contoso", ExitCodes.InvalidArguments)]
    public async Task AScript_WritesToAProtectedEnvironment_OnlyWithItsOwnAddress(EnvironmentType? type, string? confirmed, int exitCode)
    {
        string[] options = confirmed is null ? [] : ["--confirm-env", confirmed];

        Assert.Equal(exitCode, await RunAsync(type, options));
        Assert.Equal(exitCode, await RunAsync(type, [.. options, "--output-format", "json"]));

        Assert.Equal(exitCode == ExitCodes.Success ? 2 : 0, _sent);
        Assert.DoesNotContain(Prompt, _error.ToString());
        if (exitCode != ExitCodes.Success) Assert.DoesNotContain("Importing solution", _error.ToString());
    }

    [Fact]
    public async Task TheRefusal_NamesTheOptionWithTheAddress_AndWhyTheEnvironmentIsProtected()
    {
        await RunAsync(type: null, ["--output-format", "json"]);

        using var json = JsonDocument.Parse(_out.ToString());
        var error = json.RootElement.GetProperty("error");
        Assert.Equal(EnvironmentConfirmationErrorCodes.Required, error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString();
        Assert.Contains($"--confirm-env {Url} ", message);
        Assert.Contains("This environment has no saved type, so it is treated as Production.", message);
    }

    [Theory]
    [InlineData(Url, ExitCodes.Success)]
    [InlineData(Url, ExitCodes.Success, "--output-format", "json")]
    [InlineData("", ExitCodes.ConfirmationRequired, "--output-format", "json")]
    [InlineData("  " + Url + "/ ", ExitCodes.Success)]
    [InlineData("", ExitCodes.ConfirmationRequired)]
    [InlineData(null, ExitCodes.ConfirmationRequired)]
    [InlineData(Other, ExitCodes.ConfirmationRequired)]
    [InlineData("y", ExitCodes.InvalidArguments)]
    public async Task APerson_IsAskedForTheAddress(string? answer, int exitCode, params string[] options)
    {
        Answer(answer);

        Assert.Equal(exitCode, await RunAsync(EnvironmentType.Production, options));

        Assert.Equal(exitCode == ExitCodes.Success ? 1 : 0, _sent);
        Assert.Contains($"WARNING: This writes to {Url} (saved type: Production, protection: Production).", _error.ToString());
        Assert.Contains(Prompt, _error.ToString());
        Assert.DoesNotContain(Prompt, _out.ToString());
        if (options.Length > 0) JsonDocument.Parse(_out.ToString()).Dispose();
    }

    [Theory]
    [InlineData(EnvironmentType.Development)]
    [InlineData(EnvironmentType.Production, "--confirm-env", Url)]
    [InlineData(EnvironmentType.Production, "--confirm-env", Other)]
    public async Task APerson_IsNotAsked_WhenItIsNotNeededOrTheyAnsweredAlready(EnvironmentType type, params string[] options)
    {
        Answer(Url);

        await RunAsync(type, options);

        Assert.DoesNotContain(Prompt, _error.ToString());
        Assert.Equal(options.Contains(Other) ? 0 : 1, _sent);
    }

    [Theory]
    [InlineData(false, false, null, true)]
    [InlineData(true, false, null, false)]
    [InlineData(false, true, null, false)]
    [InlineData(false, false, "CI", false)]
    [InlineData(false, false, "TF_BUILD", false)]
    [InlineData(false, false, "GITHUB_ACTIONS", false)]
    public void TheQuestion_IsAskedOnlyWhereSomebodyCanSeeAndAnswerIt(bool inputRedirected, bool errorRedirected, string? set, bool asks)
        => Assert.Equal(asks, EnvironmentConfirmation.SomebodyCanAnswer(inputRedirected, errorRedirected, name => name == set ? "true" : null));

    [Fact]
    public async Task AnAddressWithoutHttps_IsRefusedWithExit3_AndTheMessageSaysWhatIsMissing()
    {
        Assert.Equal(ExitCodes.InvalidArguments, await RunAsync(EnvironmentType.Production, ["--confirm-env", "contoso.crm.dynamics.com"]));

        Assert.Contains("--confirm-env", _error.ToString());
        Assert.Contains("https://", _error.ToString());
        Assert.Equal(0, _sent);
    }

    private static void Answer(string? line)
    {
        EnvironmentConfirmation.CanAsk = () => true;
        Console.SetIn(new StringReader(line is null ? "" : line + Environment.NewLine));
    }

    private Task<int> RunAsync(EnvironmentType? type, string[] options) => ImportCommand.Create(_ =>
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => _sent++)
            .ReturnsAsync(new OrganizationResponse());
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var confirmation = TestEnvironmentConfirmation.Create(type);
        return Task.FromResult(new ServiceCollection()
            .AddSingleton(confirmation)
            .AddSingleton<ISolutionService>(new SolutionService(pool.Object, new InactiveFakeShakedownGuard(),
                NullLogger<SolutionService>.Instance, Mock.Of<IMetadataQueryService>(), Mock.Of<IComponentNameResolver>(),
                Mock.Of<ICachedMetadataProvider>(), confirmation))
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "test" }, EnvironmentUrl = Url })
            .BuildServiceProvider());
    }).Parse([_file, .. options]).InvokeAsync();
}
