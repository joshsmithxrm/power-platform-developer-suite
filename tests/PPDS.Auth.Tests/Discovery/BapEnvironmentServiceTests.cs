using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using Xunit;

namespace PPDS.Auth.Tests.Discovery;

public class BapEnvironmentServiceTests
{
    private static HttpClient CreateMockHttpClient(HttpStatusCode statusCode, string content)
    {
        var handler = new MockHttpMessageHandler(statusCode, content);
        return new HttpClient(handler);
    }

    [Fact]
    public async Task DiscoverEnvironments_MapsJsonToDiscoveredEnvironments()
    {
        var json = @"{ ""value"": [{ ""name"": ""env-id-1"", ""properties"": { ""displayName"": ""Contoso Dev"", ""azureRegion"": ""westus"", ""environmentSku"": ""Developer"", ""tenantId"": ""00000000-0000-0000-0000-000000000002"", ""linkedEnvironmentMetadata"": { ""resourceId"": ""00000000-0000-0000-0000-000000000001"", ""friendlyName"": ""Contoso Dev"", ""uniqueName"": ""unq00000001"", ""domainName"": ""contoso"", ""version"": ""9.2.26033.179"", ""instanceUrl"": ""https://contoso.crm.dynamics.com/"", ""instanceState"": ""Ready"" } } }] }";

        using var client = CreateMockHttpClient(HttpStatusCode.OK, json);
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var result = await service.DiscoverEnvironmentsAsync();

        result.Should().HaveCount(1);
        var env = result[0];
        env.FriendlyName.Should().Be("Contoso Dev");
        env.UniqueName.Should().Be("unq00000001");
        env.ApiUrl.Should().Be("https://contoso.crm.dynamics.com/");
        env.UrlName.Should().Be("contoso");
        env.EnvironmentId.Should().Be("env-id-1");
        env.Region.Should().Be("westus");
        env.State.Should().Be(0); // Ready
        env.OrganizationType.Should().Be(13); // Developer
        env.EnvironmentType.Should().Be("Developer");
        env.Version.Should().Be("9.2.26033.179");
        env.Id.Should().Be(System.Guid.Parse("00000000-0000-0000-0000-000000000001"));
        env.TenantId.Should().Be(System.Guid.Parse("00000000-0000-0000-0000-000000000002"));
    }

