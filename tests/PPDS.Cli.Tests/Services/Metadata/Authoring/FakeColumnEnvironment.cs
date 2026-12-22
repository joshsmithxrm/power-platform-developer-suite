using System.Text.Json.Nodes;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>
/// A recording fake of the pooled client for one column: answers the column read of the organization service and of the
/// Web API, and records every request in order. <c>afterUpdate</c> is the column as read back after a write.
/// </summary>
internal sealed class FakeColumnEnvironment
{
    internal const string WebGet = "WebApi GET";
    internal const string WebPut = "WebApi PUT";

    /// <summary>One Web API request as sent.</summary>
    internal sealed record WebRequest(HttpMethod Method, string Path, string? Body, IReadOnlyDictionary<string, string> Headers)
    {
        internal JsonObject Json => JsonNode.Parse(Body!)!.AsObject();
    }

    /// <summary>Requests to the organization service; a Web API request is recorded here by name too, for the order.</summary>
    internal List<OrganizationRequest> Requests { get; } = [];
    internal List<WebRequest> WebRequests { get; } = [];
    internal DataverseMetadataAuthoringService Service { get; }

    /// <summary>The body the Web API answers a GET with. By default a definition with the stored column's level.</summary>
    internal string Definition { get; set; }

    /// <summary>Thrown instead of answering the named Web API request.</summary>
    internal Dictionary<string, Exception> WebFaults { get; } = [];

    internal FakeColumnEnvironment(AttributeMetadata stored, AttributeMetadata? afterUpdate = null)
    {
        Definition = new JsonObject
        {
            ["LogicalName"] = stored.LogicalName,
            ["SchemaName"] = stored.SchemaName,
            ["RequiredLevel"] = new JsonObject
            {
                ["Value"] = stored.RequiredLevel?.Value.ToString(), ["CanBeChanged"] = true,
                ["ManagedPropertyLogicalName"] = "canmodifyrequirementlevelsettings"
            }
        }.ToJsonString();

        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns<OrganizationRequest, CancellationToken>((request, _) =>
            {
                Requests.Add(request);
                if (request is RetrieveAttributeRequest)
                {
                    var response = new RetrieveAttributeResponse();
                    response.Results["AttributeMetadata"] =
                        Requests.Any(r => r is UpdateAttributeRequest || r.RequestName == WebPut) ? afterUpdate : stored;
                    return Task.FromResult<OrganizationResponse>(response);
                }
                return Task.FromResult(new OrganizationResponse());
            });
        client.Setup(c => c.SendWebApiAsync(It.IsAny<HttpMethod>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .Returns<HttpMethod, string, string?, IReadOnlyDictionary<string, string>?, CancellationToken>((method, path, body, headers, _) =>
            {
                var name = method == HttpMethod.Get ? WebGet : WebPut;
                Requests.Add(new OrganizationRequest(name));
                WebRequests.Add(new WebRequest(method, path, body, headers ?? new Dictionary<string, string>()));
                return WebFaults.TryGetValue(name, out var fault)
                    ? Task.FromException<string>(fault)
                    : Task.FromResult(name == WebGet ? Definition : "");
            });
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns<Microsoft.Xrm.Sdk.Query.QueryBase, CancellationToken>((_, _) =>
            {
                Requests.Add(new OrganizationRequest("RetrieveMultiple"));
                return Task.FromResult(new EntityCollection());
            });
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
        var guard = new Mock<IShakedownGuard>(MockBehavior.Strict);
        guard.Setup(g => g.EnsureCanMutate(It.IsAny<string>()));
        Service = new DataverseMetadataAuthoringService(pool.Object, new SchemaValidator(), guard.Object,
            baseLanguage: new FixedOrganizationBaseLanguage(1033));
    }

    internal AttributeMetadata SingleUpdate()
        => Assert.Single(Requests.OfType<UpdateAttributeRequest>()).Attribute;

    internal WebRequest SinglePut() => Assert.Single(WebRequests, r => r.Method == HttpMethod.Put);
}
