using System.Text;
using System.Text.Json;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Registration;
using Xunit;

namespace PPDS.Cli.Tests.Plugins.Registration;

// GH #2142: the extension's Plugins panel replaces the binary of the assembly or package the user selected.
// It sends that record's id and the file content, with no name. The daemon updates that one record by id,
// never one found by name, and still refuses a request with neither a name nor an id.
public partial class PluginReconciliationWriteTests
{
    private static readonly byte[] UploadBytes = [0x4D, 0x5A, 0x90];

    [Fact]
    public async Task Rpc_RegisterAssembly_WithTheExtensionsIdAndContent_UpdatesThatAssemblyById()
    {
        var assemblyId = Guid.NewGuid();
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UpdateAssemblyContentAsync(assemblyId,
                It.Is<byte[]>(b => b.SequenceEqual(UploadBytes)), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(assemblyId);
        using var fixture = await RpcFixture.CreateAsync(registration.Object);

        // The exact parameter object the extension's daemon client builds for this upload.
        var response = await InvokeWireAsync(fixture.Handler, "plugins/registerAssembly", new Dictionary<string, object?>
        {
            ["id"] = assemblyId.ToString(),
            ["content"] = Convert.ToBase64String(UploadBytes),
            ["environmentUrl"] = "https://offline.invalid",
            ["profileName"] = "offline",
        });

        using var json = JsonDocument.Parse(response);
        Assert.False(json.RootElement.TryGetProperty("error", out _), Encoding.UTF8.GetString(response));
        Assert.Equal(assemblyId.ToString(), json.RootElement.GetProperty("result").GetProperty("id").GetString());
        registration.VerifyAll();
        Assert.Single(registration.Invocations); // No name lookup, no upsert by name.
    }

    [Fact]
    public async Task Rpc_RegisterPackage_WithTheExtensionsIdAndContent_UpdatesThatPackageById()
    {
        var packageId = Guid.NewGuid();
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UpdatePackageAsync(packageId.ToString(),
                It.Is<byte[]>(b => b.SequenceEqual(UploadBytes)), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(packageId);
        using var fixture = await RpcFixture.CreateAsync(registration.Object);

        var response = await InvokeWireAsync(fixture.Handler, "plugins/registerPackage", new Dictionary<string, object?>
        {
            ["id"] = packageId.ToString(),
            ["content"] = Convert.ToBase64String(UploadBytes),
            ["environmentUrl"] = "https://offline.invalid",
            ["profileName"] = "offline",
        });

        using var json = JsonDocument.Parse(response);
        Assert.False(json.RootElement.TryGetProperty("error", out _), Encoding.UTF8.GetString(response));
        Assert.Equal(packageId.ToString(), json.RootElement.GetProperty("result").GetProperty("id").GetString());
        registration.VerifyAll();
        Assert.Single(registration.Invocations);
    }

    [Theory]
    [InlineData("plugins/registerAssembly")]
    [InlineData("plugins/registerPackage")]
    public async Task Rpc_RegisterUpload_WithNeitherNameNorId_IsRefusedAsARequiredField(string method)
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        using var fixture = await RpcFixture.CreateAsync(registration.Object);

        var response = await InvokeWireAsync(fixture.Handler, method, new { content = Convert.ToBase64String(UploadBytes) });

        using var json = JsonDocument.Parse(response);
        var error = json.RootElement.GetProperty("error");
        Assert.Contains(ErrorCodes.Validation.RequiredField, error.GetRawText());
        Assert.Contains("'name' or 'id'", error.GetProperty("message").GetString());
        Assert.Empty(registration.Invocations);
    }

    [Theory]
    [InlineData("assembly", "Contoso.Plugins", "8d1c7f0e-3c55-4f57-9a43-0b6b2f6f2a10", ErrorCodes.Validation.InvalidArguments)]
    [InlineData("package", "Contoso.Plugins", "8d1c7f0e-3c55-4f57-9a43-0b6b2f6f2a10", ErrorCodes.Validation.InvalidArguments)]
    [InlineData("assembly", null, "not-a-guid", ErrorCodes.Validation.RequiredField)]
    [InlineData("package", null, "not-a-guid", ErrorCodes.Validation.RequiredField)]
    public async Task Rpc_RegisterUpload_ByIdWithANameOrABadId_IsRefusedBeforeAnyLookupOrWrite(
        string kind, string? name, string id, string expectedCode)
    {
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        using var fixture = await RpcFixture.CreateAsync(registration.Object);
        var content = Convert.ToBase64String(UploadBytes);

        var ex = await Assert.ThrowsAsync<RpcException>(() => kind == "assembly"
            ? fixture.Handler.PluginsRegisterAssemblyAsync(name: name, content: content, id: id)
            : fixture.Handler.PluginsRegisterPackageAsync(name: name, content: content, id: id));

        Assert.Equal(expectedCode, ex.StructuredErrorCode);
        Assert.Empty(registration.Invocations);
    }

    [Fact]
    public async Task Rpc_RegisterAssembly_ById_PassesTheServiceRefusalOnWithItsCode()
    {
        var assemblyId = Guid.NewGuid();
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UpdateAssemblyContentAsync(assemblyId, It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsException(ErrorCodes.Validation.InvalidValue,
                "The file is assembly 'Other', but the selected record is assembly 'Contoso.Plugins'."));
        using var fixture = await RpcFixture.CreateAsync(registration.Object);

        var ex = await Assert.ThrowsAsync<RpcException>(() => fixture.Handler.PluginsRegisterAssemblyAsync(
            content: Convert.ToBase64String(UploadBytes), id: assemblyId.ToString()));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.StructuredErrorCode);
        Assert.Contains("selected record is assembly 'Contoso.Plugins'", ex.Message);
    }

