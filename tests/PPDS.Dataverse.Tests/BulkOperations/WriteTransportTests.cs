using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Identity.Client;
using System.ServiceModel;
using System.ServiceModel.Security;
using System.Text;
using PPDS.Internal;
using Xunit;

namespace PPDS.Dataverse.Tests.BulkOperations;

[Trait("Category", "Unit")]
public class WriteTransportTests
{
    [ServiceContract]
    public interface IWrite
    {
        [OperationContract]
        Task WriteAsync(string value);
    }

    // Ends a run that hangs. No test waits for it: a busy machine can take more than a minute to connect.
    private static readonly TimeSpan HangLimit = TimeSpan.FromMinutes(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteRequestWithoutResponse_IsUnconfirmed(bool reset)
    {
        using var sent = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var receive = ReadAndDropAsync(listener, reset, sent.Token);
        var error = await SendAsync((IPEndPoint)listener.LocalEndpoint);
        // A dropped send ends only after the peer has read the whole request, and then this stops nothing. If the send
        // ended for another reason, the peer is still waiting: stop it and fail with what the client saw.
        await sent.CancelAsync();
        try
        {
            await receive;
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"The request was not received completely. The client reported: {error}");
        }
        Assert.IsAssignableFrom<CommunicationException>(error);
        Assert.IsType<HttpRequestException>(error.InnerException);
        Assert.True(WriteTransport.IsUnconfirmed(error), error.ToString());
    }

    [Fact]
    public async Task RefusedConnection_IsNotUnconfirmed()
    {
        // Reserve the port without listening so no other process can accept the request.
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.ExclusiveAddressUse = true;
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var error = await SendAsync((IPEndPoint)socket.LocalEndPoint!);
        Assert.IsAssignableFrom<CommunicationException>(error);
        Assert.False(WriteTransport.IsUnconfirmed(error), error.ToString());
    }

    [Fact]
    public void NeverSentAndAnsweredFailures_AreNotUnconfirmed()
    {
        Exception[] evidence =
        [
            new MsalServiceException("request_timeout", "Failed", new HttpRequestException("Failed")), // no token, so nothing was sent
            new EndpointNotFoundException("Failed"), new AuthenticationException(), new MessageSecurityException("Failed"),
            new ServerTooBusyException("Failed"), new FaultException("Rejected"),
            new HttpRequestException(HttpRequestError.SecureConnectionError), new HttpRequestException(HttpRequestError.ProxyTunnelError),
            // The connection could not be opened, for whatever reason.
            new HttpRequestException(HttpRequestError.ConnectionError, "Failed", new SocketException((int)SocketError.TimedOut)),
            new HttpRequestException(HttpRequestError.ConnectionError, "Failed", new SocketException((int)SocketError.HostUnreachable)),
            new SocketException((int)SocketError.HostNotFound)
        ];
        foreach (var cause in evidence)
            Assert.False(WriteTransport.IsUnconfirmed(new CommunicationException("Failed", cause)));
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden,
                     HttpStatusCode.ServiceUnavailable, HttpStatusCode.TooManyRequests })
            Assert.False(WriteTransport.IsUnconfirmed(new HttpRequestException("Server responded", null, status)));
        Assert.False(WriteTransport.IsUnconfirmed(new ArgumentException()));
    }

    private static async Task<Exception> SendAsync(IPEndPoint endpoint)
    {
        var binding = new BasicHttpBinding { UseDefaultWebProxy = false, SendTimeout = HangLimit };
        using var factory = new ChannelFactory<IWrite>(binding, new EndpointAddress($"http://{endpoint}/write"));
        var channel = factory.CreateChannel();
        try
        {
            return await Assert.ThrowsAnyAsync<Exception>(() => channel.WriteAsync("test-row"));
        }
        finally
        {
            ((IClientChannel)channel).Abort();
            factory.Abort();
        }
    }

    private static async Task ReadAndDropAsync(TcpListener listener, bool reset, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        var stream = peer.GetStream();
        // This SOAP envelope is entirely ASCII, so character and byte counts match.
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var length = 0;
        while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(header.Split(':')[1]);
            if (header.Equals("Expect: 100-continue", StringComparison.OrdinalIgnoreCase))
                await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), token);
        }
        Assert.InRange(length, 1, 65536);
        var body = new char[length];
        Assert.Equal(length, await reader.ReadBlockAsync(body.AsMemory(), token));
        Assert.Contains("test-row", new string(body));
        if (reset)
        {
            // Abort the socket before NetworkStream disposal can initiate a graceful shutdown.
            peer.Client.LingerState = new LingerOption(true, 0);
            peer.Client.Close(0);
        }
        else
        {
            peer.Client.Shutdown(SocketShutdown.Send);
        }
    }
}
