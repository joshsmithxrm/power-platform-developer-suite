using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Dataverse.Tests.Pooling;

/// <summary>
/// #1672: a request that changes data and gets no answer may have been carried out. The pooled client says so on the
/// exception, because the services above it give the failure a name of their own.
/// </summary>
[Trait("Category", "Unit")]
public class PooledClientWriteTests
{
    private const string Key = "PPDS.WriteNotAnswered";

    public static TheoryData<string, Func<IPooledClient, Task>, bool> Requests() => new()
    {
        { "create", c => c.CreateAsync(new Entity("account")), true },
        { "create, token", c => c.CreateAsync(new Entity("account"), CancellationToken.None), true },
        { "create, not async", c => Task.Run(() => c.Create(new Entity("account"))), true },
        { "create and return", c => c.CreateAndReturnAsync(new Entity("account"), CancellationToken.None), true },
        { "update", c => c.UpdateAsync(new Entity("account"), CancellationToken.None), true },
        { "delete", c => c.DeleteAsync("account", Guid.NewGuid(), CancellationToken.None), true },
        { "associate", c => c.AssociateAsync("account", Guid.NewGuid(), new Relationship("x"), [], CancellationToken.None), true },
        { "disassociate", c => c.DisassociateAsync("account", Guid.NewGuid(), new Relationship("x"), [], CancellationToken.None), true },
        { "publish", c => c.ExecuteAsync(new PublishAllXmlRequest(), CancellationToken.None), true },
        { "set state, not async", c => Task.Run(() => c.Execute(new SetStateRequest())), true },
        { "a message without a class", c => c.ExecuteAsync(new OrganizationRequest("new_DoIt")), true },
        { "copy products", c => c.ExecuteAsync(new GetQuoteProductsFromOpportunityRequest()), true },
        { "web api", c => c.SendWebApiAsync(HttpMethod.Put, "x", "{}", null, CancellationToken.None), true },
        { "retrieve", c => c.RetrieveAsync("account", Guid.NewGuid(), new ColumnSet(), CancellationToken.None), false },
        { "query", c => c.RetrieveMultipleAsync(new QueryExpression("account"), CancellationToken.None), false },
        { "retrieve message", c => c.ExecuteAsync(new RetrieveEntityRequest(), CancellationToken.None), false },
        { "who am I", c => c.ExecuteAsync(new WhoAmIRequest()), false },
        { "export", c => c.ExecuteAsync(new ExportSolutionRequest(), CancellationToken.None), false },
        { "web api read", c => c.SendWebApiAsync(HttpMethod.Get, "x", null, null, CancellationToken.None), false },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task OnlyAWriteWithoutAnAnswer_IsMarked(string request, Func<IPooledClient, Task> send, bool isWrite)
    {
        var failure = new TimeoutException("no answer");

        Assert.Same(failure, await Assert.ThrowsAsync<TimeoutException>(() => send(Failing(failure))));

        Assert.True(isWrite == (failure.Data[Key] is true), request);
    }

    public static TheoryData<Exception, bool> Failures() => new()
    {
        { new HttpRequestException("broken off", new System.IO.IOException("closed")), true },
        { new HttpRequestException("gateway timeout", null, HttpStatusCode.GatewayTimeout), true },
        { new CommunicationException("closed"), true },
        { new TaskCanceledException("no answer", new TimeoutException()), true },
        { new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = 1 }, "refused"), false },
        { new HttpRequestException("bad request", null, HttpStatusCode.BadRequest), false },
        { new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"), false },
        { new HttpRequestException(HttpRequestError.ConnectionError, "timed out", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut)), false },
        { new HttpRequestException(HttpRequestError.ProxyTunnelError, "refused by the proxy"), false },
        { new EndpointNotFoundException("not reached"), false },
        { new InvalidOperationException("a defect"), false },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AnAnswer_OrARequestThatWasNotSent_IsNotMarked(Exception failure, bool marked)
    {
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => Failing(failure).UpdateAsync(new Entity("account"), CancellationToken.None));

        Assert.Equal(marked, thrown.Data[Key] is true);
    }

    [Fact]
    public async Task ACancellationBeforeTheRequest_IsNotMarked()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var failure = new OperationCanceledException(cancelled.Token);

        await Assert.ThrowsAsync<OperationCanceledException>(() => Failing(failure).UpdateAsync(new Entity("account"), cancelled.Token));

        Assert.Null(failure.Data[Key]);
    }

    private static PooledClient Failing(Exception failure)
    {
        var inner = new Mock<IDataverseClient> { DefaultValueProvider = new Throwing(failure) };
        inner.SetupGet(client => client.CallerId).Returns(Guid.Empty);
        return new PooledClient(inner.Object, "primary", _ => { });
    }

    /// <summary>Every call that returns something fails, whichever overload it is.</summary>
    private sealed class Throwing(Exception failure) : DefaultValueProvider
    {
        protected override object GetDefaultValue(Type type, Mock mock)
        {
            if (type == typeof(Guid) || type == typeof(OrganizationResponse) || typeof(Task).IsAssignableFrom(type))
                throw failure;
            return type.IsValueType ? Activator.CreateInstance(type)! : null!;
        }
    }
}