    [Fact]
    public async Task Rpc_RegisterAssembly_ByName_StillUpsertsByName()
    {
        var assemblyId = Guid.NewGuid();
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UpsertAssemblyAsync("Contoso.Plugins", It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(assemblyId);
        using var fixture = await RpcFixture.CreateAsync(registration.Object);

        var result = await fixture.Handler.PluginsRegisterAssemblyAsync("Contoso.Plugins", Convert.ToBase64String(UploadBytes));

        Assert.Equal(assemblyId.ToString(), result.Id);
        registration.VerifyAll();
        Assert.Single(registration.Invocations);
    }

    // GH #2162: a refused upload by name reaches the caller with its reason, not as a redacted internal error.
    [Theory]
    [InlineData("assembly")]
    [InlineData("package")]
    public async Task Rpc_RegisterUpload_ByName_PassesTheReasonDataverseGaveOn(string kind)
    {
        var refusal = new PpdsException(ErrorCodes.Plugin.UploadRefused, "Dataverse refused the upload: Handler is missing.");
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UpsertAssemblyAsync("Contoso.Plugins", It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        registration.Setup(s => s.UpsertPackageAsync("Contoso.Plugins", It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        using var fixture = await RpcFixture.CreateAsync(registration.Object);
        var content = Convert.ToBase64String(UploadBytes);

        var ex = await Assert.ThrowsAsync<RpcException>(() => kind == "assembly"
            ? fixture.Handler.PluginsRegisterAssemblyAsync("Contoso.Plugins", content)
            : fixture.Handler.PluginsRegisterPackageAsync("Contoso.Plugins", content));

        Assert.Equal(ErrorCodes.Plugin.UploadRefused, ex.StructuredErrorCode);
        Assert.Contains("Handler is missing", ex.Message);
    }

    // The full name of an assembly holds a PublicKeyToken, which is not a secret. The reason comes after it.
    [Fact]
    public async Task Rpc_RegisterUpload_KeepsTheReasonAfterAnAssemblyName()
    {
        const string text = "Could not load 'Contoso.Shared, Version=1.0.0.0, PublicKeyToken=31bf3856ad364e35' or one of its dependencies. The system cannot find the file specified.";
        var fault = new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { Message = text }, new FaultReason(text));
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UpsertAssemblyAsync("Contoso.Plugins", It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsException(ErrorCodes.Plugin.UploadRefused, "Dataverse refused the assembly: " + text, fault));
        using var fixture = await RpcFixture.CreateAsync(registration.Object);

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            fixture.Handler.PluginsRegisterAssemblyAsync("Contoso.Plugins", Convert.ToBase64String(UploadBytes)));

        Assert.Equal("Dataverse refused the assembly: " + text, ex.Message);
    }

    // #2418: a handler that passes the error on itself gives the same cleaned reason as the shared error handling.
    [Theory]
    [InlineData("The upload failed.", "The upload failed. Dataverse refused the request: Handler (id) is missing; Password=***REDACTED***")]
    [InlineData("Refused: {0}", "Refused: Handler (id) is missing; Password=***REDACTED***")]
    public async Task Rpc_RegisterUpload_CleansTheReasonDataverseGave(string message, string expected)
    {
        var text = $"Handler {Guid.NewGuid()} is missing; Password=hunter2\r\n   at Microsoft.Crm.Upload.Run(String name)";
        var fault = new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { Message = text }, new FaultReason(text));
        var registration = new Mock<IPluginRegistrationService>(MockBehavior.Strict);
        registration.Setup(s => s.UpsertAssemblyAsync("Contoso.Plugins", It.IsAny<byte[]>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PpdsException(ErrorCodes.Plugin.UploadRefused, string.Format(message, text), fault));
        using var fixture = await RpcFixture.CreateAsync(registration.Object);

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            fixture.Handler.PluginsRegisterAssemblyAsync("Contoso.Plugins", Convert.ToBase64String(UploadBytes)));

        Assert.Equal(ErrorCodes.Plugin.UploadRefused, ex.StructuredErrorCode);
        Assert.Equal(expected, ex.Message);
    }
}
