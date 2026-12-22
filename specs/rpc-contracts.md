# RPC Contracts

**Status:** Draft
**Last Updated:** 2026-12-03
**Code:** [tests/PPDS.Cli.DaemonTests/ProtocolContractTests.cs](../tests/PPDS.Cli.DaemonTests/ProtocolContractTests.cs), [src/PPDS.Cli/Commands/Serve/Handlers/](../src/PPDS.Cli/Commands/Serve/Handlers/)
**Surfaces:** Extension

---

## Overview

Contract tests validate the RPC protocol between the VS Code Extension and the CLI daemon, preventing protocol drift. The daemon exposes 97 RPC methods via `[JsonRpcMethod]` attributes on `RpcMethodHandler`; the Extension calls these through `daemonClient.ts`. Without contract tests, changes to either side can silently break the integration.

### Goals

- **Method inventory**: A single test that reflects all `[JsonRpcMethod]` methods and asserts against a checked-in list, catching additions and removals
- **Response shape validation**: Targeted tests for high-value methods verifying response JSON properties and types match Extension expectations
- **Error contract validation**: Structured error responses (`RpcErrorData`) have consistent shapes across method categories

### Non-Goals

- Full coverage of all 97 methods in one pass (incremental coverage is the strategy)
- Semantic correctness of responses (that's integration testing, not contract testing)
- Bilateral TypeScript-side validation (the TypeScript client is checked indirectly via the inventory test catching daemon-side drift)
- Performance benchmarking of RPC methods

---

## Architecture

```
┌─────────────────────────┐     ┌─────────────────────────┐
│ Extension (TypeScript)  │     │ Daemon (C#)             │
│ daemonClient.ts         │────▶│ RpcMethodHandler.cs     │
│ - 63+ method calls      │     │ - 97 [JsonRpcMethod]s   │
└─────────────────────────┘     └─────────────────────────┘
         │                               │
         │                               │
         ▼                               ▼
┌─────────────────────────┐     ┌─────────────────────────┐
│ Method Inventory        │     │ Reflection Enumeration  │
│ (checked-in list)       │◀────│ (test-time discovery)   │
└─────────────────────────┘     └─────────────────────────┘
         │
         ▼
┌─────────────────────────┐
│ Shape Tests             │
│ (invoke method, assert  │
│  response properties)   │
└─────────────────────────┘
```

### Components

| Component | Responsibility |
|-----------|----------------|
| Method inventory test | Reflects all `[JsonRpcMethod]` attributes, asserts against checked-in list |
| Shape tests | Invoke RPC methods via `DaemonTestFixture`, assert response JSON structure |
| Error contract tests | Verify error responses have `code`, `message`, and expected fields |
| `DaemonTestFixture` | Spawns daemon process, provides `JsonRpc` connection for tests |

### Dependencies

- Depends on: [authentication.md](./authentication.md) for auth/profile methods
- Depends on: [data-explorer.md](./data-explorer.md) for query methods including `query/validate`

---

## Specification

### Method Inventory Test

A single test discovers all RPC methods via reflection on `RpcMethodHandler` and asserts against a checked-in snapshot:

```csharp
[Fact]
public void AllRpcMethods_MatchCheckedInInventory()
{
    var methods = typeof(RpcMethodHandler)
        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .SelectMany(m => m.GetCustomAttributes<JsonRpcMethodAttribute>())
        .Select(a => a.Name)
        .OrderBy(n => n)
        .ToList();

    Assert.Equal(ExpectedMethods, methods);
}
```

When a method is added or removed, this test fails. The developer must explicitly update the inventory, making protocol changes visible in code review.

The checked-in inventory is a static `string[]` in the test class, not an external file. This keeps the contract co-located with the tests.

### Parameter Contract Tests

The daemon refuses a request that names a parameter it does not have, so a name on one side only breaks the request (#2284). `src/PPDS.Extension/src/__tests__/daemonContract.json` lists the required and optional parameters of every method, and two tests use it:

- `DaemonContractFileTests` fails when the file differs from the daemon's methods.
- `daemonContract.test.ts` reads every request in `daemonClient.ts`, and the callers that pass free-form fields. It fails when the extension sends a name the daemon does not accept, or can leave out a required one.

It does not compare types, the fields of nested objects or the fields that come from the Plugins panel forms. The test names those form requests.

### Response Shape Tests

Each shape test invokes a method through `DaemonTestFixture` and asserts the response JSON has the expected properties. Tests use methods that work without a Dataverse connection (return empty results, use default state, or produce expected errors).

**Priority tiers for initial coverage:**

| Tier | Category | Methods | Rationale |
|------|----------|---------|-----------|
| 1 | Auth/Session | `auth/list`, `auth/who`, `auth/select` | Session lifecycle; every Extension panel depends on these |
| 1 | Environment | `env/list`, `env/who`, `env/select` | Environment context; required for all operations |
| 1 | Query | `query/sql`, `query/validate`, `query/complete` | Data Explorer critical path; ties into #650 |
| 2 | Solutions | `solutions/list`, `solutions/components` | Most-used Extension panel |
| 2 | Plugins | `plugins/list`, `plugins/get` | Plugin Registration panel |
| 2 | Plugin Traces | `pluginTraces/list`, `pluginTraces/get` | Plugin Traces panel |
| 3 | Metadata | `metadata/entities`, `metadata/entity` | Metadata Browser panel |
| 3 | Profiles | `profiles/create`, `profiles/delete` | Profile management |

Tier 1 is in-scope for this work. Tiers 2-3 are follow-up.

### Shape Assertion Pattern

Tests assert properties exist and have expected types, not specific values:

```csharp
[Fact]
public async Task QueryValidateResponse_HasExpectedShape()
{
    var result = await _fixture.Rpc.InvokeWithCancellationAsync<JObject>(
        "query/validate",
        new object[] { new { sql = "SELECT name FROM account", language = "sql" } },
        CancellationToken.None);

    Assert.NotNull(result);
    Assert.NotNull(result["diagnostics"]);
    Assert.Equal(JTokenType.Array, result["diagnostics"]!.Type);
}
```

For methods that return errors without a connection, test the error shape via `ErrorData` (StreamJsonRpc populates this from `LocalRpcException.ErrorData` as a `JsonElement`):

```csharp
[Fact]
public async Task QuerySql_WithoutConnection_ReturnsStructuredError()
{
    var ex = await Assert.ThrowsAsync<RemoteInvocationException>(
        () => _fixture.Rpc.InvokeWithCancellationAsync<JObject>(
            "query/sql",
            new object[] { new { sql = "SELECT name FROM account" } },
            CancellationToken.None));

    var errorData = ex.ErrorData.Should().BeOfType<JsonElement>().Subject;
    errorData.TryGetProperty("code", out _).Should().BeTrue();
    errorData.TryGetProperty("message", out _).Should().BeTrue();
}
```

### Error Contract Tests

Verify consistent error response shapes across categories:

| Error Category | Expected Fields | Test Methods |
|----------------|----------------|--------------|
| Validation error | `code`, `message`, `validationErrors[].field`, `validationErrors[].message` | Methods with required params called without them |
| Auth error | `code`, `message`, `requiresReauthentication` | Methods requiring active session |
| Parse error | `code`, `message`, `diagnostics[]` | `query/sql` with invalid SQL |

### Naming a Profile

A name or an index does not stay with one profile: another process can delete the profile and give either to another account (#2156). `auth/list` therefore returns `profileIdentity` for each profile, a value that contains no secret and does not change with the name or index.

Every parameter that names a profile accepts:

| Form | Meaning |
|------|---------|
| `dev`, `2`, `[2]` | The profile that has this name or index now |
| `[2] dev` | Profile 2, only if its name is `dev` |
| `dev#<profileIdentity>`, `[2]#<profileIdentity>` | The profile that was shown, whatever its name and index are now. The text before `#` is used in messages only |

If the profile of the last form is gone or signs in as another account, the daemon refuses with `Profile.ChangedElsewhere` before it changes or connects to anything. All methods resolve the profile in `RpcMethodHandler.ResolveProfile` or `RpcProfileIdentity.Resolve`. The extension sends the last form for every profile a user chose or a panel was opened for (`profileSelector.ts`), and shows only the text before `#`. `profiles/create` returns the new profile's `profileIdentity`, so the environment picked next is saved in that profile. A panel that does not know its profile and environment sends no request for them (`WebviewPanelBase.handleWithoutTarget`), because a request without a profile acts on the active one.

### Protocol Version and Handshake

The daemon and the extension each carry one integer, the RPC protocol version: `RpcMethodHandler.DaemonProtocolVersion` (`RpcMethodHandler.Hello.cs`) and `DAEMON_PROTOCOL_VERSION` (`src/PPDS.Extension/src/daemonProtocol.ts`). They are equal in every release and are raised together; `RpcMethodHandlerHelloTests.ProtocolVersion_EqualsTheExtensionConstant` reads the TypeScript constant and fails when they differ.

**Rule.** Raise the protocol version by one in the same change whenever a method, parameter or response changes in a way that would make the other side behave differently from what it expects if it did not know about the change: a method removed or renamed, a parameter whose absence changes behaviour (for example a safety field such as `dmlSafety` that an older daemon would ignore), a changed meaning of an existing field, or a response field the client relies on being removed. A purely additive change that the other side can ignore safely (a new method, a new optional response field) does not need a new protocol version; add a name to the daemon's `capabilities` list instead when a client needs to detect it.

**Handshake.** The first request the extension sends to a daemon it started is `daemon/hello` with `{ "protocolVersion": <its version> }`. No other request is sent to that daemon until the answer has been checked: a call made meanwhile (including a second start-up, as at activation) waits for the same start-up and then goes through, or fails with the refusal.

| Case | Daemon | Extension |
|------|--------|-----------|
| Equal versions | Returns `{ protocolVersion, capabilities[], daemonVersion }` | Connects; logs `daemonVersion` and the protocol |
| Client version lower or higher | Refuses with `Operation.ProtocolMismatch`; the message says which side to update | Refuses the whole connection with that message |
| Client sends no version | Refuses with `Operation.ProtocolMismatch` | (does not happen) |
| Daemon reports a lower or higher version | (does not happen) | Refuses the whole connection: "update the daemon" (lower) or "update the extension" (higher) |
| Daemon reports no version, or has no `daemon/hello` (JSON-RPC `-32601`: every daemon released before this method was added, that is CLI 1.4.x and earlier and the 1.5.0 pre-releases built before it) | — | Refuses the whole connection: "update the daemon" |

A refused connection (or a start-up refused because no usable binary was found) stops the daemon process, sets the daemon state to `error`, and shows the message in one notification; activation does not add a second "failed to start" notification for it. The refusal is remembered: while the binary and the `ppds.dll` beside it (path, size and modification time of each) and the setting are unchanged, later calls fail at once with the same message and the daemon is not started again, until **PPDS: Restart Daemon** or a window reload. A command that needed the daemon still reports its own failure. **PPDS: Restart Daemon** run while a start-up is still waiting for `daemon/hello` drops that start-up (its connection and process are stopped at once, before the new daemon is started) and ends with a fresh daemon that has passed the handshake, or with its refusal. Superseded waiters adopt the replacement's outcome, whether that is an accepted daemon, a refusal or another failure. A request waits at most 15 seconds for the start-up it joined, but a restart within that time lifts this limit, and the request then waits for the replacement, which ends by its own 30-second start-up timeout at the latest. When the replacement is accepted, the request is sent once, to it only. A request that already timed out stays failed, and a request made after the restart has the usual 15 seconds. Nothing the dropped daemon reports later (an answer, an error or its exit) changes the state, shows a notification or starts another daemon. The remembered refusal identifies a `ppds` found through a relative PATH entry by its absolute path, resolved against the working directory the daemon is started from, and the `ppds.dll` beside it counts as part of the binary even when it is missing. Only the selected binary counts. A change to a candidate that comes after it, or to a `ppds.dll` in a place without a `ppds` executable, does not end the refusal, while a candidate that becomes available before it does. A development build is identified by its source files, not by the copy that is started. When it could not be copied and the start-up went on without it, it is not copied again until those files change. Which binary is started, and the path it is started by, do not change. Other methods do not check the protocol version; `daemon/hello` is the only gate, so a client that skips it gets no protection.

**Start-up failures.** A start-up has one outcome. A process error, an early exit, a failed or refused handshake and the start-up timeout all feed it, and the first one wins. Activation and **PPDS: Restart Daemon** show a failed start-up in one notification between them, and the first to report it wins. The daemon client shows a refusal itself, as described above, and neither of them repeats it. Any other failure is only passed to the callers, so the restart command shows the failure of the start-up it began, also when activation was waiting for the one it replaced, and activation shows the failure of its own. Other commands still report their own failures. A start-up whose replacement succeeds shows nothing, and neither does one that ends because the extension closes, which stops its process, connection and timeout at once.

**Errors after acceptance.** When the process of an accepted daemon reports an error, the client logs it and shows it in a notification, once for each process. Whatever a replaced or closed daemon reports later is ignored, including its answers to heartbeats, which do not count for or against the current daemon.

**Requests of a daemon that died.** When an accepted daemon exits, no new request goes to it, but its requests keep waiting until its standard output closes, because replies it already wrote can still arrive. The client then delivers every complete reply in that output, in order, and rejects each request left without one, once, with the JSON-RPC error `-32097`. A reply cut short by the crash counts as no reply, and a rejected request may still have taken effect in the daemon. No request is sent again, and no daemon is started until the next request. A daemon that closes its output without exiting is treated the same way from the moment the output ends, and its process is stopped when the next start-up begins, also when that start-up then finds no binary to start. No request or heartbeat goes to it from then on, so a request made because of one of its last replies starts the next daemon and goes there. The end of an old daemon's output does not touch a newer connection. During a start-up the exit or the start-up timeout remains the outcome, as described above, also when the output ended before an accepting `daemon/hello` answer in it was read. If another process keeps the output of an exited daemon open, its requests wait until that output closes or the extension closes, which rejects them.

`daemonVersion` in `daemon/hello` and `_heartbeat` is the informational version (`AssemblyInformationalVersionAttribute`, for example `1.5.0-beta.1+<commit>`), not the assembly version, which the build fixes at `{major}.0.0.0` (`1.0.0.0` for the CLI 1.x line).

**Which binary.** The extension starts, in order, the bundled binary, a development build, and only when `ppds.daemon.allowPathFallback` is on, the first `ppds` on PATH. The setting has application scope: only user settings can turn it on, not a workspace's. The log names the source and full path of the binary started, also for a `ppds` found through a relative PATH entry, which is still started by its relative path; when the fallback finds no `ppds` in any PATH directory, the log says so and the bare name `ppds` is left to the operating system. The handshake applies to all three.

**Copies of a development build.** Each start-up of a development build copies it to a new temp directory and starts the daemon from there. The directory is removed after its process has exited, because Windows locks it until then. One that cannot be removed is tried again at the next start-up and when the extension closes, which also tries the directory of the process it has just stopped. A failed removal never changes which binary is started and is not a reason to refuse one. Only directories the extension created itself are removed.

### Constraints

- Tests run without a Dataverse connection — they validate protocol shape, not business logic
- Tests use `DaemonTestFixture` (existing shared fixture, one daemon per test run)
- Response assertions check property existence and type, not values
- The method inventory is a `string[]` in source, not an external file

---

## Acceptance Criteria

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| RC-01 | Method inventory test discovers all `[JsonRpcMethod]` methods via reflection and asserts against checked-in list; adding or removing a method without updating the list causes a test failure | `ProtocolContractTests.AllRpcMethods_MatchCheckedInInventory` | ❌ |
| RC-02 | `auth/list` response shape test validates `profiles` array is present | `ProtocolContractTests.AuthListResponse_HasExpectedShape` | ✅ |
| RC-03 | `auth/who` error response includes structured `code` and `message` fields | `ProtocolContractTests.ErrorResponse_ContainsStructuredErrorCode` | ✅ |
| RC-04 | `env/list` response shape test validates `environments` array | `ProtocolContractTests.EnvListResponse_HasExpectedShape` | ❌ |
| RC-05 | `env/who` response/error has expected structure | `ProtocolContractTests.EnvWhoResponse_HasExpectedShape` | ❌ |
| RC-06 | `query/validate` response includes `diagnostics` array | `ProtocolContractTests.QueryValidateResponse_HasExpectedShape` | ❌ |
| RC-07 | `query/complete` response includes `items` array | `ProtocolContractTests.QueryCompleteResponse_HasExpectedShape` | ❌ |
| RC-08 | `query/sql` error response (no connection) has `code` and `message` | `ProtocolContractTests.QuerySqlError_HasExpectedShape` | ❌ |
| RC-09 | Validation errors return `validationErrors[]` array with `field` and `message` | `ProtocolContractTests.ValidationError_HasExpectedFormat` | ✅ |
| RC-10 | All Tier 1 methods (auth, env, query) have shape tests | Test class method count | ❌ |
| RC-11 | `daemon/hello` accepts an equal client protocol version and refuses a lower, higher or missing one with `Operation.ProtocolMismatch`, in process and over the wire format | `RpcMethodHandlerHelloTests` | ✅ |
| RC-12 | `daemonVersion` (hello and heartbeat) is the informational version, not the `{major}.0.0.0` assembly version | `RpcMethodHandlerHelloTests.DaemonVersion_IsTheInformationalVersion_NotTheAssemblyVersion`, `Heartbeat_ReportsTheSameInformationalVersion` | ✅ |
| RC-13 | The extension connects to a daemon on its protocol version and refuses a lower, higher or missing one (including a daemon without `daemon/hello`) | `daemonHandshake.test.ts` | ✅ |
| RC-14 | The extension starts a `ppds` from PATH only when `ppds.daemon.allowPathFallback` is on, and logs the source and full path of the binary started, also for a relative PATH entry | `daemonHandshake.test.ts` ("DaemonClient binary resolution") | ✅ |
| RC-15 | No request but `daemon/hello` reaches a daemon before it is accepted (first start, concurrent start, restart, reconnect after a crash); a refusal is shown in one notification and remembered until the selected binary (also one from a relative PATH entry, and the `ppds.dll` beside it) or setting changes, a candidate before it becomes available or the daemon is restarted by command. Changes to binaries that are not selected start nothing. Superseded waiters adopt the replacement's outcome, also when it comes after their own 15-second limit. Any other start-up failure is shown once by activation or by the restart command, and a process error after acceptance is shown once by the client. Closing the extension during a start-up shows nothing, and late heartbeat answers of a replaced daemon do not count for the current one | `daemonHandshake.test.ts` ("requests during the handshake", "restart during a pending start-up", "hands the callers of a replaced start-up to the replacement", "refusal of a ppds from a relative PATH entry", "refusal is remembered", "ties a refusal to the selected binary only"), `smokeTest.test.ts` ("activation start-up failure notifications") | ✅ |
| RC-16 | The daemon's and the extension's protocol constants are equal | `RpcMethodHandlerHelloTests.ProtocolVersion_EqualsTheExtensionConstant` | ✅ |
| RC-17 | When the output of an accepted daemon ends, every complete reply in it is delivered and each request without one is rejected once. From the moment the output ends, also without an exit, no request or heartbeat goes to that daemon, and a request made because of one of its last replies goes to the next one. No request is sent again, no daemon is started without a request, and a newer connection is not affected. The next daemon of a development build starts from a new copy, also while the old process still locks its own, and a copy is removed only after its process has exited or when the extension closes | `daemonTransportClose.test.ts` | ✅ |
| RC-18 | A refused request answers with its reason: a `PpdsException` keeps its code and message, and a refusal by Dataverse gets `External.DataverseRefused`, or `External.MissingPrivilege` with the privilege named, and Dataverse's text without ids, stack trace or known secrets. Any other exception stays `Operation.Internal` with only the correlation ID | `DaemonRefusalReasonTests`, `RpcMethodHandlerSafeExecuteTests` | ✅ |

### Edge Cases

| Scenario | Expected Behavior |
|----------|-------------------|
| Method added to daemon but not to inventory | Inventory test fails with clear diff showing the new method |
| Method removed from daemon | Inventory test fails with clear diff showing the missing method |
| Response gains a new property | Shape test still passes (additive changes are non-breaking) |
| Response loses an expected property | Shape test fails (breaking change detected) |
| Method called with no params when params required | Returns validation error with expected shape |
| Method called with wrong param types | Returns error with `code` and `message` |

---

## Design Decisions

### Why inventory test + targeted shape tests over full auto-generation?

**Context:** 97 RPC methods with 5% test coverage. Need a strategy to prevent protocol drift.

**Decision:** One reflection-based inventory test plus targeted shape tests for high-value methods, prioritized by Extension usage.

**Alternatives considered:**
- **Full auto-generated test harness**: Reflect all methods, auto-generate test stubs from parameter/return types. Too magical — generated tests are brittle, hard to debug when they fail, and don't verify meaningful response shapes.
- **Bilateral validation (parse TypeScript + reflect C#)**: Parse `daemonClient.ts` to find method calls, cross-reference with C# reflection. The TypeScript parsing is fragile and adds complexity without proportional value.
- **Contract manifest file (OpenAPI/JSON Schema)**: Generate a schema from C# types, validate both sides against it. Over-engineered for an internal protocol — the inventory test achieves the same goal for method names, and shape tests are more readable than schema comparisons.

**Consequences:**
- Positive: High leverage (one test catches all 97 method additions/removals), incremental growth path for shape tests, tests are readable and debuggable
- Negative: The inventory and shape tests don't detect Extension-side drift. The parameter contract tests cover parameter names (#2284)

### Why checked-in string array over external file?

**Context:** The method inventory needs to be stored somewhere for comparison.

**Decision:** Static `string[]` in the test class.

**Rationale:** Co-locates the contract with the tests. External files (JSON, YAML) add indirection and tooling. A diff in the test file is immediately visible in code review. The list is ~100 entries — fits comfortably in a source file.

Parameter names are the exception: they are in a JSON file, because a C# test and a TypeScript test both read them. The file is in the extension's folder, so a change to a daemon parameter also runs the extension's tests.

---

## Related Specs

- [data-explorer.md](./data-explorer.md) — `query/validate` endpoint adds a new contract to test
- [authentication.md](./authentication.md) — Auth RPC methods covered in Tier 1

---

## Changelog

| Date | Change |
|------|--------|
| 2026-04-25 | Initial spec (#672) |
| 2026-12-03 | Protocol version rule, `daemon/hello` handshake and PATH fallback setting (#1729) |
| 2026-12-12 | Superseded start-ups adopt the replacement's outcome without the 15-second limit of the dropped one, one notification for each failed start-up, late events of a replaced or closed daemon ignored, refusal identity and logged path for relative PATH entries, refusal tied to the selected binary only, requests of a daemon that died get their buffered replies or are rejected, a daemon is out of use as soon as its output ends, the copy of a development build is removed only after its process has exited or when the extension closes (#2099) |
