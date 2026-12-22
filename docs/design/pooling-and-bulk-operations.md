# Connection pooling and bulk operations

Why `PPDS.Dataverse` talks to Dataverse the way it does. The code is in
[`Pooling`](../../src/PPDS.Dataverse/Pooling), [`Resilience`](../../src/PPDS.Dataverse/Resilience)
and [`BulkOperations`](../../src/PPDS.Dataverse/BulkOperations). Measurements are in
[Bulk operations benchmarks](../BULK_OPERATIONS_BENCHMARKS.md).

## The limits that shape the design

Dataverse limits requests per user, not per application, and allows 52 at the same time. It also
tells each client how many parallel requests it recommends (`RecommendedDegreesOfParallelism`).
Going above that number costs more than it gains, because throttled requests wait for the time in
`Retry-After`.

So the way to go faster is to add Application Users, not to add threads. The pool takes several
connection sources, one per user, and its parallelism is the sum of what the server recommends for
each, capped at 52 per user.

## Pooling

**Clone one signed-in client per source.** Each source has one seed `ServiceClient`. Pool members
are made with `Clone()`, which reuses the seed's sign-in. The clones share the seed's token, so when
the token fails the pool drops the seed and every idle clone made from it (`InvalidateSeed`).
Replacing only the failing clone would hand out the same broken sign-in again.

**Wait for the throttle first, then take a slot.** `GetClientAsync` waits until some connection is
not throttled before it takes a place in the pool's semaphore. In the other order, waiting requests
would hold every slot and healthy connections would sit unused. The throttle state is checked again
once the slot is held, because it can change in between.

**Don't clone while throttled.** `Clone()` makes a request of its own. On a throttled connection it
would fail the operation instead of delaying it.

**Turn off the SDK's own retry.** Pool members get `MaxRetryCount = 0`. Otherwise `ServiceClient`
waits silently on a throttle, and the pool never learns that it should use another connection.

**Turn off the affinity cookie.** With the cookie, which is the SDK's default, all requests go to one
server node. `DisableAffinityCookie` is true by default.

**Prefer connections that are not throttled.** `ThrottleAwareStrategy` is the default. It goes round
the connections that are not throttled, and when all are, picks the one that is free first.

**Reset a client when it returns.** Impersonation and retry settings belong to the client object, not
to a request. The pool restores them when a client comes back, so one caller's impersonation cannot
reach the next. This only works when callers dispose the client and never keep one in a field. Get a
client per operation, with `await using`.

## Bulk operations

**Use `CreateMultiple`, `UpdateMultiple` and `UpsertMultiple`, not `ExecuteMultiple`.** Microsoft
documents them as several times faster.

**Deletes on standard tables are the exception.** `DeleteMultiple` works only on elastic tables, so
standard tables use `ExecuteMultiple` with single deletes. The caller says which kind of table it is
with `BulkOperationOptions.ElasticTable`.

**A refused batch is sent again record by record.** On a standard table one bulk request is one
transaction, so one bad record makes Dataverse refuse the whole create, update or upsert batch and
write none of it. With `ContinueOnError`, which is the default, the executor sends the same records
once more as single writes in one `ExecuteMultiple`. The good records are written, and each error
belongs to its own record. Synchronous plug-ins run a second time for those records.

**Send again only when nothing was written.** That is certain when Dataverse answered with a fault
and the table is a standard one. An elastic or virtual table can keep a part of a batch, and a
request without an answer may have been applied, so neither is sent again. Elastic tables report
each record themselves.

**Without `ContinueOnError`, the first failure stops the run.** No further batch is sent after one
that failed or got no answer. Batches already sent finish. Records that were never sent are counted
in `NotAttemptedCount`, not as failures. What the refused batch itself wrote depends on the request.
A create, update or upsert on a standard table wrote nothing. A delete batch on a standard table
stops at its first refused record, and the deletes before it are done. An elastic table can keep a
part of any batch. So read the result before running a delete again.

**Batches hold 100 records by default.** This was the best size in our benchmarks and is Microsoft's
advice for elastic tables. The range is 1 to 1,000, checked before anything is sent, because
Dataverse answers a larger batch with an error that does not say why.

**All bulk operations on a pool share one limit.** An import writes several tables at once. If each
used the full parallelism, they would queue far more batches than there are connections. When a call
sends its batches in parallel, each batch takes a slot from the pool's `BatchParallelismCoordinator`.
A call with one batch, or with parallelism 1, needs none.

## What is retried

| Failure | What happens |
|---|---|
| Throttled | Retried until it succeeds or the caller cancels. The server refused the request, so nothing was written. For a request of single writes that is an assumption: Dataverse's documentation does not say it. `MaxRetryAfterTolerance` can limit the wait for a connection. |
| Pool exhausted | Retried until it succeeds or the caller cancels, waiting up to 32 seconds between tries. |
| Sign-in or connection failure before the request was sent, or refused by the server | Retried on a new connection, up to `MaxConnectionRetries`, then thrown as `DataverseConnectionException`. On an elastic or virtual table a server fault is not retried, because a part of the batch may be written: its records are reported as unconfirmed. |
| Deadlock, or a new table whose bulk support is not ready | Retried a few times with a growing delay. |
| Connection lost after the request was sent | **Never retried.** Reported as unconfirmed. |
| The server fails a request of single writes as a whole | **Never retried.** Reported as unconfirmed. |

The last two rows matter most. When the connection drops after sending, the write may have happened.
Sending it again could create the records twice, so the result marks each record `IsUnconfirmed`
and leaves the decision to the caller. The rule is in
[`WriteTransport`](../../src/Shared/WriteTransport.cs). It is checked before the sign-in and
connection retries, and that order must stay. A token that cannot be renewed is the exception: the
request was never sent, so `WriteTransport` rules it out first, even when it holds a network error.

A request of single writes is a delete on a standard table, or the record-by-record resend above.
Each write in it is its own transaction. When the server fails the whole request, for example with
a deadlock, the writes before the failure may be done, so none of them is sent again.

**A sign-in failure is decided by type, status and code, not by text a plug-in can write.**
[`AuthenticationErrorDetector`](../../src/PPDS.Dataverse/Resilience/AuthenticationErrorDetector.cs)
looks at the exception type, the HTTP status and Dataverse's sign-in error codes. A token that cannot
be renewed is one too, whichever library reports it, and it stops the run. The exception carries what
was written until then (`PartialResult`). When the sign-in service could not be reached or is busy, the
connection failed, not the sign-in. The libraries put that reason at different depths, so the detector
looks through the inner exceptions, and the first answer of the service decides. A plug-in can put
any text in an error, such as "The contract has expired". Read as a failed sign-in, that text
failed every record of the batch.

When a request fails, a message is read in two places only, where the type or code already says
where it came from. The
detector reads the HTTP client's own message when its exception carries no status. The executor
tells a deadlock from a new table that is not ready by the text of Dataverse's SQL error
(`0x80044150`).

## When you change this code

- Don't write a fixed number for parallelism. Ask the pool (`GetTotalRecommendedParallelism`).
- Don't create a `ServiceClient` per request.
- Don't add a retry for a write without deciding what happens if the first try did succeed.
- Don't decide what a failure is from text that a plug-in can write. Read a message only when the
  type or code already says where it came from.
- With `UpsertMultiple`, put an alternate key in `KeyAttributes` only. Setting it in `Attributes` too
  makes Dataverse reject the record.
