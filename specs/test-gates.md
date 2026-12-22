# Test gates

**Status:** Implemented
**Code:** .github/workflows/build.yml, .github/workflows/test.yml, .github/workflows/full-verification.yml, .github/workflows/nightly.yml, .github/workflows/integration-tests.yml
**Surfaces:** CI

## Pull requests

Build and Test report `build-status` and `test-status` on pull requests to develop and main.
Changes outside the excluded documentation, authoring, extension and Python paths select .NET.
Inputs read by .NET tests also select it. Windows and Linux build all product frameworks and
run unit tests on .NET 10, plus the single-framework test projects on their own framework.
The test filter excludes the Integration category.

Changes to .NET or extension inputs run extension checks. Extension inputs also run end-to-end
tests on stable VS Code. Python tests run on every change. Changes to `.claude/`, the hook tests or the CLI also run
the non-differential hook suites. Dependency review must pass on every pull request. The changelog check and
TypeScript CodeQL run separately. See the [operating rules](../docs/MERGE-POLICY.md).

## Full verification

Full verification resolves one commit for all jobs. It runs every supported .NET test framework
on Windows and Linux, the native and VSIX packaging matrices, the Python and shell suites,
Windows tool tests, Node 22 compatibility, minimum and stable VS Code, and C# CodeQL.
Windows collects coverage on main and pull requests to main.

It runs nightly on develop, on pushes and pull requests to main, and on pull requests that
edit the workflow itself. A failed night opens or updates one issue. Every release needs a passing run
that was dispatched on a branch or tag at the exact release commit; the publishing workflows check this first. Schedules and dispatches
work only once the workflow is on `main`.

## Live Integration hold

Integration accepts only an input-free manual dispatch. Its tokenless job exits with a refusal.
It checks out nothing, reads no credentials and runs no live tests.

## Live proof

A change that affects what PPDS reads from or writes to Dataverse is tested against a real development environment
before it merges ([operating rules](../docs/MERGE-POLICY.md#every-change)). A mock or a skipped test is not live proof.
Record the commit, operation, expected and actual results, independent check and anything left behind on the pull request.

- **P5. Target.** Use the development environment the maintainer has set aside for testing. Any other target needs the
  maintainer's permission for that run. Confirm the target before any network access, then check the signed-in identity
  and the actual target. Stop on a denial, a mismatch or doubt.
- **P6. Isolation and cleanup.** Let one run change schema at a time, in its own disposable solution. Write only to rows
  the run created. Check the target, ownership and row versions before deleting anything. Clean up only what the run
  created, look for leftovers even after a failure, and report them.
- **P7. Lasting effects.** Get the maintainer's approval before anything that cannot be undone or that outlives the run.

Review an outside contributor's code before running it. Never give code that has not been reviewed any credentials.
Check writes with a separate SDK read-back, and reads against data whose content you know independently.
For SQL value computation, compare against real SQL Server.
Keep secrets, environment addresses, private identities and personal paths out of public evidence.
See the [live test design guide](../docs/runbooks/verification.md#live-test-design).
