using PPDS.Cli.Tests.Plugins;
using PPDS.Cli.Tests.TestHelpers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using Xunit;
using CustomApiRegisterCommand = PPDS.Cli.Commands.CustomApis.RegisterCommand;
using DataProviderRegisterCommand = PPDS.Cli.Commands.DataProviders.RegisterCommand;
using DataProviderUpdateCommand = PPDS.Cli.Commands.DataProviders.UpdateCommand;
using EndpointGetCommand = PPDS.Cli.Commands.ServiceEndpoints.GetCommand;
using EndpointUnregisterCommand = PPDS.Cli.Commands.ServiceEndpoints.UnregisterCommand;
using EndpointUpdateCommand = PPDS.Cli.Commands.ServiceEndpoints.UpdateCommand;
using SetPluginCommand = PPDS.Cli.Commands.CustomApis.SetPluginCommand;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary>
/// GH #2018: every CLI command that looks up a plug-in assembly, plug-in type or service endpoint by name acts only
/// on a name that matches exactly one record. Several matches are refused (exit 3, <c>Validation.InvalidValue</c>)
/// with the candidate ids before any write; one match and no match keep their existing behaviour. The refusals run
/// the real registration, Custom API and service endpoint services against a Dataverse client fake that returns
/// two records of one name, so the commands go through the one checked lookup.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AssemblyTypeEndpointNameResolutionTests : IDisposable
{
    private static readonly Guid First = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Second = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid AssemblyV1 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid AssemblyV2 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private const string AssemblyName = "Contoso.Plugins";
    private const string TypeName = "Contoso.Plugins.AccountPlugin";
    private const string EndpointName = "Contoso hook";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-2018-" + Guid.NewGuid().ToString("N"));

    public AssemblyTypeEndpointNameResolutionTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    #region Assembly names

    public static TheoryData<string> AssemblyCommands => new()
    {
        "unregister assembly", "get assembly", "download assembly", "update assembly", "register assembly",
        "register type", "custom-apis register", "plugins clean"
    };

    [Theory]
    [MemberData(nameof(AssemblyCommands))]
    public async Task AssemblyNameMatchingTwoAssemblies_IsRefusedWithBothIdsAndVersions_AndNothingIsWritten(string command)
    {
        var client = ClientReturning(Assembly(AssemblyV2, "2.0.0.0"), Assembly(AssemblyV1, "1.0.0.0"));
        using var output = new StringWriter();

        var exit = await RunAssemblyCommandAsync(command, AssemblyName, Provider(client), output);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = AssertError(output, ErrorCodes.Validation.InvalidValue);
        Assert.Contains($"Assembly name '{AssemblyName}' is ambiguous: it matches 2 assemblies, so none was selected.", message);
        Assert.Contains($"{AssemblyV1} (version 1.0.0.0)", message);
        Assert.Contains($"{AssemblyV2} (version 2.0.0.0)", message);
        AssertOnlyReads(client);
    }

    [Fact]
    public async Task UnregisterAssembly_SecondPageContainsAnotherMatch_RefusesWithoutWriting()
    {
        var client = ClientReturning();
        var pages = new List<(int Number, string? Cookie)>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                var assemblyQuery = Assert.IsType<QueryExpression>(query);
                Assert.Equal(PluginAssembly.EntityLogicalName, assemblyQuery.EntityName);
                Assert.Contains(assemblyQuery.Criteria.Conditions, condition =>
                    condition.AttributeName == PluginAssembly.Fields.Name &&
                    condition.Operator == ConditionOperator.Equal && condition.Values.Contains(AssemblyName));
                var page = assemblyQuery.PageInfo;
                pages.Add((page.PageNumber, page.PagingCookie));
                return page.PageNumber switch
                {
                    1 => new EntityCollection([Assembly(AssemblyV1, "1.0")]) { MoreRecords = true, PagingCookie = "next" },
                    2 => new EntityCollection([Assembly(AssemblyV2, "2.0")]),
                    _ => throw new InvalidOperationException("Unexpected page")
                };
            });
        using var output = new StringWriter();

        var exit = await RunAssemblyCommandAsync("unregister assembly", AssemblyName, Provider(client), output);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = AssertError(output, ErrorCodes.Validation.InvalidValue);
        Assert.Contains(AssemblyV1.ToString(), message);
        Assert.Contains(AssemblyV2.ToString(), message);
        Assert.Equal(new (int, string?)[] { (1, null), (2, "next") }, pages);
        AssertOnlyReads(client);
    }

    [Theory]
    [InlineData("register step")]
    [InlineData("service-endpoints update")]
    public async Task OneMatchWithMoreRecords_RefusesWithoutWriting(string command)
    {
        var isType = command == "register step";
        var row = isType ? Type(First, AssemblyV1, "1.0") : Endpoint(First);
        var client = ClientReturning();
        client.Setup(c => c.RetrieveMultipleAsync(
                It.Is<QueryBase>(q => q is QueryExpression && ((QueryExpression)q).EntityName == row.LogicalName),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([row]) { MoreRecords = true });
        using var output = new StringWriter();

        var exit = isType
            ? await RunTypeCommandAsync(command, TypeName, client, output)
            : await RunEndpointCommandAsync(command, EndpointName,
                new ServiceEndpointService(Pool(client).Object, new InactiveFakeShakedownGuard(),
                    NullLogger<ServiceEndpointService>.Instance), output);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = AssertError(output, ErrorCodes.Validation.InvalidValue);
        Assert.Contains("more than 1", message);
        Assert.Contains(First.ToString(), message);
        AssertOnlyReads(client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HiddenAssembly_CountsTowardAmbiguityButRemainsUnavailableByName(bool hasVisibleSibling)
    {
        var client = ClientReturning();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                var assemblyQuery = Assert.IsType<QueryExpression>(query);
                var onlyVisible = assemblyQuery.Criteria.Conditions.Any(c =>
                    c.AttributeName == PluginAssembly.Fields.IsHidden && c.Values.Contains(false));
                var matches = new EntityCollection();
                if (!onlyVisible) matches.Entities.Add(Assembly(AssemblyV1, "1.0"));
                if (hasVisibleSibling) matches.Entities.Add(Assembly(AssemblyV2, "2.0"));
                return matches;
            });
        using var output = new StringWriter();

        var exit = await RunAssemblyCommandAsync("unregister assembly", AssemblyName, Provider(client), output);

        if (hasVisibleSibling)
        {
            Assert.Equal(ExitCodes.InvalidArguments, exit);
            var message = AssertError(output, ErrorCodes.Validation.InvalidValue);
            Assert.Contains(AssemblyV1.ToString(), message);
            Assert.Contains(AssemblyV2.ToString(), message);
        }
        else
        {
            Assert.Equal(ExitCodes.NotFoundError, exit);
        }
        AssertOnlyReads(client);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task BlankAssemblySelector_RefusesBeforeAnyDataverseCall(string selector)
    {
        var client = ClientReturning(Assembly(AssemblyV1, "1.0"));
        var ex = await Assert.ThrowsAsync<PpdsException>(() =>
            RealRegistration(client).UpsertAssemblyAsync(selector, [1, 2, 3]));
        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Empty(client.Invocations);
    }

    public static TheoryData<string> AssemblyLookupCommands => new()
    {
        "unregister assembly", "get assembly", "download assembly", "update assembly", "register type", "custom-apis register"
    };

    [Theory]
    [MemberData(nameof(AssemblyLookupCommands))]
    public async Task AssemblyNameMatchingNothing_IsNotFound(string command)
    {
        var client = ClientReturning();
        using var output = new StringWriter();

        var exit = await RunAssemblyCommandAsync(command, AssemblyName, Provider(client), output);

        Assert.Equal(ExitCodes.NotFoundError, exit);
        AssertOnlyReads(client);
    }

    [Theory]
    [MemberData(nameof(AssemblyCommands))]
    public async Task AssemblyNameMatchingOneAssembly_ActsOnThatAssembly(string command)
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        var only = new PluginAssemblyInfo { Id = AssemblyV1, Name = AssemblyName, Version = "1.0.0.0" };
        registration.Setup(s => s.GetAssemblyByNameAsync(AssemblyName, It.IsAny<CancellationToken>())).ReturnsAsync(only);
        registration.Setup(s => s.UnregisterAssemblyAsync(AssemblyV1, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnregisterResult { EntityName = AssemblyName, EntityType = "Assembly" });
        registration.Setup(s => s.DownloadAssemblyAsync(AssemblyV1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((new byte[] { 0x4d, 0x5a }, AssemblyName + ".dll"));
        registration.Setup(s => s.UpsertAssemblyAsync(AssemblyName, It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AssemblyV1);
        registration.Setup(s => s.ListTypesForAssemblyAsync(AssemblyV1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PluginTypeInfo { Id = First, TypeName = TypeName }]);
        registration.Setup(s => s.UpsertPluginTypeAsync(AssemblyV1, TypeName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(First);
        registration.Setup(s => s.ListStepsForTypeAsync(First, It.IsAny<PluginListOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        registration.Setup(s => s.ListDataProvidersByPluginTypeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, string>());
        registration.Setup(s => s.DeletePluginTypeAsync(First, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var customApis = new Mock<ICustomApiService>(MockBehavior.Strict);
        customApis.Setup(s => s.RegisterAsync(It.Is<CustomApiRegistration>(r => r.PluginTypeId == First), It.IsAny<PPDS.Cli.Infrastructure.Progress.IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());
        using var output = new StringWriter();

        var exit = await RunAssemblyCommandAsync(command, AssemblyName, Provider(registration.Object, customApis.Object), output);

        Assert.Equal(ExitCodes.Success, exit);
        // Every call that names an assembly id names the one match.
        Assert.All(registration.Invocations.SelectMany(i => i.Arguments).OfType<Guid>(),
            id => Assert.Contains(id, new[] { AssemblyV1, First }));
    }

    [Fact]
    public async Task RegisterType_AcceptsAnAssemblyId_SoAnAmbiguousNameCanBeRetried()
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetAssemblyByIdAsync(AssemblyV2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginAssemblyInfo { Id = AssemblyV2, Name = AssemblyName, Version = "2.0.0.0" });
        registration.Setup(s => s.UpsertPluginTypeAsync(AssemblyV2, TypeName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Second);
        using var output = new StringWriter();

        var exit = await RunAssemblyCommandAsync("register type", AssemblyV2.ToString(), Provider(registration.Object), output);

        Assert.Equal(ExitCodes.Success, exit);
        registration.VerifyAll();
    }

    [Fact]
    public async Task CustomApisRegister_TypeNameSharedInsideTheAssembly_IsRefusedWithBothIds()
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.GetAssemblyByNameAsync(AssemblyName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginAssemblyInfo { Id = AssemblyV1, Name = AssemblyName });
        // One type's name equals the other's friendly name, so both match.
        registration.Setup(s => s.ListTypesForAssemblyAsync(AssemblyV1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new PluginTypeInfo { Id = Second, TypeName = "Contoso.Plugins.Other", FriendlyName = TypeName },
                new PluginTypeInfo { Id = First, TypeName = TypeName }
            ]);
        var customApis = new Mock<ICustomApiService>(MockBehavior.Strict);
        using var output = new StringWriter();

        var exit = await RunAssemblyCommandAsync("custom-apis register", AssemblyName, Provider(registration.Object, customApis.Object), output);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = AssertError(output, ErrorCodes.Validation.InvalidValue);
        Assert.Contains($"{First} ({TypeName})", message);
        Assert.Contains($"{Second} (Contoso.Plugins.Other)", message);
        Assert.Empty(customApis.Invocations);
    }

    [Fact]
    public async Task Diff_AssemblyNameMatchingTwoAssemblies_IsRefusedWithExit3()
    {
        var client = ClientReturning(Assembly(AssemblyV2, "2.0.0.0"), Assembly(AssemblyV1, "1.0.0.0"));

        var (exit, output, _) = await PluginDiffReconciliationTests.Invoke(RealRegistration(client),
            JsonSerializer.Serialize(new PluginRegistrationConfig { Assemblies = [AssemblyConfig()] }), json: true);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        using var document = JsonDocument.Parse(output);
        var error = document.RootElement.GetProperty("error");
        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.GetProperty("code").GetString());
        Assert.Contains($"{AssemblyV1} (version 1.0.0.0)", error.GetProperty("message").GetString());
        AssertOnlyReads(client);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deploy_AssemblyNameMatchingTwoAssemblies_FailsTheAssemblyWithTheRefusal_AndNothingIsWritten(bool dryRun)
    {
        var client = ClientReturning(Assembly(AssemblyV2, "2.0.0.0"), Assembly(AssemblyV1, "1.0.0.0"));
        var customApis = new Mock<ICustomApiService>(MockBehavior.Strict);
        using var output = new StringWriter();

        var exit = await DeployCommand.ExecuteAsync(WriteConfig(new PluginRegistrationConfig { Assemblies = [AssemblyConfig()] }),
            null, null, null, clean: false, dryRun, Json, CancellationToken.None,
            _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
                .AddSingleton<IPluginRegistrationService>(RealRegistration(client))
                .AddSingleton(customApis.Object).BuildServiceProvider()),
            outputWriter: new JsonOutputWriter(output));

        // Deploy reports each assembly's failure in its result and exits 2 (Failure) when any assembly failed.
        Assert.Equal(ExitCodes.Failure, exit);
        using var document = JsonDocument.Parse(output.ToString());
        var assembly = document.RootElement.GetProperty("data")[0];
        Assert.Equal(ErrorCodes.Validation.InvalidValue, assembly.GetProperty("errorCode").GetString());
        Assert.Contains($"Assembly name '{AssemblyName}' is ambiguous", assembly.GetProperty("error").GetString());
        AssertOnlyReads(client);
        Assert.Empty(customApis.Invocations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Deploy_DryRun_AssemblyNameMatchingOneOrNoAssembly_PlansWithoutARefusal(int matches)
    {
        var client = matches == 1 ? ClientReturning(Assembly(AssemblyV1, "1.0.0.0")) : ClientReturning();
        var customApis = new Mock<ICustomApiService>(MockBehavior.Strict);
        using var output = new StringWriter();

        var exit = await DeployCommand.ExecuteAsync(WriteConfig(new PluginRegistrationConfig { Assemblies = [AssemblyConfig()] }),
            null, null, null, clean: false, dryRun: true, Json, CancellationToken.None,
            _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
                .AddSingleton<IPluginRegistrationService>(RealRegistration(client))
                .AddSingleton(customApis.Object).BuildServiceProvider()),
            outputWriter: new JsonOutputWriter(output));

        Assert.True(exit == ExitCodes.Success, output.ToString());
        using var document = JsonDocument.Parse(output.ToString());
        var assembly = document.RootElement.GetProperty("data")[0];
        Assert.True(assembly.GetProperty("success").GetBoolean(), output.ToString());
        AssertOnlyReads(client);
    }

    [Fact]
    public async Task Deploy_AssemblyNameMatchingOneAssembly_UpdatesThatAssembly()
    {
        var client = ClientReturning(Assembly(AssemblyV1, "1.0.0.0"));
        client.Setup(c => c.CreateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>())).ReturnsAsync(First);
        var customApis = new Mock<ICustomApiService>(MockBehavior.Strict);
        using var output = new StringWriter();

        await DeployCommand.ExecuteAsync(WriteConfig(new PluginRegistrationConfig { Assemblies = [AssemblyConfig()] }),
            null, null, null, clean: false, dryRun: false, Json, CancellationToken.None,
            _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
                .AddSingleton<IPluginRegistrationService>(RealRegistration(client))
                .AddSingleton(customApis.Object).BuildServiceProvider()),
            outputWriter: new JsonOutputWriter(output));

        // The upload goes to the one matching assembly; no assembly is created.
        client.Verify(c => c.UpdateAsync(It.Is<Entity>(e => e.LogicalName == PluginAssembly.EntityLogicalName && e.Id == AssemblyV1),
            It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.CreateAsync(It.Is<Entity>(e => e.LogicalName == PluginAssembly.EntityLogicalName),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // GH #2018: a Custom API nested under an assembly looks its plug-in type up in that assembly only, so the
    // same type name in another assembly or version does not make it ambiguous; a root-level one searches all.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deploy_NestedApiUsesOnlyItsAssemblyId_WhenASameNamedSiblingHasTheType(bool ownerHasType)
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Loose);
        registration.Setup(s => s.UpsertAssemblyAsync(AssemblyName, It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AssemblyV1);
        registration.Setup(s => s.ListTypesForAssemblyAsync(AssemblyV1, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        registration.Setup(s => s.UpsertPluginTypeAsync(AssemblyV1, "Contoso.Unrelated", It.IsAny<CancellationToken>()))
            .ReturnsAsync(First);
        // GH #1517: a type the assembly does not have yet is registered there, not skipped.
        registration.Setup(s => s.UpsertPluginTypeAsync(AssemblyV1, TypeName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(First);
        var rows = new List<Entity> { Type(Second, AssemblyV2, "2.0") };
        if (ownerHasType) rows.Add(Type(First, AssemblyV1, "1.0"));
        var client = ClientReturning();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                var typeQuery = Assert.IsType<QueryExpression>(query);
                Assert.Equal(PluginType.EntityLogicalName, typeQuery.EntityName);
                var owner = typeQuery.Criteria.Conditions.SingleOrDefault(c => c.AttributeName == PluginType.Fields.PluginAssemblyId);
                return new EntityCollection(rows.Where(r => owner == null ||
                    r.GetAttributeValue<EntityReference>(PluginType.Fields.PluginAssemblyId).Id.Equals(owner.Values.Single())).ToList());
            });
        var lookup = RealRegistration(client);
        registration.Setup(s => s.GetPluginTypeByNameAsync(TypeName, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((string name, Guid id, CancellationToken ct) => lookup.GetPluginTypeByNameAsync(name, id, ct));
        registration.Setup(s => s.GetPluginTypeByNameAsync(TypeName, AssemblyName, It.IsAny<CancellationToken>()))
            .Returns((string name, string owner, CancellationToken ct) => lookup.GetPluginTypeByNameAsync(name, owner, ct));
        registration.Setup(s => s.GetPluginTypeByNameAsync("Contoso.Root.Plugin", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginTypeInfo { Id = Second, TypeName = "Contoso.Root.Plugin" });
        var customApis = new Mock<ICustomApiService>(MockBehavior.Loose);
        customApis.Setup(s => s.RegisterAsync(It.IsAny<CustomApiRegistration>(), It.IsAny<PPDS.Cli.Infrastructure.Progress.IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());
        var assembly = AssemblyConfig();
        assembly.Types = [new PluginTypeConfig { TypeName = "Contoso.Unrelated" }];
        assembly.CustomApis = [new CustomApiConfig { UniqueName = "contoso_Nested", PluginTypeName = TypeName }];
        var config = new PluginRegistrationConfig
        {
            Assemblies = [assembly],
            CustomApis = [new CustomApiConfig { UniqueName = "contoso_Root", PluginTypeName = "Contoso.Root.Plugin" }]
        };
        using var output = new StringWriter();

        var exit = await DeployCommand.ExecuteAsync(WriteConfig(config),
            null, null, null, clean: false, dryRun: false, Json, CancellationToken.None,
            Provider(registration.Object, customApis.Object), outputWriter: new JsonOutputWriter(output));

        Assert.True(exit == ExitCodes.Success, output.ToString());
        registration.Verify(s => s.GetPluginTypeByNameAsync(TypeName, AssemblyV1, It.IsAny<CancellationToken>()), Times.Once);
        registration.Verify(s => s.GetPluginTypeByNameAsync(TypeName, It.IsAny<CancellationToken>()), Times.Never);
        // Once before the first write and once to bind the Custom API.
        registration.Verify(s => s.GetPluginTypeByNameAsync("Contoso.Root.Plugin", It.IsAny<CancellationToken>()), Times.Exactly(2));
        customApis.Verify(s => s.RegisterAsync(It.Is<CustomApiRegistration>(r => r.UniqueName == "contoso_Nested" && r.PluginTypeId == First),
            It.IsAny<PPDS.Cli.Infrastructure.Progress.IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        registration.Verify(s => s.UpsertPluginTypeAsync(AssemblyV1, TypeName, It.IsAny<CancellationToken>()),
            ownerHasType ? Times.Never() : Times.Once());
        customApis.Verify(s => s.RegisterAsync(It.Is<CustomApiRegistration>(r => r.UniqueName == "contoso_Root" && r.PluginTypeId == Second),
            It.IsAny<PPDS.Cli.Infrastructure.Progress.IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
        customApis.Verify(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        customApis.VerifyNoOtherCalls();
    }

    // GH #2018: the custom API's type lookup refuses a type name its assembly holds twice; deploy reports the
    // refusal rather than registering the API against either type.
    [Fact]
    public async Task Deploy_CustomApis_TypeNameMatchingTwoTypes_IsRefusedAndTheApiIsNotRegistered()
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Loose);
        registration.Setup(s => s.GetPluginTypeByNameAsync("Contoso.Root.Plugin", It.IsAny<CancellationToken>()))
            .ThrowsAsync(PluginNameAmbiguity.Create("Plugin type", "Contoso.Root.Plugin",
                [(First, First.ToString()), (Second, Second.ToString())], moreRecords: false));
        var customApis = new Mock<ICustomApiService>(MockBehavior.Strict);
        var config = new PluginRegistrationConfig
        {
            CustomApis = [new CustomApiConfig { UniqueName = "contoso_Root", PluginTypeName = "Contoso.Root.Plugin" }]
        };
        using var output = new StringWriter();

        var exit = await DeployCommand.ExecuteAsync(WriteConfig(config),
            null, null, null, clean: false, dryRun: false, Json, CancellationToken.None,
            Provider(registration.Object, customApis.Object), outputWriter: new JsonOutputWriter(output));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Empty(customApis.Invocations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Diff_AssemblyNameMatchingOneOrNoAssembly_IsNotRefused(int matches)
    {
        var client = matches == 1
            ? ClientReturning(Assembly(AssemblyV1, "1.0.0.0"), Type(First, AssemblyV1, "1.0.0.0"))
            : ClientReturning();

        var (exit, output, _) = await PluginDiffReconciliationTests.Invoke(RealRegistration(client),
            JsonSerializer.Serialize(new PluginRegistrationConfig { Assemblies = [AssemblyConfig()] }), json: true);

        // One match is compared (no drift: the type is there with no steps); no match is reported as missing
        // (drift, exit 1).
        Assert.True(exit == (matches == 1 ? ExitCodes.Success : ExitCodes.PartialSuccess), $"exit {exit}: {output}");
        if (matches == 0)
            Assert.Contains("\"assemblyMissing\":true", output);
        Assert.DoesNotContain(ErrorCodes.Validation.InvalidValue, output);
        AssertOnlyReads(client);
    }

    [Fact]
    public async Task PluginsClean_AssemblyNameMatchingNothing_ReportsItMissingAndDeletesNothing()
    {
        var client = ClientReturning();
        using var output = new StringWriter();

        var exit = await RunAssemblyCommandAsync("plugins clean", AssemblyName, Provider(client), output);

        Assert.True(exit == ExitCodes.Success, output.ToString());
        AssertOnlyReads(client);
    }

    #endregion

    #region Plug-in type names

    private static readonly string[] TypeCommandNames =
    [
        "unregister type", "get type", "register step", "data-providers register", "data-providers update",
        "custom-apis set-plugin", "custom-apis set-plugin --assembly"
    ];

    public static TheoryData<string> TypeCommands => new(TypeCommandNames);

    [Theory]
    [MemberData(nameof(TypeCommands))]
    public async Task TypeNameMatchingTypesInTwoAssemblyVersions_IsRefusedWithIdsAndAssemblies_AndNothingIsWritten(string command)
    {
        // Side-by-side versions of one assembly each hold the type; naming the assembly does not separate them.
        var client = ClientReturning(Type(Second, AssemblyV2, "2.0.0.0"), Type(First, AssemblyV1, "1.0.0.0"), CustomApi());
        using var output = new StringWriter();

        var exit = await RunTypeCommandAsync(command, TypeName, client, output);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = AssertError(output, ErrorCodes.Validation.InvalidValue);
        Assert.Contains($"Plugin type name '{TypeName}' is ambiguous: it matches 2 plugin types, so none was selected.", message);
        Assert.Contains($"{First} (assembly '{AssemblyName}' version 1.0.0.0)", message);
        Assert.Contains($"{Second} (assembly '{AssemblyName}' version 2.0.0.0)", message);
        AssertOnlyReads(client);
    }

    [Theory]
    [MemberData(nameof(TypeCommands))]
    public async Task TypeNameMatchingNothing_IsNotFound(string command)
    {
        var client = ClientReturning(CustomApi());
        using var output = new StringWriter();

        var exit = await RunTypeCommandAsync(command, TypeName, client, output);

        // set-plugin reports a missing type with its own code, CustomApi.PluginTypeNotFound, as before.
        var expected = command.StartsWith("custom-apis set-plugin", StringComparison.Ordinal)
            ? ExceptionMapper.ToExitCode(new PpdsException(ErrorCodes.CustomApi.PluginTypeNotFound, "not found"))
            : ExitCodes.NotFoundError;
        Assert.Equal(expected, exit);
        AssertOnlyReads(client);
    }

    [Fact]
    public async Task TypeNameMatchingOneType_IsUsedByEveryTypeCommand()
    {
        foreach (var command in TypeCommandNames)
        {
            var client = ClientReturning(Type(First, AssemblyV1, "1.0.0.0"), CustomApi(), Message(), MessageFilter());
            using var output = new StringWriter();

            var exit = await RunTypeCommandAsync(command, TypeName, client, output, allowWrites: true);

            Assert.True(exit == ExitCodes.Success, $"{command}: exit {exit}: {output}");
            // A write, where the command makes one, names the one matching type and never the other version's.
            Assert.DoesNotContain(client.Invocations.SelectMany(i => i.Arguments).OfType<Entity>(),
                e => e.Attributes.Values.OfType<EntityReference>().Any(r => r.Id == Second));
        }
    }

    [Fact]
    public async Task CustomApisSetPlugin_AssemblyNarrowsTheTypeLookupInTheQuery()
    {
        var client = ClientReturning(Type(First, AssemblyV1, "1.0.0.0"), CustomApi());
        using var output = new StringWriter();

        var exit = await RunTypeCommandAsync("custom-apis set-plugin --assembly", TypeName, client, output, allowWrites: true);

        Assert.Equal(ExitCodes.Success, exit);
        var typeQuery = client.Invocations.SelectMany(i => i.Arguments).OfType<QueryExpression>()
            .Single(q => q.EntityName == PluginType.EntityLogicalName);
        var link = Assert.Single(typeQuery.LinkEntities);
        Assert.Equal(JoinOperator.Inner, link.JoinOperator);
        var condition = Assert.Single(link.LinkCriteria.Conditions);
        Assert.Equal(PluginAssembly.Fields.Name, condition.AttributeName);
        Assert.Equal(AssemblyName, Assert.Single(condition.Values));
    }

    #endregion

    #region Service endpoint names

    [Fact]
    public async Task RegisterStep_RefusesAnExistingStepOnAnotherKindOfHandlerWithTheSameGuid()
    {
        var step = new SdkMessageProcessingStep
        {
            Id = Second, Name = "shared step", EventHandler = new EntityReference(PluginType.EntityLogicalName, First),
            SdkMessageProcessingStepSecureConfigId = new EntityReference("sdkmessageprocessingstepsecureconfig", Guid.NewGuid())
        };
        var client = ClientReturning(Endpoint(First), Type(First, AssemblyV1, "1.0"), step, Message(), MessageFilter());
        var endpoints = new ServiceEndpointService(Pool(client).Object, new InactiveFakeShakedownGuard(), NullLogger<ServiceEndpointService>.Instance);
        Func<CancellationToken, Task<ServiceProvider>> provider = _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton<IServiceEndpointService>(endpoints)
            .AddSingleton<IPluginRegistrationService>(RealRegistration(client)).BuildServiceProvider());
        using var output = new StringWriter();

        var exit = await RegisterCommand.ExecuteStepAsync(First.ToString(), "Update", "account", "PostOperation", "Sync",
            1, null, "shared step", "synthetic config", "serviceEndpoint", null, null, null, Json, CancellationToken.None,
            provider, new JsonOutputWriter(output));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        AssertError(output, ErrorCodes.Validation.InvalidValue);
        AssertOnlyReads(client);
    }

    // GH #2267: registering a second step used to replace the first one's stage, mode and rank.
    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("given")]
    public async Task RegisterStep_ExistingName_IsRefusedWhetherGivenOrGenerated(string? name)
    {
        var step = new SdkMessageProcessingStep
        {
            Id = Second, Name = name, EventHandler = new EntityReference(ServiceEndpoint.EntityLogicalName, First)
        };
        var client = ClientReturning(Endpoint(First), step, Message(), MessageFilter());
        var endpoints = new ServiceEndpointService(Pool(client).Object, new InactiveFakeShakedownGuard(), NullLogger<ServiceEndpointService>.Instance);
        Func<CancellationToken, Task<ServiceProvider>> provider = _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton<IServiceEndpointService>(endpoints)
            .AddSingleton<IPluginRegistrationService>(RealRegistration(client)).BuildServiceProvider());
        using var output = new StringWriter();

        var exit = await RegisterCommand.ExecuteStepAsync(First.ToString(), "Update", "account", "PostOperation", "Sync",
            1, null, name, null, "serviceEndpoint", null, null, null, Json, CancellationToken.None,
            provider, new JsonOutputWriter(output));

        Assert.NotEqual(ExitCodes.Success, exit);
        AssertError(output, ErrorCodes.Operation.Duplicate);
        Assert.Contains(Second.ToString(), output.ToString());
        AssertOnlyReads(client);
    }

    [Fact]
    public async Task RegisterStep_InvalidHandlerKindRefusesAnExistingTypeIdBeforeConnecting()
    {
        var client = ClientReturning(Type(First, AssemblyV1, "1.0.0.0"), Message(), MessageFilter());
        var provider = new Mock<Func<CancellationToken, Task<ServiceProvider>>>(MockBehavior.Strict);
        provider.Setup(p => p(It.IsAny<CancellationToken>())).Returns(Provider(client));
        using var output = new StringWriter();

        var exit = await RegisterCommand.ExecuteStepAsync(First.ToString(), "Update", "account", "PostOperation", "Sync",
            1, null, null, null, "serviceEndpoin", null, null, null, Json, CancellationToken.None, provider.Object, new JsonOutputWriter(output));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        AssertError(output, ErrorCodes.Validation.InvalidValue);
        provider.VerifyNoOtherCalls();
        Assert.Empty(client.Invocations);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RegisterStep_ServiceEndpointSelectorResolvesOnlyAnEndpoint(bool endpointExists, bool byId)
    {
        var client = ClientReturning(endpointExists ? Endpoint(First) : Type(First, AssemblyV1, "1.0.0.0"), Message(), MessageFilter());
        var endpoints = new ServiceEndpointService(Pool(client).Object, new InactiveFakeShakedownGuard(), NullLogger<ServiceEndpointService>.Instance);
        Func<CancellationToken, Task<ServiceProvider>> provider = _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton<IServiceEndpointService>(endpoints)
            .AddSingleton<IPluginRegistrationService>(RealRegistration(client)).BuildServiceProvider());
        using var output = new StringWriter();

        var exit = await RegisterCommand.ExecuteStepAsync(byId ? First.ToString() : EndpointName, "Update", "account", "PostOperation", "Sync",
            1, null, null, null, "serviceEndpoint", null, null, null, Json, CancellationToken.None, provider, new JsonOutputWriter(output));

        if (!endpointExists)
        {
            Assert.Equal(ExitCodes.NotFoundError, exit);
            AssertOnlyReads(client);
            return;
        }
        Assert.Equal(ExitCodes.Success, exit);
        var create = Assert.Single(client.Invocations.Where(i => i.Method.Name == nameof(IPooledClient.CreateAsync)));
        var step = Assert.IsAssignableFrom<Entity>(create.Arguments[0]);
        Assert.Equal(SdkMessageProcessingStep.EntityLogicalName, step.LogicalName);
        Assert.Equal(new EntityReference(ServiceEndpoint.EntityLogicalName, First), step.GetAttributeValue<EntityReference>("eventhandler"));
        Assert.Equal($"{EndpointName}: Update of account", step.GetAttributeValue<string>("name"));
    }

    public static TheoryData<string> EndpointCommands => new()
    {
        "service-endpoints get", "service-endpoints update", "service-endpoints unregister"
    };

    [Theory]
    [MemberData(nameof(EndpointCommands))]
    public async Task EndpointNameMatchingTwoEndpoints_IsRefusedWithBothIds_AndNothingIsWritten(string command)
    {
        var client = ClientReturning(Endpoint(Second), Endpoint(First));
        using var output = new StringWriter();

        var exit = await RunEndpointCommandAsync(command, EndpointName, new ServiceEndpointService(Pool(client).Object,
            new InactiveFakeShakedownGuard(), NullLogger<ServiceEndpointService>.Instance), output);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = AssertError(output, ErrorCodes.Validation.InvalidValue);
        Assert.Contains($"Service endpoint name '{EndpointName}' is ambiguous: it matches 2 service endpoints, so none was selected.", message);
        Assert.Contains($"{First} (Webhook)", message);
        Assert.Contains($"{Second} (Webhook)", message);
        AssertOnlyReads(client);
    }

    [Theory]
    [MemberData(nameof(EndpointCommands))]
    public async Task EndpointNameMatchingNothing_IsNotFound(string command)
    {
        var client = ClientReturning();
        using var output = new StringWriter();

        var exit = await RunEndpointCommandAsync(command, EndpointName, new ServiceEndpointService(Pool(client).Object,
            new InactiveFakeShakedownGuard(), NullLogger<ServiceEndpointService>.Instance), output);

        Assert.Equal(ExitCodes.NotFoundError, exit);
        AssertOnlyReads(client);
    }

    [Theory]
    [MemberData(nameof(EndpointCommands))]
    public async Task EndpointNameMatchingOneEndpoint_ActsOnThatEndpoint(string command)
    {
        var endpoints = new Mock<IServiceEndpointService>(MockBehavior.Strict);
        endpoints.Setup(s => s.GetByNameAsync(EndpointName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServiceEndpointInfo { Id = First, Name = EndpointName, ContractType = "Webhook", IsWebhook = true });
        endpoints.Setup(s => s.UpdateAsync(First, It.IsAny<ServiceEndpointUpdateRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        endpoints.Setup(s => s.UnregisterAsync(First, true, null, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        using var output = new StringWriter();

        var exit = await RunEndpointCommandAsync(command, EndpointName, endpoints.Object, output);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(command == "service-endpoints get" ? 1 : 2, endpoints.Invocations.Count);
    }

    [Fact]
    public async Task RegisterWebhook_WithANameAlreadyUsedTwice_StillReportsNameInUse()
    {
        var client = ClientReturning(Endpoint(Second), Endpoint(First));
        var service = new ServiceEndpointService(Pool(client).Object, new InactiveFakeShakedownGuard(),
            NullLogger<ServiceEndpointService>.Instance);

        var ex = await Assert.ThrowsAsync<PpdsException>(() => service.RegisterWebhookAsync(
            new WebhookRegistration(EndpointName, "https://hook.example.test/a", "WebhookKey", "secret")));

        Assert.Equal(ErrorCodes.ServiceEndpoint.NameInUse, ex.ErrorCode);
        AssertOnlyReads(client);
    }

    #endregion

    #region Harness

    private static readonly GlobalOptionValues Json = new() { OutputFormat = OutputFormat.Json };

    private Task<int> RunAssemblyCommandAsync(string command, string nameOrId, Func<CancellationToken, Task<ServiceProvider>> provider, StringWriter output)
    {
        var token = CancellationToken.None;
        var writer = new JsonOutputWriter(output);
        return command switch
        {
            "unregister assembly" => UnregisterCommand.ExecuteAsync("assembly", nameOrId, true, null, null, Json, token, provider, writer),
            "get assembly" => GetCommand.ExecuteAsync("assembly", nameOrId, null, null, Json, token, provider, writer),
            "download assembly" => DownloadCommand.ExecuteAssemblyAsync(nameOrId, Path.Combine(_directory, "out.dll"), false, null, null, Json, token, provider, writer),
            "update assembly" => UpdateCommand.ExecuteAssemblyUpdateAsync(nameOrId, AssemblyFile(), null, null, null, Json, token, provider, writer),
            "register assembly" => RegisterCommand.ExecuteAssemblyAsync(AssemblyFile(), null, null, null, Json, token, provider, writer),
            "register type" => RegisterCommand.ExecuteTypeAsync(nameOrId, TypeName, null, null, Json, token, provider, writer),
            "custom-apis register" => CustomApiRegisterCommand.ExecuteAsync("contoso_Api", TypeName, nameOrId, null, null, null, null,
                false, false, null, null, null, null, Json, token, provider, writer),
            "plugins clean" => CleanCommand.ExecuteAsync(WriteConfig(new PluginRegistrationConfig { Assemblies = [AssemblyConfig()] }),
                null, null, dryRun: false, Json, token, provider, outputWriter: writer),
            _ => throw new InvalidOperationException(command)
        };
    }

    private Task<int> RunTypeCommandAsync(string command, string nameOrId, Mock<IPooledClient> client, StringWriter output, bool allowWrites = false)
    {
        var token = CancellationToken.None;
        var writer = new JsonOutputWriter(output);
        var registration = RealRegistration(client);
        var customApis = new PPDS.Cli.Services.CustomApiService(Pool(client).Object, registration, new InactiveFakeShakedownGuard(),
            NullLogger<PPDS.Cli.Services.CustomApiService>.Instance);
        var dataProviders = new Mock<IDataProviderService>(allowWrites ? MockBehavior.Loose : MockBehavior.Strict);
        dataProviders.Setup(s => s.GetDataProviderAsync("Contoso provider", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DataProviderInfo { Id = Guid.NewGuid(), Name = "Contoso provider" });
        Func<CancellationToken, Task<ServiceProvider>> provider = _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton<IPluginRegistrationService>(registration)
            .AddSingleton<ICustomApiService>(customApis)
            .AddSingleton(dataProviders.Object)
            .BuildServiceProvider());

        return command switch
        {
            "unregister type" => UnregisterCommand.ExecuteAsync("type", nameOrId, allowWrites, null, null, Json, token, provider, writer),
            "get type" => GetCommand.ExecuteAsync("type", nameOrId, null, null, Json, token, provider, writer),
            "register step" => RegisterCommand.ExecuteStepAsync(nameOrId, "Update", "account", "PostOperation", "Sync", 1, null, null, null,
                "pluginType", null, null, null, Json, token, provider, writer),
            "data-providers register" => DataProviderRegisterCommand.ExecuteAsync("Contoso provider", Guid.NewGuid().ToString(), nameOrId,
                null, null, null, null, null, null, Json, token, provider, writer),
            "data-providers update" => DataProviderUpdateCommand.ExecuteAsync("Contoso provider", nameOrId, null, null, null, null,
                null, null, Json, token, provider, writer),
            "custom-apis set-plugin" => SetPluginCommand.ExecuteAsync("contoso_Api", nameOrId, null, false, null, null, Json, token, provider, writer),
            "custom-apis set-plugin --assembly" => SetPluginCommand.ExecuteAsync("contoso_Api", nameOrId, AssemblyName, false, null, null, Json, token, provider, writer),
            _ => throw new InvalidOperationException(command)
        };
    }

    private static Task<int> RunEndpointCommandAsync(string command, string nameOrId, IServiceEndpointService service, StringWriter output)
    {
        var token = CancellationToken.None;
        var writer = new JsonOutputWriter(output);
        Func<CancellationToken, Task<ServiceProvider>> provider = _ =>
            Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(service).BuildServiceProvider());
        return command switch
        {
            "service-endpoints get" => EndpointGetCommand.ExecuteAsync(nameOrId, null, null, Json, token, provider, writer),
            "service-endpoints update" => EndpointUpdateCommand.ExecuteAsync(nameOrId, null, "New description", null, null, null,
                null, null, Json, token, provider, writer),
            "service-endpoints unregister" => EndpointUnregisterCommand.ExecuteAsync(nameOrId, true, null, null, Json, token, provider, writer),
            _ => throw new InvalidOperationException(command)
        };
    }

    private FileInfo AssemblyFile()
    {
        var path = Path.Combine(_directory, AssemblyName + ".dll");
        if (!File.Exists(path)) File.WriteAllBytes(path, PluginPackageTestFixture.CreateAssembly(AssemblyName));
        return new FileInfo(path);
    }

    private PluginAssemblyConfig AssemblyConfig()
    {
        AssemblyFile();
        return new PluginAssemblyConfig
        {
            Name = AssemblyName,
            Type = "Assembly",
            Path = AssemblyName + ".dll",
            Types = [new PluginTypeConfig { TypeName = TypeName }]
        };
    }

    private FileInfo WriteConfig(PluginRegistrationConfig config)
    {
        var path = Path.Combine(_directory, "registrations.json");
        File.WriteAllText(path, JsonSerializer.Serialize(config));
        return new FileInfo(path);
    }

    private static string AssertError(StringWriter output, string expectedCode)
    {
        using var json = JsonDocument.Parse(output.ToString());
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        var error = json.RootElement.GetProperty("error");
        Assert.Equal(expectedCode, error.GetProperty("code").GetString());
        return error.GetProperty("message").GetString()!;
    }

    private static Func<CancellationToken, Task<ServiceProvider>> Provider(Mock<IPooledClient> client)
        => Provider(RealRegistration(client), new Mock<ICustomApiService>(MockBehavior.Strict).Object);

    private static Func<CancellationToken, Task<ServiceProvider>> Provider(IPluginRegistrationService registration, ICustomApiService? customApis = null)
        => _ => Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton(registration)
            .AddSingleton(customApis ?? new Mock<ICustomApiService>(MockBehavior.Strict).Object)
            .BuildServiceProvider());

    private static PluginRegistrationService RealRegistration(Mock<IPooledClient> client)
        => new(Pool(client).Object, new InactiveFakeShakedownGuard(), NullLogger<PluginRegistrationService>.Instance);

    private static Mock<IDataverseConnectionPool> Pool(Mock<IPooledClient> client)
    {
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return pool;
    }

    // Answers each query with the rows of the queried table, so a Custom API, its parameters and the plug-in
    // types can share one fake.
    private static Mock<IPooledClient> ClientReturning(params Entity[] rows)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) => new EntityCollection(
                rows.Where(r => query is QueryExpression q && q.EntityName == r.LogicalName).ToList()));
        return client;
    }

    // The name lookup may read; it must not create, update, delete or execute anything.
    private static void AssertOnlyReads(Mock<IPooledClient> client)
    {
        var calls = client.Invocations.Select(i => i.Method.Name).ToList();
        Assert.Contains(nameof(IPooledClient.RetrieveMultipleAsync), calls);
        Assert.All(calls, name => Assert.Contains(name, new[] { "RetrieveMultipleAsync", "DisposeAsync", "Dispose" }));
    }

    private static Entity Assembly(Guid id, string version)
    {
        var assembly = new PluginAssembly { Id = id, Name = AssemblyName, Version = version };
        assembly[PluginAssembly.Fields.IsManaged] = false;
        return assembly;
    }

    private static Entity Type(Guid id, Guid assemblyId, string assemblyVersion)
    {
        var type = new PluginType
        {
            Id = id,
            TypeName = TypeName,
            PluginAssemblyId = new EntityReference(PluginAssembly.EntityLogicalName, assemblyId)
        };
        type[PluginType.Fields.IsManaged] = false;
        type["assembly.name"] = new AliasedValue(PluginAssembly.EntityLogicalName, PluginAssembly.Fields.Name, AssemblyName);
        type["assembly.version"] = new AliasedValue(PluginAssembly.EntityLogicalName, PluginAssembly.Fields.Version, assemblyVersion);
        return type;
    }

    private static Entity Endpoint(Guid id)
    {
        var endpoint = new Entity(ServiceEndpoint.EntityLogicalName, id);
        endpoint[ServiceEndpoint.Fields.Name] = EndpointName;
        endpoint[ServiceEndpoint.Fields.Contract] = new OptionSetValue(8);
        return endpoint;
    }

    private static Entity Message() => new SdkMessage { Id = Guid.NewGuid(), Name = "Update" };

    private static Entity MessageFilter() => new SdkMessageFilter { Id = Guid.NewGuid() };

    private static Entity CustomApi() => new CustomAPI
    {
        Id = Guid.Parse("cccccccc-0000-0000-0000-000000000001"),
        UniqueName = "contoso_Api"
    };

    #endregion
}