    [Fact]
    public async Task DiscoverEnvironments_SkipsNonDataverseEnvironments()
    {
        var json = @"{ ""value"": [
            { ""name"": ""env-1"", ""properties"": { ""displayName"": ""With Dataverse"", ""azureRegion"": ""westus"", ""environmentSku"": ""Developer"", ""linkedEnvironmentMetadata"": { ""resourceId"": ""00000000-0000-0000-0000-000000000001"", ""friendlyName"": ""With Dataverse"", ""uniqueName"": ""unq1"", ""domainName"": ""org1"", ""instanceUrl"": ""https://org1.crm.dynamics.com/"", ""instanceState"": ""Ready"" } } },
            { ""name"": ""env-2"", ""properties"": { ""displayName"": ""Default (no Dataverse)"", ""environmentSku"": ""Default"" } }
        ] }";

        using var client = CreateMockHttpClient(HttpStatusCode.OK, json);
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var result = await service.DiscoverEnvironmentsAsync();

        result.Should().HaveCount(1);
        result[0].FriendlyName.Should().Be("With Dataverse");
    }

    [Fact]
    public async Task DiscoverEnvironments_Throws_OnForbidden()
    {
        var json = @"{ ""error"": { ""code"": ""Forbidden"", ""message"": ""Not registered"" } }";
        using var client = CreateMockHttpClient(HttpStatusCode.Forbidden, json);
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var act = () => service.DiscoverEnvironmentsAsync();

        var ex = await act.Should().ThrowAsync<AuthenticationException>();
        ex.Which.ErrorCode.Should().Be("Auth.BapApiForbidden");
    }

    [Fact]
    public async Task DiscoverEnvironments_Throws_OnUnauthorized()
    {
        using var client = CreateMockHttpClient(HttpStatusCode.Unauthorized, "");
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var act = () => service.DiscoverEnvironmentsAsync();

        var ex = await act.Should().ThrowAsync<AuthenticationException>();
        ex.Which.ErrorCode.Should().Be("Auth.BapApiUnauthorized");
    }

    [Fact]
    public async Task DiscoverEnvironments_Throws_OnServerError()
    {
        using var client = CreateMockHttpClient(HttpStatusCode.InternalServerError, "Internal Server Error");
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var act = () => service.DiscoverEnvironmentsAsync();

        var ex = await act.Should().ThrowAsync<AuthenticationException>();
        ex.Which.ErrorCode.Should().Be("Auth.BapApiError");
    }

    [Fact]
    public async Task DiscoverEnvironments_Throws_OnTimeout()
    {
        // AC-32: a TaskCanceledException from a non-cancelled token (HttpClient timeout shape)
        // must surface as AuthenticationException with Auth.BapApiTimeout.
        using var client = new HttpClient(new TimeoutMessageHandler());
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var act = () => service.DiscoverEnvironmentsAsync();

        var ex = await act.Should().ThrowAsync<AuthenticationException>();
        ex.Which.ErrorCode.Should().Be("Auth.BapApiTimeout");
        ex.Which.InnerException.Should().BeOfType<TaskCanceledException>();
    }

    [Fact]
    public async Task DiscoverEnvironments_PropagatesCancellation_WhenTokenCancelled()
    {
        using var client = new HttpClient(new TimeoutMessageHandler());
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => service.DiscoverEnvironmentsAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task DiscoverEnvironments_ReturnsEmpty_WhenNoValueProperty()
    {
        var json = @"{ }";
        using var client = CreateMockHttpClient(HttpStatusCode.OK, json);
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var result = await service.DiscoverEnvironmentsAsync();

        result.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Production", 0)]
    [InlineData("Sandbox", 5)]
    [InlineData("Developer", 13)]
    [InlineData("Trial", 11)]
    [InlineData("Default", -1)]
    public async Task DiscoverEnvironments_MapsEnvironmentSku(string sku, int expectedOrgType)
    {
        var json = $@"{{ ""value"": [{{ ""name"": ""env-1"", ""properties"": {{ ""displayName"": ""Test"", ""environmentSku"": ""{sku}"", ""linkedEnvironmentMetadata"": {{ ""resourceId"": ""00000000-0000-0000-0000-000000000001"", ""friendlyName"": ""Test"", ""uniqueName"": ""unq1"", ""domainName"": ""org1"", ""instanceUrl"": ""https://org1.crm.dynamics.com/"", ""instanceState"": ""Ready"" }} }} }}] }}";

        using var client = CreateMockHttpClient(HttpStatusCode.OK, json);
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var result = await service.DiscoverEnvironmentsAsync();

        result.Should().HaveCount(1);
        result[0].OrganizationType.Should().Be(expectedOrgType);
    }

    [Fact]
    public async Task DiscoverEnvironments_MapsNonReadyState()
    {
        var json = @"{ ""value"": [{ ""name"": ""env-1"", ""properties"": { ""displayName"": ""Test"", ""environmentSku"": ""Sandbox"", ""linkedEnvironmentMetadata"": { ""resourceId"": ""00000000-0000-0000-0000-000000000001"", ""friendlyName"": ""Test"", ""uniqueName"": ""unq1"", ""domainName"": ""org1"", ""instanceUrl"": ""https://org1.crm.dynamics.com/"", ""instanceState"": ""Provisioning"" } } }] }";

        using var client = CreateMockHttpClient(HttpStatusCode.OK, json);
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var result = await service.DiscoverEnvironmentsAsync();

        result.Should().HaveCount(1);
        result[0].State.Should().Be(1); // Not Ready
    }

    [Fact]
    public async Task DiscoverEnvironments_ResultsOrderedByFriendlyName()
    {
        var json = @"{ ""value"": [
            { ""name"": ""env-2"", ""properties"": { ""displayName"": ""Zebra"", ""environmentSku"": ""Sandbox"", ""linkedEnvironmentMetadata"": { ""resourceId"": ""00000000-0000-0000-0000-000000000001"", ""friendlyName"": ""Zebra"", ""uniqueName"": ""unq2"", ""domainName"": ""org2"", ""instanceUrl"": ""https://org2.crm.dynamics.com/"", ""instanceState"": ""Ready"" } } },
            { ""name"": ""env-1"", ""properties"": { ""displayName"": ""Alpha"", ""environmentSku"": ""Developer"", ""linkedEnvironmentMetadata"": { ""resourceId"": ""00000000-0000-0000-0000-000000000003"", ""friendlyName"": ""Alpha"", ""uniqueName"": ""unq1"", ""domainName"": ""org1"", ""instanceUrl"": ""https://org1.crm.dynamics.com/"", ""instanceState"": ""Ready"" } } }
        ] }";

        using var client = CreateMockHttpClient(HttpStatusCode.OK, json);
        using var service = new BapEnvironmentService(client, "https://api.bap.microsoft.com", _ => Task.FromResult("fake-token"));

        var result = await service.DiscoverEnvironmentsAsync();

        result.Should().HaveCount(2);
        result[0].FriendlyName.Should().Be("Alpha");
        result[1].FriendlyName.Should().Be("Zebra");
    }

    private class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _content;

        public MockHttpMessageHandler(HttpStatusCode statusCode, string content)
        {
            _statusCode = statusCode;
            _content = content;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_content, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }

    /// <summary>
    /// Handler that throws TaskCanceledException as if HttpClient hit its own timeout
    /// (i.e., not because the caller's CancellationToken was cancelled). This is the
    /// shape BapEnvironmentService translates to Auth.BapApiTimeout.
    /// </summary>
    private class TimeoutMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TaskCanceledException("Simulated HttpClient timeout.");
        }
    }
}
