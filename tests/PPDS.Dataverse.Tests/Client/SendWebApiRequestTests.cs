using System.Net;
using System.Reflection;
using System.ServiceModel;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Dataverse.Client;
using Xunit;

namespace PPDS.Dataverse.Tests.Client;

/// <summary>
/// #2272: the HTTP requests that the real <see cref="ServiceClient"/> sends for <see cref="DataverseClient.SendWebApiAsync"/>.
/// It removes some headers a caller gives, so a mocked client would not show what Dataverse receives. Nothing leaves the
/// machine: the client's HTTP handler is a recorder.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SendWebApiRequestTests
{
    private static readonly Dictionary<string, string> Strong = new() { ["Consistency"] = "Strong" };

    [Fact]
    public async Task StrongConsistency_IsSentWithThatRequestOnly()
    {
        var recorder = new Recorder();
        using var service = Service(recorder);
        using var client = new DataverseClient(service);

        await client.SendWebApiAsync(HttpMethod.Get, "first", null, Strong, CancellationToken.None);
        await client.SendWebApiAsync(HttpMethod.Get, "second", null, null, CancellationToken.None);

        Assert.Equal(["Strong", null], recorder.Requests.Select(r => r.Header("Consistency")));
        Assert.False(service.ForceServerMetadataCacheConsistency);
    }

    [Fact]
    public async Task StrongConsistency_IsSwitchedOffAfterARefusedRequest()
    {
        var recorder = new Recorder { Status = HttpStatusCode.NotFound, Answer = """{"error":{"code":"0x80060888","message":"No such column."}}""" };
        using var service = Service(recorder);
        using var client = new DataverseClient(service);

        var fault = await Assert.ThrowsAsync<FaultException<OrganizationServiceFault>>(
            () => client.SendWebApiAsync(HttpMethod.Get, "x", null, Strong, CancellationToken.None));

        Assert.Equal(unchecked((int)0x80060888), fault.Detail.ErrorCode);
        Assert.Equal("Strong", Assert.Single(recorder.Requests).Header("Consistency"));
        Assert.False(service.ForceServerMetadataCacheConsistency);
    }

    [Fact]
    public async Task StrongConsistency_StaysOnForAClientThatAlwaysUsesIt()
    {
        var recorder = new Recorder();
        using var service = Service(recorder);
        service.ForceServerMetadataCacheConsistency = true;
        using var client = new DataverseClient(service);

        await client.SendWebApiAsync(HttpMethod.Get, "x", null, Strong, CancellationToken.None);

        Assert.Equal("Strong", Assert.Single(recorder.Requests).Header("Consistency"));
        Assert.True(service.ForceServerMetadataCacheConsistency);
    }

    [Fact]
    public async Task StrongConsistency_ThatThisDataverseDoesNotSupport_SendsNothing()
    {
        var recorder = new Recorder();
        using var service = Service(recorder, new Version(9, 0, 0, 1));
        using var client = new DataverseClient(service);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.SendWebApiAsync(HttpMethod.Get, "x", null, Strong, CancellationToken.None));

        Assert.Empty(recorder.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "<html>Bad gateway</html>")]
    [InlineData(HttpStatusCode.Forbidden, "<html>Forbidden</html>")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.Forbidden, "[]")]
    [InlineData(HttpStatusCode.Forbidden, "{\"message\":\"Blocked.\"}")]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":\"Blocked.\"}")]
    public async Task AnswerThatIsNotFromDataverse_IsAnHttpErrorThatSaysSo(HttpStatusCode status, string page)
    {
        var recorder = new Recorder { Status = status, Answer = page };
        using var service = Service(recorder);
        using var client = new DataverseClient(service);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.SendWebApiAsync(HttpMethod.Put, "x", "{}", null, CancellationToken.None));

        Assert.Contains("not from Dataverse", ex.Message);
    }

    [Fact]
    public async Task Timeout_IsNotReportedAsACancellation()
    {
        using var service = Service(new Recorder { Failure = new TaskCanceledException("timeout", new TimeoutException()) });
        using var client = new DataverseClient(service);

        await Assert.ThrowsAsync<TimeoutException>(() => client.SendWebApiAsync(HttpMethod.Put, "x", "{}", null, CancellationToken.None));
    }

    [Fact]
    public async Task CancellationByTheCaller_StaysOne()
    {
        using var cancel = new CancellationTokenSource();
        using var service = Service(new Recorder { OnSend = cancel.Cancel });
        using var client = new DataverseClient(service);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendWebApiAsync(HttpMethod.Put, "x", "{}", null, cancel.Token));
    }

    [Fact]
    public async Task Put_SendsTheBodyAndTheHeadersOfAColumnUpdate()
    {
        var recorder = new Recorder { Status = HttpStatusCode.NoContent, Answer = "" };
        using var service = Service(recorder);
        using var client = new DataverseClient(service);

        var answer = await client.SendWebApiAsync(HttpMethod.Put, "EntityDefinitions(LogicalName='account')", """{"a":"ü"}""",
            new Dictionary<string, string> { ["MSCRM.MergeLabels"] = "true", ["MSCRM.SolutionUniqueName"] = "Synthetic" }, CancellationToken.None);

        var put = Assert.Single(recorder.Requests);
        Assert.Equal("", answer);
        Assert.Equal((HttpMethod.Put, """{"a":"ü"}"""), (put.Method, put.Body));
        Assert.EndsWith("/EntityDefinitions(LogicalName='account')", put.Uri.OriginalString);
        Assert.Equal(("true", "Synthetic"), (put.Header("MSCRM.MergeLabels"), put.Header("MSCRM.SolutionUniqueName")));
        Assert.Equal("application/json", put.ContentType);
    }

    private sealed record Sent(HttpMethod Method, Uri Uri, string Body, string? ContentType, Dictionary<string, string> Headers)
    {
        internal string? Header(string name) => Headers.GetValueOrDefault(name);
    }

    private sealed class Recorder : HttpMessageHandler
    {
        internal List<Sent> Requests { get; } = [];
        internal HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        internal string Answer { get; init; } = "{}";
        internal Exception? Failure { get; init; }
        internal Action? OnSend { get; init; }

        private bool _started;

        internal void Start() => _started = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!_started)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}"), RequestMessage = request };

            Requests.Add(new Sent(request.Method, request.RequestUri!,
                request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken),
                request.Content?.Headers.ContentType?.MediaType,
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase)));
            OnSend?.Invoke();
            if (Failure != null)
                throw Failure;
            return new HttpResponseMessage(Status) { Content = new StringContent(Answer, Encoding.UTF8, "application/json"), RequestMessage = request };
        }
    }

    /// <summary>The library's own constructor for tests: an organization service and an HTTP client given by the caller.</summary>
    private static ServiceClient Service(Recorder recorder, Version? version = null)
    {
        var constructor = typeof(ServiceClient).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(IOrganizationService), typeof(HttpClient), typeof(string), typeof(Version), typeof(ILogger)]);
        Assert.NotNull(constructor);
        var service = (ServiceClient)constructor.Invoke([Mock.Of<IOrganizationService>(), new HttpClient(recorder),
            "https://unit.test/api/data/v9.2/", version ?? new Version(9, 2, 0, 0), null]);
        recorder.Start(); // the constructor reads the organization
        return service;
    }
}
