using PPDS.Cli.Tests.TestHelpers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Tests.Plugins;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Plugins;

/// <summary>
/// GH #1517, #2286: a deployment, and its preview, must not end in success when part of the file was not
/// deployed, and the preview must fail where the deployment would.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DeploySkipsNothingTests : IDisposable
{
    private const string Name = "Contoso.Plugins";
    private const string Handler = "Contoso.Plugins.Handler";
    private const string ApiHandler = "Contoso.Plugins.ApiHandler";
    private static readonly Guid AssemblyId = Guid.NewGuid();
    private static readonly Guid HandlerId = Guid.NewGuid();
    private static readonly Guid ApiHandlerId = Guid.NewGuid();
    private static readonly Guid ApiId = Guid.NewGuid();
    private static readonly Guid InputId = Guid.NewGuid();

    private readonly string _directory = Directory.CreateTempSubdirectory("ppds-deploy-").FullName;
    private readonly Mock<IPluginRegistrationService> _registration = new();
    private readonly Mock<ICustomApiService> _customApis = new();
    private bool _connected;

    public DeploySkipsNothingTests()
    {
        File.WriteAllBytes(Path.Combine(_directory, "plugins.dll"), PluginPackageTestFixture.CreateAssembly(Name));
        _registration.Setup(s => s.UpsertAssemblyAsync(Name, It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(AssemblyId);
        _registration.Setup(s => s.GetAssemblyByNameAsync(Name, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginAssemblyInfo { Id = AssemblyId, Name = Name });
        _registration.Setup(s => s.ListTypesForAssemblyAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _registration.Setup(s => s.UpsertPluginTypeAsync(AssemblyId, Handler, It.IsAny<CancellationToken>())).ReturnsAsync(HandlerId);
        _registration.Setup(s => s.UpsertPluginTypeAsync(AssemblyId, ApiHandler, It.IsAny<CancellationToken>())).ReturnsAsync(ApiHandlerId);
        _customApis.Setup(s => s.RegisterAsync(It.IsAny<CustomApiRegistration>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApiId);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StepWithAnUnknownMessage_Fails(bool dryRun)
    {
        var assembly = Assembly();
        assembly.Types = [new PluginTypeConfig
        {
            TypeName = Handler,
            Steps = [new PluginStepConfig { Name = "Misspelled", Message = "Updaet", Entity = "account", Stage = "PostOperation", Mode = "Synchronous" }]
        }];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Contains("Dataverse has no message named", output);
        Assert.Contains("Updaet", output);
        Assert.Equal([ErrorCodes.Operation.NotFound], AssemblyErrorCodes(output));
    }

    [Fact]
    public async Task StepForATableWithoutTheMessage_HasAnErrorCode()
    {
        _registration.Setup(s => s.GetSdkMessageIdAsync("Create", It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
        var assembly = Assembly();
        assembly.Types = [new PluginTypeConfig
        {
            TypeName = Handler,
            Steps = [new PluginStepConfig { Name = "Misspelled", Message = "Create", Entity = "acount", Stage = "PostOperation", Mode = "Synchronous" }]
        }];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun: false);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.Equal([ErrorCodes.Plugin.MessageFilterNotFound], AssemblyErrorCodes(output));
    }

    public static TheoryData<Exception, string, int> FailedWrites => new()
    {
        // The pooled client sets this on a write that Dataverse did not answer.
        { new TimeoutException("secret") { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } }, ErrorCodes.Operation.WriteNotConfirmed, ExitCodes.Incomplete },
        { new TaskCanceledException("secret") { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } }, ErrorCodes.Operation.WriteNotConfirmed, ExitCodes.Incomplete },
        { new PpdsException(ErrorCodes.Plugin.SetStateFailed, "Not done.", new TimeoutException("secret") { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } }),
            ErrorCodes.Operation.WriteNotConfirmed, ExitCodes.Incomplete },
        { new PpdsException(ErrorCodes.Plugin.VerificationFailed, "Not read back."), ErrorCodes.Plugin.VerificationFailed, ExitCodes.Incomplete },
        // Not sent, or failed before the write.
        { new System.Net.Http.HttpRequestException("secret"), ErrorCodes.Connection.Failed, ExitCodes.Failure },
        { new TaskCanceledException("secret", new TimeoutException()), ErrorCodes.Connection.Timeout, ExitCodes.Failure },
        { new PpdsException(ErrorCodes.Plugin.UserNotFound, "No such user."), ErrorCodes.Plugin.UserNotFound, ExitCodes.Failure },
        { new InvalidOperationException("secret"), ErrorCodes.Operation.Internal, ExitCodes.Failure },
    };

    [Theory]
    [MemberData(nameof(FailedWrites), DisableDiscoveryEnumeration = true)]
    public async Task FailedAssembly_AlwaysHasAnErrorCode(Exception failure, string code, int expectedExit)
    {
        _registration.Setup(s => s.UpsertAssemblyAsync(Name, It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [Assembly()] }, dryRun: false);

        Assert.Equal([code], AssemblyErrorCodes(output));
        Assert.Equal(expectedExit, exit);
        Assert.DoesNotContain("secret", output);
        Assert.Equal(code == ErrorCodes.Operation.WriteNotConfirmed, output.Contains("may have been made", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnansweredWriteAndAnotherFailure_ExitWithIncomplete(bool unansweredFirst)
    {
        const string other = "Contoso.Other";
        File.WriteAllBytes(Path.Combine(_directory, "other.dll"), PluginPackageTestFixture.CreateAssembly(other));
        _registration.Setup(s => s.UpsertAssemblyAsync(Name, It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } });
        _registration.Setup(s => s.UpsertAssemblyAsync(other, It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsException(ErrorCodes.External.DataverseRefused, "Refused."));
        PluginAssemblyConfig[] assemblies = [Assembly(), new() { Name = other, Type = "Assembly", Path = "other.dll" }];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [.. unansweredFirst ? assemblies : Enumerable.Reverse(assemblies)] }, dryRun: false);

        Assert.Equal(ExitCodes.Incomplete, exit);
        string[] codes = [ErrorCodes.Operation.WriteNotConfirmed, ErrorCodes.External.DataverseRefused];
        Assert.Equal(unansweredFirst ? codes : Enumerable.Reverse(codes), AssemblyErrorCodes(output));
    }

    // The Custom API's own error is the top-level one, and the exit code still says to look at the environment first.
    [Theory]
    [InlineData(true, ErrorCodes.Connection.Failed, ExitCodes.Incomplete)]
    [InlineData(false, ErrorCodes.Connection.Failed, ExitCodes.ConnectionError)]
    [InlineData(true, ErrorCodes.CustomApi.PluginTypeNotFound, ExitCodes.Incomplete)]
    [InlineData(false, ErrorCodes.CustomApi.PluginTypeNotFound, ExitCodes.NotFoundError)]
    public async Task RootApiThatFailsAfterAnAssembly_KeepsTheUnansweredWrite(bool unanswered, string apiCode, int expectedExit)
    {
        var failure = new System.Net.Http.HttpRequestException("secret");
        if (unanswered) failure.Data[ExceptionMapper.WriteNotAnsweredKey] = true;
        _registration.Setup(s => s.UpsertAssemblyAsync(Name, It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        // Registered when the file is checked. In the second case it is gone when the Custom API's turn comes.
        var type = new PluginTypeInfo { Id = ApiHandlerId, TypeName = ApiHandler };
        _registration.SetupSequence(s => s.GetPluginTypeByNameAsync(ApiHandler, It.IsAny<CancellationToken>()))
            .ReturnsAsync(type).ReturnsAsync(apiCode == ErrorCodes.CustomApi.PluginTypeNotFound ? null : type);
        _customApis.Setup(s => s.RegisterAsync(It.IsAny<CustomApiRegistration>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.Net.Http.HttpRequestException("secret"));

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [Assembly()], CustomApis = [Api(ApiHandler)] }, dryRun: false);

        Assert.Equal(apiCode, ErrorCode(output));
        Assert.Equal([unanswered ? ErrorCodes.Operation.WriteNotConfirmed : ErrorCodes.Connection.Failed], AssemblyErrorCodes(output));
        Assert.Equal(expectedExit, exit);
    }

    // The write carries the mark of an unanswered one, but the user is who ended it.
    [Theory]
    [InlineData(false, ExitCodes.Failure)]
    [InlineData(true, ExitCodes.Incomplete)]
    public async Task StoppedDuringAWrite_IsCancelled(bool afterAnUnansweredWrite, int expectedExit)
    {
        const string earlier = "Contoso.Earlier";
        File.WriteAllBytes(Path.Combine(_directory, "earlier.dll"), PluginPackageTestFixture.CreateAssembly(earlier));
        _registration.Setup(s => s.UpsertAssemblyAsync(earlier, It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } });
        using var stop = new CancellationTokenSource();
        _registration.Setup(s => s.UpsertAssemblyAsync(Name, It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(stop.Cancel)
            .ThrowsAsync(new TaskCanceledException { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } });
        List<PluginAssemblyConfig> assemblies = [Assembly()];
        if (afterAnUnansweredWrite) assemblies.Insert(0, new() { Name = earlier, Type = "Assembly", Path = "earlier.dll" });

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = assemblies }, dryRun: false, cancellationToken: stop.Token);

        Assert.Equal(ErrorCodes.Operation.Cancelled, ErrorCode(output));
        Assert.Equal(ErrorCodes.Operation.Cancelled, AssemblyErrorCodes(output).Last());
        Assert.Equal(expectedExit, exit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileOfAnotherAssembly_IsRefusedBeforeConnecting(bool dryRun)
    {
        File.WriteAllBytes(Path.Combine(_directory, "plugins.dll"), PluginPackageTestFixture.CreateAssembly("Contoso.Other"));

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [Assembly()] }, dryRun);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("Contoso.Other", output);
        Assert.False(_connected);
    }

    // A type that only handles a Custom API has no step, so it is not among the file's types.
    [Fact]
    public async Task NestedApi_RegistersItsType()
    {
        var assembly = Assembly();
        assembly.Solution = "contoso";
        assembly.CustomApis = [Api(ApiHandler)];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun: false);

        Assert.True(exit == ExitCodes.Success, output);
        _registration.Verify(s => s.UpsertPluginTypeAsync(AssemblyId, ApiHandler, It.IsAny<CancellationToken>()), Times.Once);
        VerifyRegistered(ApiHandlerId, Times.Once());
    }

    // GH #2361: also when the Custom API is unchanged, because an earlier deployment may have left it out.
    [Theory]
    [InlineData(false, null, "contoso")]
    [InlineData(true, null, "contoso")]
    [InlineData(false, "override", "override")]
    public async Task NestedApi_IsAddedToTheSolution(bool exists, string? solutionOverride, string expected)
    {
        var (exit, output) = exists
            ? await DeployExistingAsync(ApiWithParameters(), dryRun: false, solution: "contoso")
            : await DeployAsync(new PluginRegistrationConfig { Assemblies = [AssemblyWithApi("contoso")] }, dryRun: false, solutionOverride);

        Assert.True(exit == ExitCodes.Success, output);
        _customApis.Verify(s => s.AddToSolutionAsync(ApiId, expected, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(exists ? ["AddToSolutionAsync"] : ["RegisterAsync", "AddToSolutionAsync"], CustomApiWrites());
    }

    [Fact]
    public async Task RootApi_IsAddedToTheSolutionOfTheCommand()
    {
        _registration.Setup(s => s.GetPluginTypeByNameAsync(ApiHandler, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginTypeInfo { Id = ApiHandlerId, TypeName = ApiHandler });

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { CustomApis = [Api(ApiHandler)] }, dryRun: false, "override");

        Assert.True(exit == ExitCodes.Success, output);
        _customApis.Verify(s => s.AddToSolutionAsync(ApiId, "override", It.IsAny<CancellationToken>()), Times.Once);
    }

    // GH #2362
    [Theory]
    [InlineData(false, "missing", null)]
    [InlineData(true, "missing", null)]
    [InlineData(false, "contoso", "missing")]
    [InlineData(true, "contoso", "missing")]
    public async Task SolutionThatDoesNotExist_IsRefusedBeforeTheFirstWrite(bool dryRun, string configured, string? solutionOverride)
    {
        _registration.Setup(s => s.RequireUnmanagedSolutionAsync("missing", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsException(ErrorCodes.Solution.NotFound, "Solution 'missing' was not found."));

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [AssemblyWithApi(configured)] }, dryRun, solutionOverride);

        Assert.NotEqual(ExitCodes.Success, exit);
        Assert.Equal(ErrorCodes.Solution.NotFound, ErrorCode(output));
        Assert.Contains("'missing'", output.Replace("\\u0027", "'"));
        VerifyNoWrites();
    }

    [Fact]
    public async Task NestedApi_PreviewWritesNothing()
    {
        var assembly = Assembly();
        assembly.CustomApis = [Api(ApiHandler)];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun: true);

        Assert.True(exit == ExitCodes.Success, output);
        VerifyNoWrites();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootApiWhoseTypeIsNotRegistered_Fails(bool dryRun)
    {
        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [Assembly()], CustomApis = [Api(ApiHandler)] }, dryRun);

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.Equal(ErrorCodes.CustomApi.PluginTypeNotFound, ErrorCode(output));
        VerifyNoWrites();
    }

    // The type of the root entry is not registered, which is not what is wrong with the file.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACustomApiTwiceInTheFile_IsRefusedWithBothPlaces_BeforeItsTypeIsLookedUp(bool dryRun)
    {
        var assembly = AssemblyWithApi("Contoso");

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly], CustomApis = [Api("Contoso.Plugins.NotRegistered")] }, dryRun);

        Assert.NotEqual(ExitCodes.Success, exit);
        Assert.Equal(ErrorCodes.CustomApi.ValidationFailed, ErrorCode(output));
        Assert.Contains($"is in the file 2 times: at the root and under {Name}. Nothing was deployed.", output);
        VerifyNoWrites();
    }

    // Deploy registers a single assembly's types only from "types", so the first write must not happen.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootApiWhoseTypeIsOnlyListed_IsRefusedBeforeTheFirstWrite(bool withPackage)
    {
        var assembly = Assembly();
        assembly.AllTypeNames = [Handler, ApiHandler];
        assembly.Types = [new PluginTypeConfig { TypeName = Handler }];
        List<PluginAssemblyConfig> assemblies = withPackage ? [assembly, new() { Name = "Package", Type = "Nuget" }] : [assembly];

        var error = await Assert.ThrowsAsync<PpdsException>(() => DeployCommand.PlanCustomApisAsync(_registration.Object, _customApis.Object,
            new PluginRegistrationConfig { Assemblies = assemblies, CustomApis = [Api(ApiHandler)] }, CancellationToken.None));

        Assert.Equal(ErrorCodes.CustomApi.PluginTypeNotFound, error.ErrorCode);
    }

    // Dataverse registers a package's types itself, also those the file does not list.
    [Fact]
    public async Task RootApi_WithAPackageInTheFile_IsNotRefusedBeforeTheUpload()
    {
        var package = new PluginAssemblyConfig { Name = Name, Type = "Nuget" };

        var plans = await DeployCommand.PlanCustomApisAsync(_registration.Object, _customApis.Object,
            new PluginRegistrationConfig { Assemblies = [package], CustomApis = [Api(ApiHandler)] }, CancellationToken.None);

        Assert.Single(plans);
    }

    // The preview must not refuse a root-level API whose type the same deployment registers first.
    [Fact]
    public async Task RootApi_PreviewAcceptsATypeThisDeploymentRegisters()
    {
        var assembly = Assembly();
        assembly.Types = [new PluginTypeConfig { TypeName = Handler }];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly], CustomApis = [Api(Handler)] }, dryRun: true);

        Assert.True(exit == ExitCodes.Success, output);
        VerifyNoWrites();
    }

    // GH #2313: deploying the same file again succeeds and leaves the Custom API alone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnchangedApi_IsNotWritten(bool dryRun)
    {
        var (exit, output) = await DeployExistingAsync(ApiWithParameters(), dryRun);

        Assert.True(exit == ExitCodes.Success, output);
        Assert.Empty(CustomApiWrites());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedApi_IsUpdatedInPlace(bool dryRun)
    {
        var api = ApiWithParameters();
        api.Description = "New description";
        api.IsPrivate = true;
        api.Parameters![0].DisplayName = "New input name";
        api.Parameters.Add(new() { Name = "Added", Type = "String", Direction = "Input", IsOptional = true });

        var (exit, output) = await DeployExistingAsync(api, dryRun);

        Assert.True(exit == ExitCodes.Success, output);
        if (dryRun)
        {
            Assert.Empty(CustomApiWrites());
            return;
        }
        Assert.Equal(["UpdateAsync", "UpdateParameterAsync", "AddParameterAsync"], CustomApiWrites());
        var update = new CustomApiUpdateRequest(Description: "New description", IsPrivate: true);
        var inputUpdate = new CustomApiParameterUpdateRequest(DisplayName: "New input name");
        _customApis.Verify(s => s.UpdateAsync(ApiId, update, It.IsAny<CancellationToken>()), Times.Once);
        _customApis.Verify(s => s.UpdateParameterAsync(InputId, inputUpdate, It.IsAny<CancellationToken>()), Times.Once);
        _customApis.Verify(s => s.AddParameterAsync(ApiId, It.Is<CustomApiParameterRegistration>(p => p.UniqueName == "Added" && p.Direction == "Request"), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task ApiWithAnotherPluginType_IsPointedAtTheTypeInTheFile()
    {
        var (exit, output) = await DeployExistingAsync(ApiWithParameters(), dryRun: false, stored => stored with { PluginTypeId = Guid.NewGuid() });

        Assert.True(exit == ExitCodes.Success, output);
        Assert.Equal(["UpdateAsync"], CustomApiWrites());
        var update = new CustomApiUpdateRequest(PluginTypeId: ApiHandlerId);
        _customApis.Verify(s => s.UpdateAsync(ApiId, update, It.IsAny<CancellationToken>()), Times.Once);
    }

    // Dataverse sets these values only when the row is created, so nothing in the file may be written.
    [Theory]
    [InlineData("bindingType")]
    [InlineData("isFunction")]
    [InlineData("allowedProcessingStepType")]
    [InlineData("type")]
    [InlineData("isOptional")]
    public async Task ChangeDataverseCannotMake_IsRefusedBeforeTheFirstWrite(string field)
    {
        foreach (var dryRun in new[] { false, true })
        {
            var api = ApiWithParameters();
            switch (field)
            {
                case "bindingType": api.BindingType = "Entity"; api.BoundEntity = "account"; break;
                case "isFunction": api.IsFunction = true; break;
                case "allowedProcessingStepType": api.AllowedProcessingStepType = "AsyncOnly"; break;
                case "type": api.Parameters![1].Type = "Decimal"; break;
                case "isOptional": api.Parameters![0].IsOptional = false; break;
            }

            var (exit, output) = await DeployExistingAsync(api, dryRun);

            Assert.Equal(ExitCodes.InvalidArguments, exit);
            Assert.Equal(ErrorCodes.CustomApi.ValidationFailed, ErrorCode(output));
            Assert.Contains($"cannot change {field} after registration", output);
            VerifyNoWrites();
        }
    }

    [Fact]
    public async Task ParameterThatIsNotInTheFile_IsReportedAndKept()
    {
        var api = ApiWithParameters();
        api.Parameters!.RemoveAt(1);

        var (exit, output) = await DeployExistingAsync(api, dryRun: false);

        Assert.True(exit == ExitCodes.Success, output);
        Assert.Empty(CustomApiWrites());
        Assert.Contains("Total", output);
        Assert.Contains("which is not in the file", output);
        Assert.Contains("remove-parameter contoso_Api Total --direction output", output);
    }

    // GH #2315: an older version stored the input as an output. Both now share a name, so the warning says which one to remove.
    [Fact]
    public async Task InputStoredAsAnOutput_IsAddedAndTheOutputReported()
    {
        var (exit, output) = await DeployExistingAsync(ApiWithParameters(), dryRun: false, stored => stored with
        {
            RequestParameters = [], ResponseProperties = [.. stored.RequestParameters, .. stored.ResponseProperties]
        });

        Assert.True(exit == ExitCodes.Success, output);
        Assert.Equal(["AddParameterAsync"], CustomApiWrites());
        Assert.Contains("an older PPDS version registered inputs as outputs", output);
        Assert.Contains("remove-parameter contoso_Api Value --direction output", output);
    }

    // Entity and EntityCollection without a table are open types, which a new Custom API could already have.
    [Theory]
    [InlineData("Entity", true)]
    [InlineData("EntityCollection", true)]
    [InlineData("EntityReference", false)]
    public async Task ParameterWithoutATable_IsAddedToARegisteredApiIfItsTypeCanBeOpen(string type, bool added)
    {
        var api = ApiWithParameters();
        api.Parameters!.Add(new() { Name = "Result", Type = type, Direction = "Output" });

        var (exit, output) = await DeployExistingAsync(api, dryRun: false);

        if (added)
        {
            Assert.True(exit == ExitCodes.Success, output);
            Assert.Equal(["AddParameterAsync"], CustomApiWrites());
        }
        else
        {
            Assert.Equal(ExitCodes.InvalidArguments, exit);
            Assert.Contains("logicalEntityName is required", output);
            VerifyNoWrites();
        }
    }

    // The file does not give a display name, so one that was changed in Dataverse stays.
    [Fact]
    public async Task OmittedParameterDisplayName_IsNotOverwritten()
    {
        var (exit, output) = await DeployExistingAsync(ApiWithParameters(), dryRun: false, stored => stored with
        {
            RequestParameters = [stored.RequestParameters[0] with { DisplayName = "Changed in Dataverse" }]
        });

        Assert.True(exit == ExitCodes.Success, output);
        Assert.Empty(CustomApiWrites());
    }

    // The service reads a type back as its name, so a number in the file must not look like a change.
    [Fact]
    public async Task TypeGivenAsItsNumber_IsUnchanged()
    {
        var api = ApiWithParameters();
        api.Parameters![0].Type = "10";

        var (exit, output) = await DeployExistingAsync(api, dryRun: false);

        Assert.True(exit == ExitCodes.Success, output);
        Assert.Empty(CustomApiWrites());
    }

    // GH #2315: the file says Input and Output, the service Request and Response.
    [Theory]
    [InlineData("Input", "Request")]
    [InlineData("Output", "Response")]
    [InlineData("output", "Response")]
    public async Task NewApi_RegistersEachParameterInItsDirection(string direction, string expected)
    {
        var api = Api(ApiHandler);
        api.Parameters = [new() { Name = "Value", Type = "String", Direction = direction }];
        var assembly = Assembly();
        assembly.CustomApis = [api];

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun: false);

        Assert.True(exit == ExitCodes.Success, output);
        _customApis.Verify(s => s.RegisterAsync(It.Is<CustomApiRegistration>(r => r.Parameters!.Single().Direction == expected),
            It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("direction")]
    [InlineData("type")]
    [InlineData("typeNumber")]
    [InlineData("bindingType")]
    [InlineData("duplicate")]
    public async Task ValuePpdsDoesNotKnow_IsRefusedBeforeTheFirstWrite(string problem)
    {
        var api = ApiWithParameters();
        var assembly = Assembly();
        assembly.CustomApis = [api];
        switch (problem)
        {
            case "direction": api.Parameters![0].Direction = "Inward"; break;
            case "type": api.Parameters![0].Type = "Text"; break;
            case "typeNumber": api.Parameters![0].Type = "99"; break;
            case "bindingType": api.BindingType = "Table"; break;
            case "duplicate": assembly.CustomApis.Add(ApiWithParameters()); break;
        }

        var (exit, output) = await DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun: false);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal(ErrorCodes.CustomApi.ValidationFailed, ErrorCode(output));
        VerifyNoWrites();
    }

    private Task<(int Exit, string Output)> DeployExistingAsync(CustomApiConfig api, bool dryRun, Func<CustomApiInfo, CustomApiInfo>? change = null, string? solution = null)
    {
        var stored = new CustomApiInfo
        {
            Id = ApiId, UniqueName = "contoso_Api", DisplayName = "Api", Name = "Api", Description = "Description", PluginTypeId = ApiHandlerId,
            RequestParameters = [new() { Id = InputId, UniqueName = "Value", Name = "Value", DisplayName = "Value", Type = "String", IsOptional = true }],
            ResponseProperties = [new() { Id = Guid.NewGuid(), UniqueName = "Total", Name = "Total", DisplayName = "Total", Type = "Integer" }]
        };
        _customApis.Setup(s => s.GetAsync("contoso_Api", It.IsAny<CancellationToken>())).ReturnsAsync(change?.Invoke(stored) ?? stored);
        _registration.Setup(s => s.GetPluginTypeByNameAsync(ApiHandler, AssemblyId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginTypeInfo { Id = ApiHandlerId, TypeName = ApiHandler });
        var assembly = Assembly();
        assembly.Solution = solution;
        assembly.CustomApis = [api];
        return DeployAsync(new PluginRegistrationConfig { Assemblies = [assembly] }, dryRun);
    }

    private IEnumerable<string> CustomApiWrites() => _customApis.Invocations.Select(call => call.Method.Name).Where(name => name != "GetAsync");

    private static PluginAssemblyConfig Assembly() => new() { Name = Name, Type = "Assembly", Path = "plugins.dll" };

    private static PluginAssemblyConfig AssemblyWithApi(string solution)
    {
        var assembly = Assembly();
        assembly.Solution = solution;
        assembly.CustomApis = [Api(ApiHandler)];
        return assembly;
    }

    private static CustomApiConfig Api(string typeName) => new() { UniqueName = "contoso_Api", DisplayName = "Api", PluginTypeName = typeName };

    private static IEnumerable<string?> AssemblyErrorCodes(string output)
    {
        using var json = JsonDocument.Parse(output);
        return json.RootElement.GetProperty("data").EnumerateArray()
            .Select(assembly => assembly.TryGetProperty("errorCode", out var code) ? code.GetString() : null).ToList();
    }

    private static string? ErrorCode(string output)
    {
        using var json = JsonDocument.Parse(output);
        return json.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private static CustomApiConfig ApiWithParameters()
    {
        var api = Api(ApiHandler);
        api.Description = "Description";
        api.Parameters =
        [
            new() { Name = "Value", Type = "String", Direction = "Input", IsOptional = true },
            new() { Name = "Total", Type = "Integer", Direction = "Output" }
        ];
        return api;
    }

    private void VerifyRegistered(Guid? typeId, Times times) => _customApis.Verify(s => s.RegisterAsync(
        It.Is<CustomApiRegistration>(r => typeId == null || r.PluginTypeId == typeId), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()), times);

    private void VerifyNoWrites()
    {
        Assert.Empty(CustomApiWrites());
        Assert.DoesNotContain(_registration.Invocations, call => call.Method.Name.StartsWith("Upsert", StringComparison.Ordinal));
    }

    private async Task<(int Exit, string Output)> DeployAsync(PluginRegistrationConfig config, bool dryRun, string? solutionOverride = null,
        CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(_directory, "registrations.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(config));
        using var output = new StringWriter();
        var exit = await DeployCommand.ExecuteAsync(new FileInfo(path), null, null, solutionOverride, clean: false, dryRun,
            new GlobalOptionValues { OutputFormat = OutputFormat.Json }, cancellationToken,
            _ =>
            {
                _connected = true;
                return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation().AddSingleton(_registration.Object)
                    .AddSingleton(_customApis.Object).BuildServiceProvider());
            },
            outputWriter: new JsonOutputWriter(output));
        return (exit, output.ToString());
    }
}
