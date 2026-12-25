using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Tests.Plugins;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary><c>plugins register assembly</c> counts the plug-in classes in the file and names those not yet registered (#2627).</summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class RegisterAssemblyTypesTests : IDisposable
{
    private const string Name = "Contoso.Plugins";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ppds-register-");

    public void Dispose() => _folder.Delete(recursive: true);

    private const string TwoPlugins = """
        using System; using Microsoft.Xrm.Sdk;
        namespace Contoso {
            public class First : IPlugin { public void Execute(IServiceProvider p) { } }
            public class Second : IPlugin { public void Execute(IServiceProvider p) { } }
            public class Helper { }
        }
        """;

    [Fact]
    public async Task Json_NewAssembly_NamesTheClassesThatAreNotRegistered()
    {
        var (exit, output, _) = await RunAsync(PluginPackageTestFixture.CreateAssembly(Name, TwoPlugins), json: true, "Contoso.First");

        Assert.Equal(ExitCodes.Success, exit);
        using var json = JsonDocument.Parse(output);
        var data = json.RootElement.GetProperty("data");
        Assert.Equal(2, data.GetProperty("pluginTypesDiscovered").GetInt32());
        Assert.Equal(1, data.GetProperty("pluginTypesRegistered").GetInt32());
        Assert.Equal(["Contoso.Second"], data.GetProperty("pluginTypesNotRegistered").EnumerateArray().Select(name => name.GetString()));
        Assert.False(data.TryGetProperty("unclassifiedTypes", out _));
    }

    [Fact]
    public async Task Text_NewAssembly_SaysWhatToDoNext()
    {
        var (_, _, error) = await RunAsync(PluginPackageTestFixture.CreateAssembly(Name, TwoPlugins), json: false);

        Assert.Contains("Plugin types in the file: 2, registered: 0", error);
        Assert.Contains("Not registered: Contoso.First, Contoso.Second", error);
        Assert.Contains($"ppds plugins register type \"{Name}\" --typename Contoso.First", error);
    }

    [Fact]
    public async Task Text_AllRegistered_AsksForNothing()
    {
        var (_, _, error) = await RunAsync(PluginPackageTestFixture.CreateAssembly(Name, TwoPlugins), json: false, "Contoso.First", "Contoso.Second");

        Assert.Contains("Plugin types in the file: 2, registered: 2", error);
        Assert.DoesNotContain("Not registered", error);
    }

    [Fact]
    public async Task Text_FileThatCannotBeRead_GivesOnlyTheRegisteredCount()
    {
        var (exit, _, error) = await RunAsync([1, 2, 3], json: false, "Contoso.First");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Plugin types registered: 1", error);
        Assert.Contains("The plug-in classes in the file could not be read.", error);
    }

    /// <summary>The classes are read after the upload, so a class that PPDS does not accept must not turn it into a failure.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AClassWithoutASupportedConstructor_IsAWarning_BecauseTheAssemblyIsRegistered(bool json)
    {
        var assembly = PluginPackageTestFixture.CreateAssembly(Name, """
            using System; using Microsoft.Xrm.Sdk;
            namespace Contoso {
                public class First : IPlugin { public void Execute(IServiceProvider p) { } }
                public class Second : IPlugin { public Second(int x) { } public void Execute(IServiceProvider p) { } }
            }
            """);

        var (exit, output, error) = await RunAsync(assembly, json);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("could not be read. Runtime plug-in type 'Contoso.Second' does not expose a supported public instance constructor.", error);
        if (!json) return;
        using var answer = JsonDocument.Parse(output);
        Assert.True(answer.RootElement.GetProperty("success").GetBoolean());
        Assert.False(answer.RootElement.GetProperty("data").TryGetProperty("pluginTypesNotRegistered", out _));
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(byte[] assembly, bool json, params string[] registered)
    {
        var path = Path.Combine(_folder.FullName, Name + ".dll");
        await File.WriteAllBytesAsync(path, assembly);
        var id = Guid.NewGuid();
        var service = new Mock<IPluginRegistrationService>();
        service.Setup(s => s.UpsertAssemblyAsync(Name, It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>())).ReturnsAsync(id);
        service.Setup(s => s.ListTypesForAssemblyAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered.Select(name => new PluginTypeInfo { TypeName = name }).ToList());
        var provider = new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton(service.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "fixture" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var previous = Console.Error;
        Console.SetError(error);
        try
        {
            var options = new GlobalOptionValues { OutputFormat = json ? OutputFormat.Json : OutputFormat.Text };
            var exit = await RegisterCommand.ExecuteAssemblyAsync(new FileInfo(path), null, null, null, options, CancellationToken.None,
                _ => Task.FromResult(provider), json ? new JsonOutputWriter(output) : null);
            return (exit, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetError(previous);
        }
    }
}
