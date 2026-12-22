# Changelog - PPDS.Dataverse

All notable changes to PPDS.Dataverse will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html), under the rules in [docs/VERSIONING.md](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/VERSIONING.md).

## [Unreleased]

## [1.5.0] - Unreleased

1.4.0 was tagged but never published to NuGet. 1.5.0 carries the 1.4.0 changes listed below plus the additions in this section. Upgrading from 1.3.2 gets both.

### Added

- `BulkOperationOptions.StopRequested`: a function that is asked before each batch is sent. Once it returns true, no further batch is sent, and the records left are counted in `NotAttemptedCount`. Calls that run side by side can use it to stop together (#2403).
- `BulkOperationError.RefusedBatch`: set when Dataverse refused the whole batch of the record with one error, so the record is not necessarily the wrong one. It has the number of records, whether it is certain that none of them was written, and whether the error contains an ID of this record (#1708).
- `CurrencyPlaces` (`PPDS.Dataverse.Metadata`): reads the organization's pricing precision and the precision of each currency, and says how many decimal places a currency column keeps for a record (#2330).
- **Breaking:** `IDataverseClient` has a new member, `SendWebApiAsync`, which a class that implements the interface must add. It sends one request to the Dataverse Web API and returns the response body. A refused request throws what the organization service throws for the same refusal: `FaultException<OrganizationServiceFault>` with the error code and message, or `HttpRequestException` when the answer holds no Dataverse error (#2272).
- `CreateRelationshipResult.CascadeSettings` (a list of the new `CascadeSettingValue`), the six cascade settings stored for a new one-to-many relationship, and `CascadeActionRules.DefaultFor`, the value used for one that is not given (#1942).
- `UpdateRelationshipResult` and `CascadeSettingChange` (`PPDS.Dataverse.Metadata.Authoring`): the result of a relationship update in the CLI/MCP metadata authoring service, with each cascade setting before and after and whether the caller gave it, the hierarchical flag before and after, `RemovesInheritedAccess`, and `HasChanges` and `WasSent` (nothing is sent when every value given is already current) (#1919).
- `CascadeActionRules` (`PPDS.Dataverse.Metadata.Authoring`): the six cascade actions of a one-to-many relationship and the values Microsoft documents as valid for each, with `ValidFor`, `IsValid`, `Describe`, the `InheritedAccessCleanupNotice` text, and `TryParse` and `InvalidValueMessage`: the one name-only parser for cascade text (an exact name valid for the action, any case, spaces trimmed; no number or list) (#1919).
- The AppContext switch `PPDS.BlockInteractiveSignIn`, for test hosts: when a host turns it on, a connection string that the Dataverse SDK reads as OAuth (`AuthType=OAuth` or `AuthType=5`) is refused before it reaches the SDK, which could otherwise show a sign-in prompt. The refusal is an `InvalidOperationException`; `ConnectionStringSource` passes it on as the inner exception of a `DataverseConnectionException`. It is off by default and changes nothing unless set. It is described under "Blocking Interactive Sign-In (Test Hosts)" in `src/PPDS.Dataverse/README.md` in the repository, and in the PPDS.Auth package README; the PPDS.Dataverse package ships the repository's main README, which does not describe it (#1757).
- `OptionSetNotFoundException` (`PPDS.Dataverse.Metadata`): the exception `IMetadataQueryService.GetOptionSetAsync` throws for a global choice that exists in no spelling (#1759).
- `DeleteGlobalChoiceRequest.ExpectedMetadataId` (default null), a request field for the CLI/MCP metadata authoring service. When it is set, that service refuses the delete unless its pre-delete check finds exactly that object under the requested name. This library does not act on it itself, and existing callers are unaffected (#1535).
- A `MetadataValidationException(string errorCode, string message, string? field, Exception? innerException)` constructor that keeps the inner exception (#1535).
- `MetadataErrorCodes.WriteNotConfirmed` (`WRITE_NOT_CONFIRMED`): a write request returned success but a follow-up confirmation, such as the stored option colour, failed or disagreed (#1604).
- `MetadataErrorCodes.PublishNotCompleted` (`PUBLISH_NOT_COMPLETED`): a write was committed (and its labels confirmed) but the publication requested with it was cancelled, so whether it was published is unknown (#1761).
- Keep the public int OptionDefinition.Value accessors and add a read-only HasExplicitValue presence getter. System.Text.Json preserves omission versus explicit zero across roundtrips; omit Value to request allocation. This is an additive public API change (#1530).

### Changed

- **Behaviour change:** `IMetadataQueryService.GetOptionSetAsync` throws `OptionSetNotFoundException` (inner exception: the original `FaultException<OrganizationServiceFault>`) when Dataverse reports the name not found and the published catalog holds it in no spelling. Before, it rethrew the `FaultException`. Code that caught `FaultException<OrganizationServiceFault>` to detect an unknown name must also catch `OptionSetNotFoundException`, or read `InnerException`. The `FaultException` is still thrown when the catalog lookup fails or several case variants exist (#1759).
- **Breaking:** the `IQueryExecutor.ExecuteFetchXmlAsync` overload that takes `QueryExecutionOptions` no longer has a default implementation. The default called the overload without options, so a custom implementation that did not override it silently dropped `BypassPlugins` and `BypassFlows`. A class that implements `IQueryExecutor` directly must now implement this overload, and should apply the options to the request it sends, or throw when it cannot. `QueryExecutor` already implements it; what it sends to Dataverse is unchanged (#1741, [maintainer decision](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1741#issuecomment-7020936117)).
- **Breaking:** `IQueryExecutor.ExecuteFetchXmlAllPagesAsync` no longer stops at 5,000 rows by default and reports the result as complete. `maxRecords` is now `int?` and defaults to null, which reads every page, so a call that relied on the default now sends one request per page (5,000 rows by default, or the query's own `count`) until the last page, and holds every row in memory. For very large tables, pass `maxRecords` to bound the result size. When an explicit `maxRecords` stops the read while rows remain, the result has `MoreRecords = true`. `PageNumber` is now the last page read on every result (it was always 1). The read can be continued with `ExecuteFetchXmlAsync(fetchXml, PageNumber + 1, PagingCookie)` only when `PagingCookie` is not null; when rows remain and it is null, the cap cut into a page, the server supplied no usable cookie, or the query has `top`, and the read must be run again with a larger cap or none. During paging, a page that reports more rows but returns none, or returns a non-empty cookie that an earlier page returned, throws `QueryExecutionException` (`Query.ExecutionFailed`), even when the page reaches the cap. `maxRecords` of zero or less throws `ArgumentOutOfRangeException`. For a query that names no columns (`all-attributes`), `Columns` now holds the columns of every page, not only those with a value on the first page. A `paging-cookie` already in a query that is read in pages is ignored. A query with `top` returns at most `top` rows and is no longer paged past `top`: up to 5,000 it is sent once, as written and unpaged; above 5,000 it is read in pages of 5,000 and trimmed to `top`, whatever `maxRecords` is (before, it was paged up to `maxRecords` with no regard to `top`: the default call returned 5,000 rows marked complete, and a larger `maxRecords` read past `top`). A `top` result has `MoreRecords = false` only when it holds `top` rows or the server reports no more, and never carries a paging cookie. A new overload takes `QueryExecutionOptions` and applies them to every page request; like the `ExecuteFetchXmlAsync` options overload it has no default implementation, so a class that implements `IQueryExecutor` directly must implement it. To keep the old limit, pass `maxRecords: 5000` and check `MoreRecords` (#1736).
- Refreshed MSAL and its cache extensions from 4.90.1 to 4.92.0 (#1513).
- The `DataverseConnectionPool(IOptions<DataverseOptions>, IThrottleTracker, ILogger<DataverseConnectionPool>)` constructor is no longer marked `[Obsolete]`: it is the supported constructor that `AddDataverseConnectionPool` uses, so calling it no longer raises warning CS0618. `AddDataverseConnectionPool` now registers the pool through a factory that calls this constructor, instead of leaving the choice between the two public constructors to the container; resolving the pool no longer fails as ambiguous when the service collection also registers a `ConnectionPoolOptions` (#1740).

### Removed

- **Breaking:** the parts of the SQL engine: everything in `PPDS.Dataverse.Query.Planning`, `PPDS.Dataverse.Query.Execution.Functions` and `PPDS.Dataverse.Sql.Transpilation`, and `PlanExecutor`, `VariableScope`, `CompiledExpression`, `DmlValueCoercer`, `TdsCompatibilityChecker`, `IMetadataQueryExecutor` and `MetadataQueryExecutor`. Dataverse runs SQL itself (#2301). Use `TdsQueryExecutor` for a SELECT, `QueryExecutor` for FetchXML and `BulkOperationExecutor` to write.
- **Breaking:** `ISourceTokenizer`, `SourceToken` and `SourceTokenType`, which coloured SQL in the retired terminal UI (#2301).
- **Breaking:** the `QueryErrorCode` values that only the engine used: `ParseError`, `AggregateLimitExceeded`, `PlanTimeout`, `TypeMismatch`, `MemoryLimitExceeded`, `DmlBlocked`, `DmlRowCapExceeded` and `SubqueryMultipleRows`. `TdsQueryExecutor` refuses text that starts with a statement that writes, before it asks for a token; Dataverse refuses the rest.

### Fixed

- **Breaking:** `ExecuteFetchXmlAllPagesAsync` refuses a `distinct` or grouped query without an `order` that has more than one page, with `Query.ExecutionFailed`. Dataverse sends no paging cookie for those, so rows could come twice or be missing while the total was right. Add an `order` to the FetchXML; the message names the column (#2413).
- Projects that reference this package no longer get NuGet warnings (NU1903) for two high-severity .NET denial-of-service advisories, [GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) and [GHSA-mr7c-36pq-2g89](https://github.com/advisories/GHSA-mr7c-36pq-2g89). It now requires Microsoft.Bcl.Cryptography and System.Text.Json 10.0.16 or later.
- **Breaking: with `BulkOperationOptions.ContinueOnError` (the default), one refused record no longer keeps the rest of its batch from being written.** `CreateMultipleAsync`, `UpdateMultipleAsync` and `UpsertMultipleAsync` on a standard table reported every record of the batch as failed, each with the refused record's error, and wrote none of them. The records of a refused batch are now sent again as single writes in one more request, so the others are written and each error belongs to its own record. Synchronous plug-ins run again for them. A batch without an answer, or on a table that may have kept a part of it, is not sent again. Set `ContinueOnError = false` to write nothing of a refused batch (#2356).
- `IMetadataQueryService.GetKeysAsync`, and `GetEntityAsync` with keys but without attributes, return the table's alternate keys. They returned an empty list for every table, because Dataverse sends the keys only together with the columns (#1770).
- `ConnectionStringRedactor` no longer hides `PublicKeyToken`, which is part of an assembly's full name and not a secret. Everything after it was cut off, such as the reason an assembly was refused. Other tokens stay hidden.
- **Breaking:** `TdsQueryExecutor` returns every column of a result (a repeated name gets a number, an unnamed column its position), reads decimals of any size without padding or overflow, sets `MoreRecords` when `maxRows` cut the result, and allows five minutes for a query. Failures are `QueryExecutionException` with `Query.TdsConnectionFailed` or `Query.ExecutionFailed` and the reason Dataverse gave, instead of a `SqlException` (#1799).
- A failed interactive connection no longer opens additional sign-in prompts. (#2265)
- **Breaking:** `BulkOperationResult.IsSuccess` is false when records did not run. Standard deletes with stop-on-error count the unexecuted tail in `NotAttemptedCount` instead of `SuccessCount` (#1944). A dispatched write without confirmation remains in `FailureCount` with `IsUnconfirmed` on its error. Check the target before retrying it. `WasCancelled` distinguishes caller cancellation from a request timeout.
- **Breaking: the text of a Dataverse error no longer decides whether it is a sign-in failure.** A record refused with a text that holds "expired", "token", "credential", "authentication" or "authorization", which a plug-in can write, was thrown as `DataverseAuthenticationException`, and the bulk writer failed its whole batch. It is now thrown as the `FaultException<OrganizationServiceFault>` that Dataverse sent, and with `ContinueOnError` only that record fails. `AuthenticationErrorDetector` decides by exception type, HTTP status and Dataverse's sign-in error codes. Of the three codes it listed, two mean a bad sign-in ticket, not a missing privilege, and the third means that a plug-in could not be loaded, not that the user is disabled (#2380).
- **Breaking:** `BulkOperationExecutor` retries a batch on another connection when Dataverse or HTTP reports a failed sign-in, and throws `DataverseConnectionException` when it keeps failing, as it was written to do. With a pooled connection it did not recognize the failure, listed the batch's records as failed and went on with the next batch. When the server's fault can have come after a part of the batch was written (an elastic or virtual table), nothing is sent again and the records are marked `IsUnconfirmed` (#2380).
- **Breaking: with `BulkOperationOptions.ContinueOnError` off, no further batch is sent after one that failed or got no answer.** Every batch was sent, whatever happened to the ones before it. Batches already sent finish. Records that were not sent are counted in `NotAttemptedCount`. This holds for create, update, upsert and delete, one batch at a time or in parallel (#2103).
- When the server fails a delete request as a whole, for example with a deadlock, its records are marked `IsUnconfirmed` and are not sent again. Some of them may have been deleted: they were sent again or listed as refused (#2106).
- Bulk create, update and upsert previously resent a batch if the connection dropped after sending. They now report those rows as `BulkOperationError.IsUnconfirmed`, and so do bulk deletes. A timeout after dispatch also leaves the write unconfirmed. Both `TotalCount` and `FailureCount` include those rows, and `IsSuccess` is false. JSON omits the marker when false. Check the target before resubmitting (#2058).
- `DataverseMetadataQueryService.GetOptionSetAsync` finds a global choice whose stored name differs from the requested name only by case. The exact name is always tried first. Only when Dataverse reports that option set as not found does the service list global choices and retry once under a single case-insensitive match. Other faults, no match and several matches rethrow the original error unchanged. Recognition checks the Dataverse fault code `0x80040217` first and falls back to the English server message. That fault code was observed live for a mis-cased and for an unknown global choice name on an English-base and on a French-base organisation, with the message text in English on both (#1535, #1604, #1699). `UpdateOptionValueRequest.Description` is documented as written in the organization's base language (#1699).
- `BulkOperationError.Index` from `BulkOperationExecutor` is the record's position in the whole input, as documented, when the operation runs in more than one batch, sequentially or in parallel. Before, it was the position within the record's own batch. Errors from a parallel run are returned in input order. On elastic tables the per-record error message no longer names an index (it named the position within the batch): it reads "Bulk operation failed for this record" or "Delete failed for this record". The requests sent are unchanged (#1946).
- A Dataverse fault about an assembly's public key token, or one that names an assembly with its `PublicKeyToken`, is no longer taken for a sign-in failure by `AuthenticationErrorDetector.IsAuthenticationFailure` (#2162).
- The `MetadataErrorCodes.SdkOperationFailed` documentation no longer implies that nothing was written (#1604).

## [1.4.0] - 2026-11-01 (tagged, not published)

Tagged as `Dataverse-v1.4.0` but not published to NuGet. These changes first ship in 1.5.0; the 1.4.0 tag is not reused.

### Changed

- Refreshed Microsoft.Extensions dependencies to 10.0.14 and System.IdentityModel.Tokens.Jwt to 8.23.0 (#1501, #1502).
- Updated SourceLink build tooling to 10.0.403 (#1498). Connection-pool library source and public APIs are unchanged; captured session/pool behavior in this release belongs to the CLI/MCP application layer.

## [1.3.2] - 2026-10-30

### Security

- Update `System.Security.Cryptography.Pkcs` from 10.0.9 to 10.0.13 for [CVE-2026-84008](https://github.com/advisories/GHSA-846f-f764-76mx) and [CVE-2026-70162](https://github.com/advisories/GHSA-2fmv-rv2c-59x7).
- Update `System.Security.Cryptography.Xml` from 8.0.4 to 8.0.5 for [CVE-2026-96960](https://github.com/advisories/GHSA-7hqp-7c5m-4vq6), [CVE-2026-96959](https://github.com/advisories/GHSA-c399-9853-6jmj), [CVE-2026-96958](https://github.com/advisories/GHSA-r955-8q5j-3h83), and [CVE-2026-96222](https://github.com/advisories/GHSA-vrv5-2jg9-4mmr).

### Changed

- Refresh the Dataverse SDK to 1.2.27, MSAL and its cache extensions to 4.90.1, and Microsoft.Extensions dependencies to 10.0.13. SourceLink build tooling is updated to 10.0.401; the library API is unchanged.

## [1.3.1] - 2026-09-12

### Security

- **Patched XML cryptography dependency** — `System.Security.Cryptography.Xml` is updated from 8.0.3 to 8.0.4, the first non-vulnerable 8.x servicing release for the July 2026 high-severity advisories ([#1402](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1402)).

## [1.3.0] - 2026-07-15

### Added

- **Enriched attribute metadata on `AttributeMetadataDto`** — added `DeprecatedVersion`, `IsAuditEnabled`, `IsCustomizable`, `IsRenameable`, `IsValidForAdvancedFind`, `ExternalName`, `ColumnNumber`, `CreatedOn`, and `ModifiedOn`, mapped from the SDK `AttributeMetadata`. Combined with the already-captured `AttributeOf`, this gives consumers the full attribute picture (including the deterministic auxiliary-attribute marker) rather than a curated subset ([#1369](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1369), [#1368](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1368)).

## [1.2.0] - 2026-06-17

### Added

- **Raw Web API passthrough + draft-app sitemap resolution** — new public `IDataverseClient.GetRawWebApiAsync(queryString, ct)` returns the raw Web API JSON for a relative query, and model-driven-app sitemap resolution now handles draft (unpublished) apps ([#1242](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1242)).
- **Metadata-authoring support for status reasons and local option sets** — `AddStatusReasonRequest`/`UpdateStatusReasonRequest`/`RemoveStatusReasonRequest`/`StatusReasonInfo` for entity status-reason management, and `AddOptionValueRequest`/`UpdateOptionValueRequest`/`DeleteOptionValueRequest` plus the shared `OptionValueDeriver` (publisher-prefix-based option value derivation) for column-scoped (local) Choice option sets ([#1167](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1167), [#1159](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1159), [#1160](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1160), [#1161](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1161)).
- **`DeleteOptionValueRequest` targets by value or label** — `Value` is now nullable and a `Label` selector was added (exactly one required); the service resolves the target against unpublished metadata and throws `OPTION_NOT_FOUND` when unresolved ([#1169](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1169)).
- **`UpdateOptionValueRequest` aligned with `UpdateColumnOptionRequest`** — `Value`/`Label` are now the (exactly-one) target selectors, `NewLabel` carries the updated label (current label preserved when omitted), and `Color` is now forwarded to the SDK ([#1170](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1170)).
- **`Publish` on `CreateTableRequest`/`UpdateTableRequest`/`UpdateColumnRequest`** — opt-in publish of the affected entity after the change, matching `CreateColumnRequest` ([#1171](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1171)).
- **`DryRun` on `AddOptionValueRequest`/`UpdateOptionValueRequest`/`DeleteOptionValueRequest`** — validation-only early exit for global option-value mutations; update/delete still resolve (and therefore validate) the target option before exiting ([#1172](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1172)).
- **Entity icon assignment on `UpdateTableRequest`** — `IconSmallName`/`IconMediumName`/`IconVectorName` carry web-resource logical names that are applied through the SDK `UpdateEntityRequest` on `EntityMetadata` via the new `IDataverseClient.UpdateEntity`, because the Web API `EntityDefinitions` PATCH silently rejects icon updates ([#1244](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1244)).

### Fixed

- **Actionable environment-lock errors on publish** — `PooledClientExtensions` re-throws in-progress import/publish faults as an `InvalidOperationException` with remediation guidance instead of surfacing the opaque platform fault ([#1245](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1245)).
- **M:N relationship create** — populate `IntersectEntitySchemaName` on the create request (defaulting to the relationship schema name) so many-to-many relationship creation no longer fails with `Required field 'IntersectEntitySchemaName' is missing` ([#1018](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1018)).

## [1.1.0] - 2026-04-26

Coordinated `v1.1` release rollover ([#991](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/991)). No functional changes to `PPDS.Dataverse` since `1.0.0` — the package version was advanced for release-train parity.

## [1.0.0] - 2026-04-18

First stable release. Consolidates features developed across the `1.0.0-beta.1` through `1.0.0-beta.7` series. Targets `net8.0`, `net9.0`, `net10.0`.

### Added

- **Connection pool (`IDataverseConnectionPool`)** — Multi-connection pool supporting multiple Application Users for load distribution. DOP-based parallelism using server's `RecommendedDegreesOfParallelism` (`x-ms-dop-hint`). Connection strategies: `RoundRobin`, `LeastConnections`, `ThrottleAware`. Affinity cookie disabled by default for throughput. DI integration via `AddDataverseConnectionPool()`.
- **`IConnectionSource` abstraction** — `ServiceClientSource` for pre-authenticated clients and `CredentialProviderSource` for PPDS.Auth integration; supports custom authentication methods.
- **Bulk operation wrappers** — `CreateMultiple`, `UpdateMultiple`, `UpsertMultiple`, `DeleteMultiple` with `IProgress<ProgressSnapshot>` progress reporting.
- **Throttle tracking and retry** — Automatic routing away from throttled connections, TVP race-condition retry (SQL 3732/2812), SQL deadlock retry (SQL 1205). `IThrottleTracker.TotalBackoffTime` accumulates across events; `PoolStatistics` exposes `TotalBackoffTime`, `RetriesAttempted`, `RetriesSucceeded` ([#273](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/273)).
- **Pool lifecycle** — `EnsureInitializedAsync()` triggers eager authentication during startup (idempotent) ([#292](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/292)); `InitializationResults` exposes per-source status with failure classification (auth, network, service, connection not ready) ([#287](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/287)). Background health checks validate connections.
- **Query execution (`IQueryExecutor`)** — FetchXML execution via `RetrieveMultiple`, proper `System.Xml.Linq` parsing (no regex extraction), paging cookies, total record count via `returntotalrecordcount` preference header, typed `QueryResult` with column metadata.
- **Query Engine v2 integration** — Execution plan layer with Volcano iterator model for streaming results; parallel partitioned aggregates (accurate `COUNT(*)` beyond Dataverse 50K limit via date-range partitioning); adaptive retry with binary splitting; prefetch scan node for page-ahead buffering; child-record paging boundary detection; adaptive thread management during 429 backoff; auto-paging for `RemoteScanNode` cross-environment results; DML safety guard.
- **Query hints in execution pipeline** — `ppds:` hint set (`USE_TDS`, `MAX_ROWS`, `MAXDOP`, `NOLOCK`, `HASH_GROUP`, `BYPASS_PLUGINS`, `BYPASS_FLOWS`) integrated into routing and execution.
- **TDS endpoint routing** — Automatic routing of compatible queries to the SQL endpoint with types and routing logic.
- **Metadata query service (`IMetadataQueryService`)** — `GetEntitiesAsync`, `GetEntityAsync`, `GetAttributesAsync`, `GetRelationshipsAsync`, `GetKeysAsync`, `GetGlobalOptionSetsAsync`, `GetOptionSetAsync`. Comprehensive DTOs (`AttributeMetadataDto`, `EntityMetadataDto`, `RelationshipMetadataDto`, `ManyToManyRelationshipDto`, `EntityKeyDto`, `OptionSetSummary`, `OptionSetMetadataDto`, `OptionValueDto`) with full coverage for extension Metadata Browser ([#51](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/51)).
- **Metadata authoring service (`IMetadataAuthoringService`)** — Schema CRUD for tables, columns, relationships, choices, and alternate keys with validation and dry-run support ([#764](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/764), [#766](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/766)).
- **`IWebResourceService`** — Web resource querying, content access, and publishing operations ([#618](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/618)).
- **`IFlowService`, `IConnectionReferenceService`, `IDeploymentSettingsService`** — Cloud-flow operations, connection-reference analysis (orphan detection), and PAC-compatible deployment settings (`Generate`, `Sync`, `Validate`) ([#142](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/142)–[#145](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/145)).
- **`IPluginTraceService`** — Trace log operations with 15+ filter options: `ListAsync`, `GetAsync`, `GetRelatedAsync`, `GetTimelineAsync`, `GetSettingsAsync`/`SetSettingsAsync`, `DeleteAsync`/`DeleteByFilterAsync`/`DeleteByAgeAsync`, `CountAsync`. `TimelineHierarchyBuilder` for execution-tree visualization ([#152](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/152)–[#158](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/158)).
- **SQL parser and FetchXML transpiler (legacy)** — Built-in SQL-to-FetchXML transpilation; superseded by the standalone PPDS.Query engine; entry points retained for backwards compatibility ([#52](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/52)).
- **`ListResult<T>`** — Structured return type for all service `List*` methods: `Items`, `TotalCount`, `WasTruncated`, `FiltersApplied` per Constitution I4 (no silent truncation) ([#651](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/651)).
- **`CallerId` impersonation** — Bulk-operation pipeline accepts `DataverseClientOptions` end-to-end so callers can execute as mapped owners.
- **`ComponentNameResolver`** — Resolves solution component types via `IMetadataQueryService` with per-environment caching; names for Roles, Forms, SiteMaps, ConnectionRoles, and entity-typed components.
- **Early-bound entity classes** — `PluginTracelog`, `ServiceEndpoint`, `CustomAPI`, `CustomAPIRequestParameter`, `CustomAPIResponseProperty`, `EntityDataProvider`, `WebResource`, `Workflow`, `ConnectionReference`, and supporting types. Generated classes replace magic-string attribute access ([#56](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/56), [#149](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/149), [#440](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/440)).
- **Field-level error context** — `BulkOperationError` includes `FieldName` (extracted from error messages) and sanitized `FieldValueDescription` for `EntityReference` lookups.
- **Full `appsettings.json` configuration** for all pool options.
- **`DmlValueCoercer`** — SQL DML values are now coerced to Dataverse SDK types (`EntityReference`, `OptionSetValue`, `Money`, etc.) using cached attribute metadata, fixing `CreateMultiple`/`UpdateMultiple` failures on lookup, choice, money, and boolean columns.
- **DML failure count propagation** — DML results now surface both `affected_rows` and `failed_rows`, enabling callers to detect partial failures and return non-zero exit codes.
- **Default `AcquireTimeout` of 120 s** — Connection acquisition from the pool waits up to 120 s, accommodating queuing on the DOP semaphore during large imports.
- **Pool-managed concurrency** — Batch parallelism is capped at pool capacity via pool-queue blocking at `GetClientAsync()`, preventing oversubscription during throttling.

[Unreleased]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Dataverse-v1.4.0...HEAD
[1.4.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Dataverse-v1.3.2...Dataverse-v1.4.0
[1.3.2]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Dataverse-v1.3.1...Dataverse-v1.3.2
[1.3.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Dataverse-v1.3.0...Dataverse-v1.3.1
[1.3.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Dataverse-v1.2.0...Dataverse-v1.3.0
[1.2.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Dataverse-v1.1.0...Dataverse-v1.2.0
[1.1.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Dataverse-v1.0.0...Dataverse-v1.1.0
[1.0.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/Dataverse-v1.0.0
