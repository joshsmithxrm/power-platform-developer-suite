using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;

namespace PPDS.Cli.Services.Metadata.Authoring;

/// <summary>
/// What a caller is told when a metadata write, or the publish after it, is interrupted (#2047, #2048). Dataverse goes on
/// with a request it has received, whatever happens to the caller: a table whose creation was cancelled was still created
/// (asserted live 2026-12-22). So a write that was sent and not answered has an unknown outcome and is never reported as
/// a plain cancellation, and a publish that failed never hides that the change before it was saved.
/// </summary>
public partial class DataverseMetadataAuthoringService
{
    /// <summary>
    /// How long a cancelled operation still waits for Dataverse's answer. The SDK does not stop a request that was sent, so
    /// without a limit the caller waits until the request is done. System.CommandLine ends the process, without a message,
    /// 2 seconds after Ctrl+C, so the outcome must be reported well within that.
    /// </summary>
    internal TimeSpan AnswerAfterCancellation { get; init; } = TimeSpan.FromMilliseconds(750);

    /// <summary>How one write is described when its outcome is not known, or when it is refused.</summary>
    /// <param name="Doing">What was sent, such as "Creating table 'new_x'".</param>
    /// <param name="Done">The word for a write that was applied, such as "created".</param>
    /// <param name="Check">What to do before trying again, as a full sentence.</param>
    /// <param name="Refused">
    /// The message for a failure that Dataverse answered. When null, that failure keeps its own type and code.
    /// </param>
    /// <param name="PublishRequested">Whether a publish was to follow, so that the message says it was not attempted.</param>
    private sealed record MetadataWrite(string Doing, string Done, string Check, string? Refused = null, bool PublishRequested = false);

