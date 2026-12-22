# Safe Shakedown Enforcement

A shakedown is an optional, read-only exercise of PPDS against an authorized
Dataverse test environment. It can expose wrong-target, parity and interaction
defects. Ordinary offline contributors need no credentials, assistant or
live target. Required maintainer proof remains governed by
[the test gates](../specs/test-gates.md#live-proof).

## Phase 0

Complete steps 1–4 **before any network probe**, including identity,
discovery and startup of clients that may connect. If a check fails, stop
the connected exercise and record the gap. Never weaken a refusal to proceed.

1. **Confirm scope and permission.** Agree on the revision, tested surfaces,
   read-only operations, credentials and exact non-production target with
   the authorized owner. Inspect untrusted changes before exposing any
   credentials. Use a dedicated test identity restricted to the approved
   reads and synthetic data in an isolated test profile. Obtain prior
   approval for persistent effects, including settings and sign-in changes.
2. **Check the target offline.** PPDS keeps no list of allowed
   environments, so nothing refuses a wrong target for you. Compare the
   actual local profile, environment host and organization with the
   approved target. Check any overrides and each panel, process and
   session separately. A profile name or matching friendly name alone is
   insufficient.
3. **Arm read-only mode before starting clients.** Use an exclusive, trusted
   workspace with no running clients, other writers or pre-existing sentinel.
   Set `PPDS_SHAKEDOWN=1` in the parent environment inherited by the actual
   clients and daemons. A new shell's export cannot change an already
   running parent. The variable name is fixed.
   Set it before the agent or client starts, and do not rely on the
   sentinel below alone: PPDS finds that file only from the project root.
   Never set the variable inside a command, because `PPDS_SHAKEDOWN=0`
   there switches PPDS's own check off for that command.
   Use a build that contains [#2303](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/2303).
   No 1.x release of the CLI or the extension contains it. Those builds run
   many write commands during a shakedown, for example `data`, `api request`,
   `forms`, `model-driven-app` and `publish --type entity`. Check which `ppds`
   the shell starts and its version. A sign-in that can only read is the one protection that depends
   on none of this. Verify
   each process inherits the intended state and resolves the correct root.
   Restart owned processes with the correct configuration if necessary.
4. **Check enforcement without a write.** Inspect the sign-in's effective
   permissions and confirm that each process that will run PPDS sees
   `PPDS_SHAKEDOWN=1`. PPDS has no harmless command that shows a refusal,
   so this step checks the variable, the build and the sign-in, not the
   refusal itself. Never attempt a real mutation as a probe. Stop if
   any expected protection or target is uncertain.
5. **Now confirm identity.** Only after steps 1–4, `ppds env who` sends
   WhoAmI to Dataverse. Verify the signed-in identity, environment and
   organization privately before further checks. A successful call alone
   does not establish that the target is the approved one. Stop on any
   mismatch. Repeat the
   preflight before each target change, including session-local switches.

### Sentinel and process lifetime

PPDS accepts either `PPDS_SHAKEDOWN=1` or a fresh
`.claude/state/shakedown-active.json`. The operator owns this file. PPDS
looks for it under an existing directory named by `CLAUDE_PROJECT_DIR`, or
else its current directory. It does not search parent directories, and
child processes can start elsewhere.

In a private, exclusive root, verify the state path is local and free of
links or redirects. Refuse an existing file, including malformed or stale
state. Create the file exclusively with a fresh ISO-8601 UTC `started_at`
and a unique local `session_id` for ownership. For example, from that root
with no concurrent readers or writers, use Python 3 and keep the printed
identifier private. The identifier is a correlation aid, not a lock.

```bash
python - <<'PY'
from datetime import datetime, timezone
from pathlib import Path
import json
import uuid

path = Path(".claude/state/shakedown-active.json")
path.parent.mkdir(exist_ok=True)
record = {"started_at": datetime.now(timezone.utc).isoformat(), "session_id": str(uuid.uuid4())}
with path.open("x", encoding="utf-8") as stream:
    json.dump(record, stream)
if json.loads(path.read_text(encoding="utf-8")) != record:
    raise SystemExit("Unexpected sentinel state")
print(record["session_id"])
PY
```

Recheck ownership, timestamp and actual activation after creation and
throughout the run. Stop before 24 hours. PPDS caches activation for five
seconds and treats absent, stale, corrupt or unreadable state as
inactive. It never deletes the file and does not check ownership. Never
treat file existence, a cached result or the absence of a refusal as proof.

### Exercise and finish

Use [surface verification](runbooks/verification.md) to compare affected
commands, screens, panels and tools with their specifications. Check
successful reads and safe errors, navigation, sorting, filtering, counts
and parity. Check registrations, reachability, logging, pool use and
shared Application Services against [the constitution](../specs/CONSTITUTION.md).
PPDS refuses every CLI command that writes to Dataverse, and the same
writes when they come through the daemon, the extension or the MCP server.
See [what the check does not cover](#what-the-check-does-not-cover) and the
[guard spec](../specs/shakedown-guard.md) before relying on any path.

- Keep the exercise read-only. No GitHub writes, Dataverse mutations,
  publication or real deployment while armed. Plugin deployment checks
  require `--dry-run` and explicit scope. Start MCP with `--read-only`.
- Build a feature-by-surface matrix from the specs and code for the agreed scope.
  Record sanitized observations per feature and surface, parity
  differences, independent expected results, severity, unresolved failures
  and untested cells with reasons. Keep raw evidence private. Obtain
  maintainer disposition for gaps. No waiver replaces required evidence.
  Stop affected work and report serious risks under [merge policy](MERGE-POLICY.md#every-change).
- On completion, failure or cancellation, stop and verify shutdown of
  only this run's clients and daemons. Check residual state. Disarm last.
  In the still-exclusive root, verify the same file, timestamp and session
  ID before removing **only this run's sentinel**. If ownership, path or
  concurrency is uncertain, leave it alone and report it. End the isolated
  parent process or restore only variables this run set. Verify cleanup
  independently. No write permission follows from disarming.
- A write test requires separate authority, fixture ownership, independent
  read-back and cleanup under [live proof requirements](../specs/test-gates.md#live-proof).
  Never fold it into a read-only exercise.

## What the check does not cover

PPDS makes the check itself, inside the services every surface shares
([#2303](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/2303)).
Nothing outside PPDS reads commands before they run. That leaves these
limits, and a sign-in that can only read is the one protection that covers
all of them:

- **The target.** PPDS has no list of allowed environments. The check
  refuses writes; it does not check which environment a command reaches.
- **Older builds.** A build without #2303, which is every 1.x release of the
  CLI and the extension, runs many write commands during a shakedown, for
  example `data`, `api request`, `forms`, `model-driven-app` and
  `publish --type entity`.
- **The variable set inside a command.** `PPDS_SHAKEDOWN=0` in front of a
  command switches the check off for that command.
- **The sentinel outside the project root.** PPDS finds the file only from
  the project root, so a process started elsewhere does not see it.
- **Commands that change only this computer.** For example `auth` changes,
  `env select`, `env config`, `env type`, `query history clear` and
  `delete`, `deployment-settings sync` and `version --update` still run.
  None of them writes to Dataverse.
- **Starting a daemon or a writable MCP server.** They start, and PPDS
  then refuses each write they try.

**Blocked write.** Stop the operation. Follow [owned cleanup](#exercise-and-finish)
after ending the exercise. Do not remove another run's protection.

## Common operator scenarios

- **New dev environment.** Confirm permission and the exact host offline,
  then repeat Phase 0. Changing an active profile can persist settings and
  needs separate approval.
- **Unexpected refusal.** Stop and check the active environment and the
  activation source. Never weaken a protection simply to silence a refusal.
- **Plugin deployment.** Use `ppds plugins deploy --dry-run` only within
  approved scope. A real deploy belongs to a separate authorized operation
  after the read-only session has ended.

## Related

- [Operating rules](MERGE-POLICY.md).
- [Verification guide](runbooks/verification.md).
- [Guard spec](../specs/shakedown-guard.md).
