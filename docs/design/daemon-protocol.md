# The protocol between the extension and the daemon

PPDS for VS Code does its work through `ppds serve`, a background process called the daemon. They talk
JSON-RPC. This page has the rules for changing that protocol. The two ends are
[`RpcMethodHandler`](../../src/PPDS.Cli/Commands/Serve/Handlers) in C# and
[`daemonClient.ts`](../../src/PPDS.Extension/src/daemonClient.ts) in TypeScript.

Nothing compiles both sides together, so a change on one side can break the other without any error.
Tests and a version number make up for that.

## What the tests check

| Test | Fails when |
|---|---|
| `ProtocolContractTests`, method list | A method is added or removed without updating the list in the test. The point is that a reviewer sees it. |
| `ProtocolContractTests`, response shapes | A response loses a property the extension needs. New properties are fine. |
| `DaemonContractFileTests` | [`daemonContract.json`](../../src/PPDS.Extension/src/__tests__/daemonContract.json) differs from the daemon's parameters. |
| `daemonContract.test.ts` | The extension sends a parameter the daemon doesn't have, or can leave out a required one. |
| `RpcMethodHandlerHelloTests` | The version numbers of the two sides differ, or the wrong versions are accepted. |

The parameter tests exist because the daemon refuses a request with a parameter it doesn't know. They
compare names, not types, and not the fields inside nested objects.

## Protocol version and handshake

Each side has one whole number: `RpcMethodHandler.DaemonProtocolVersion` in
[`RpcMethodHandler.Hello.cs`](../../src/PPDS.Cli/Commands/Serve/Handlers/RpcMethodHandler.Hello.cs) and
`DAEMON_PROTOCOL_VERSION` in
[`daemonProtocol.ts`](../../src/PPDS.Extension/src/daemonProtocol.ts).

**Raise both by one, in the same change, when a side that doesn't know about the change would do the
wrong thing.** For example:

- a method is removed or renamed;
- a parameter is added whose absence matters, such as a safety setting that an older daemon would
  ignore;
- a field changes its meaning;
- a response field that the extension needs is removed.

**Don't raise it for an addition the other side can safely ignore**, such as a new method or an extra
response field. If the extension needs to know whether a feature is there, add a name to
`DaemonCapabilities`. Never reuse a name.

The first request to a new daemon is `daemon/hello` with the extension's version. Every other request
waits for the answer. The versions must be equal. If they differ, or one is missing, the whole
connection is refused and the message says which side to update. A daemon that doesn't know
`daemon/hello` is too old and is refused too.

An exact match is strict on purpose. The extension comes with its own daemon, so a mismatch means that
something is wrong. The daemon can write to Dataverse, and running with a safety setting that one side
ignores is worse than not running.

## Which daemon is started

The extension uses its bundled daemon, or a development build. It uses a `ppds` from PATH only when
`ppds.daemon.allowPathFallback` is on. That is a user setting, so a workspace cannot turn it on: opening
a folder must not decide which program runs. The log names the file that was started.

## When something fails

- **One start, one outcome, one message.** An early exit, a refusal and a timeout (30 seconds) all end
  the start. The first one counts, and the user sees one notification.
- **A refusal is remembered.** The same daemon is not started again until its files or the setting
  change, or the user runs **PPDS: Restart Daemon**. Otherwise every click would repeat the error.
- **A request waits up to 15 seconds** for a start in progress. If the user restarts the daemon
  meanwhile, it goes to the new one.
- **A lost request is never sent again.** When a daemon dies, the extension delivers the complete
  replies it had already written and rejects the rest with error `-32097`. A rejected request may still
  have changed something in Dataverse, so repeating it could do the change twice.
  The panels say so (`describeWriteError`).
- **An old daemon cannot affect a new one.** Late replies, errors and heartbeats from a replaced daemon
  are ignored.

The tests for these rules are `daemonHandshake.test.ts` and `daemonTransportClose.test.ts`.

## A confirmation is not a security boundary

An environment is protected when it is saved as Production. With no saved type or protection, the
environment itself is asked for its type (`RetrieveCurrentOrganization`), and it is protected unless it
reports a sandbox, developer or trial environment. No answer means protected. The answer also lists the
environment's addresses, and a type or protection saved under any of them wins over the reported type. The type that discovery
recorded in `environments.json` does not count, because an administrator can turn a sandbox into
production later, and neither do words in the address.

Every daemon request that writes to a protected environment is refused with
`Environment.ConfirmationRequired` unless its `confirmEnvironment` is the environment's address. That
happens before the daemon connects, except to ask for a missing type. Nothing is remembered: each request
confirms for itself. The refusal's `protectedEnvironment` has the address and the type that decided, saved
or reported, so that the extension can ask. It asks once for each environment and profile in a window; deleting and
publishing ask every time, and so do the writes of the Plugins panel (`confirmedWrite.ts`). Every
question shows that type, not the type in the panel, which may come from discovery or the address.

On the command line, every command that writes checks this
([#1704](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1704)). A change that
lowers an environment's protection always needs a confirmation that names the environment, and so does
removing a saved type that protects it. This
stops a script or an agent from lowering protection blindly: that refusal never prints a ready-made
command, and piped or empty input does not count. It does not stop a local
process that sends the confirmation on purpose, over the daemon's stdio or on the command line. Such
a process already runs as the user and could edit `environments.json` itself. A confirmation is a
deliberate act that shows in a script or log. It is not authentication.

## Adding or changing a method

1. Change the method in the daemon and the call in `daemonClient.ts`.
2. Update the method list in `ProtocolContractTests` and the entry in `daemonContract.json`.
3. Decide whether the version goes up, using the rule above.
4. If the method writes, send the environment the user chose and the safety settings with the request.
   Don't rely on what the daemon has selected at that moment. In the daemon, run it in
   `WithWriteTargetAsync`, and add it to `DaemonWriteConfirmationTests`, which fails for a method it
   does not know. In the extension, use `sendWrite` or `askToWrite`.