    /// <summary>
    /// Sends one metadata write on its own lease. Until it is sent, a cancellation or a failure to connect keeps its own
    /// meaning, because nothing was changed. After that, a failure without an answer from Dataverse says that the outcome is
    /// unknown and what to check. It is never retried. The cached metadata is cleared whenever the write may have been applied.
    /// </summary>
    private async Task<OrganizationResponse> SendWriteAsync(
        OrganizationRequest request, MetadataWrite write, Action invalidateCache, CancellationToken ct)
    {
        OrganizationResponse response;
        var sent = false;
        try
        {
            await using var lease = await GetSendingLeaseAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            sent = true;
            response = await lease.SendAsync(client => client.ExecuteAsync(request, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (sent && HasNoAnswer(ex))
        {
            invalidateCache(); // It may have been applied.
            var message = $"{write.Doing} {InterruptionAfterSend(ex, ct)}. Dataverse may still finish it, so whether it was {write.Done} is unknown." +
                $"{(write.PublishRequested ? " Publication (--publish) was not attempted." : "")} {write.Check}";
            throw write.Refused is null
                ? NormalizeColumnLabelSdkFailure(ex, message)
                : new PpdsException(MetadataErrorCodes.SdkOperationFailed, message, ex);
        }
        catch (Exception ex) when (sent && write.Refused is not null && ex is not PpdsException and not MetadataValidationException)
        {
            throw new PpdsException(MetadataErrorCodes.SdkOperationFailed, AppendDataverseFaultCode(write.Refused, ex), ex);
        }

        invalidateCache();
        return response;
    }

    /// <summary>
    /// True when a request that was sent failed without an answer from Dataverse, so that it may have been carried out:
    /// a timeout, a cancellation or a broken connection. A Dataverse fault is an answer, and so are the pool's own errors
    /// for a refused sign-in and for throttling.
    /// </summary>
    private static bool HasNoAnswer(Exception ex)
    {
        if (ex is PpdsException or MetadataValidationException or DataverseAuthenticationException or ServiceProtectionException
            || FindTypedFault(ex) is not null)
            return false;

        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause is HttpRequestException { StatusCode: { } status })
                return !IsRefusal(status);
            if (cause is TimeoutException or OperationCanceledException or HttpRequestException or IOException
                or System.Net.Sockets.SocketException or System.Net.WebException
                || cause is CommunicationException and not FaultException)
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when the HTTP status says that the request was refused. A 5xx does not, and neither does 408: a proxy can
    /// give up waiting while Dataverse goes on with the request.
    /// </summary>
    private static bool IsRefusal(System.Net.HttpStatusCode status)
        => (int)status < 500 && status != System.Net.HttpStatusCode.RequestTimeout;

    private static string InterruptionAfterSend(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return "was cancelled after the request was sent";
        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause is TimeoutException)
                return "timed out after the request was sent";
            if (cause is OperationCanceledException)
                return $"{(cause is TaskCanceledException ? "timed out or was cancelled" : "was cancelled")} after the request was sent";
        }

        return "failed without an answer from Dataverse after the request was sent";
    }

    /// <summary>
    /// Publishes after a committed write. The write is saved whatever happens here, so every failure says what was written.
    /// A cancellation is <see cref="MetadataErrorCodes.PublishNotCompleted"/>; any other failure keeps its own code, exit
    /// classification and re-authentication signal, and Dataverse's reason. When the publish was sent and not answered,
    /// whether it is published is unknown.
    /// </summary>
    /// <param name="entityLogicalName">The table to publish.</param>
    /// <param name="written">What was written, as a full sentence.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sdkFailureCode">The code for a failure that is not about the connection or the sign-in, or null for the failure's own.</param>
    private async Task PublishAfterWriteAsync(string entityLogicalName, string written, CancellationToken ct, string? sdkFailureCode = null)
    {
        var publication = new PostWriteRequest(ct);
        try
        {
            await PublishEntityInternalAsync(entityLogicalName, ct, publication).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw PublishNotCompleted(entityLogicalName, written, ex, ct, publication.Sent);
        }
        catch (Exception ex)
        {
            var fault = ex is PpdsException ? null : DataverseRefusal.Find(ex);
            var (mapped, exit) = ExceptionMapper.MapWithExitCode(ex);
            var code = fault is not null && exit == ExitCodes.Failure ? DataverseRefusal.Code(fault) : mapped.Code;
            if (sdkFailureCode is not null && exit is not (ExitCodes.AuthError or ExitCodes.ConnectionError) && ex is not PpdsException)
                code = sdkFailureCode;

            var reason = ex is PpdsException or MetadataValidationException ? "publishing failed: " + ex.Message.TrimEnd('.')
                : fault is not null ? "publishing failed: " + DataverseRefusal.Reason(fault).TrimEnd('.')
                : "publishing failed";
            var outcome = publication.Sent && HasNoAnswer(ex)
                ? $"The change is saved, but publication (--publish) {InterruptionAfterSend(ex, ct)}, so whether it is published is unknown."
                : $"The change is saved but not published: {reason}.";
            var message = $"{written} {outcome} Run 'ppds metadata publish {entityLogicalName}' to publish it.";

            if (ex is MetadataValidationException validation)
                throw new MetadataValidationException(validation.ErrorCode, message, validation.Field, ex);
            if (exit == ExitCodes.AuthError)
                throw new PpdsAuthException(code, message, ex) { RequiresReauthentication = ReauthenticationContext(ex).Count > 0 };
            throw new PpdsException(code, message, ex);
        }
    }

    private async Task<SendingLease> GetSendingLeaseAsync(CancellationToken ct)
        => new(await GetMetadataClientAsync(ct).ConfigureAwait(false), AnswerAfterCancellation);

    /// <summary>
    /// A lease for requests whose outcome the caller must learn even when the operation is cancelled. A cancelled caller
    /// waits at most <see cref="AnswerAfterCancellation"/> for the answer. A request that is still running then keeps the
    /// client, which goes back to the pool when the request ends, so no other operation uses it meanwhile.
    /// </summary>
    private sealed class SendingLease(IPooledClient client, TimeSpan answerAfterCancellation) : IAsyncDisposable
    {
        private Task? _abandoned;

        public async Task<T> SendAsync<T>(Func<IPooledClient, Task<T>> send, CancellationToken ct)
        {
            var call = send(client);
            if (!call.IsCompleted)
            {
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using (ct.Register(() => cancelled.TrySetResult()).ConfigureAwait(false))
                    await Task.WhenAny(call, cancelled.Task).ConfigureAwait(false);
                if (!call.IsCompleted)
                    await Task.WhenAny(call, Task.Delay(answerAfterCancellation, CancellationToken.None)).ConfigureAwait(false);
                if (!call.IsCompleted)
                {
                    _abandoned = call;
                    throw new OperationCanceledException(ct);
                }
            }

            return await call.ConfigureAwait(false);
        }

        public ValueTask DisposeAsync()
        {
            if (_abandoned is null)
                return client.DisposeAsync();
            _ = ReturnWhenDoneAsync(_abandoned);
            return ValueTask.CompletedTask;
        }

        private async Task ReturnWhenDoneAsync(Task call)
        {
            try
            {
                await call.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The caller was already told that the outcome is unknown.
            }

            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The pool was closed while the request ran.
            }
        }
    }
}
