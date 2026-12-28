# Reviewing dependency updates

Use the [merge policy](../MERGE-POLICY.md) to decide which checks and approvals a change needs.
The [classifier](../../../scripts/dependabot/classify.py) suggests a group and explains why.
It cannot approve a change. If the proposed group conflicts with the policy, retain the stricter
checks and hold the proposal for maintainer review. Record the discrepancy.
Keep the policy unchanged during triage.

Routine version updates run weekly on Monday: one grouped PR of minor and patch updates each for NuGet,
the extension and the website. Security updates get their own PR at any version.

Dependabot does not propose majors for these three. Look for them when planning a minor release, with
`dotnet list PPDS.sln package --outdated` and, in `src/PPDS.Extension` and `website`, `npm outdated`.
Take one only for a stated benefit. Packages versioned with .NET (`Microsoft.Extensions.*`, `System.*`,
`Microsoft.Bcl.*`) stay on the 10.x line while PPDS runs on .NET 10, because the published libraries pass
their versions on to the people who use them.

## Check the release and branch first

Stop routine triage during a release, including while a `release/*` branch
exists or release tags are being pushed. Stop if `main` is red.
Record the hold. If a merge breaks the branch, restore verified health before taking another change.

Work through one proposal at a time. Keep the input list together with
the classification so the PR, base branch and exact head remain visible.
Include every open PR by Dependabot and every open PR labeled
`dependencies`, regardless of author. From the repository root, use these
read-only queries to start the inventory. Check each command succeeded.

```bash
gh pr list --author 'app/dependabot' --state open --limit 100 --json number,title,url
gh pr list --label dependencies --state open --limit 100 --json number,title,url
```

If either list reaches the limit, paginate to the end before continuing.
Combine the results by PR number. For each PR, select an unused private
file outside the checkout and run the following in Bash. Compare the
file list with the full paginated PR diff at the same head. Check the base
and head again before relying on the classification. Missing or conflicting
information requires Group C review.

```bash
(
  set -o noclobber
  input='<unused-local-file>'
  gh pr view '<number>' --json number,title,author,labels,headRefName,baseRefName,headRefOid,files,body,url --jq '[.]' > "$input" || exit 1
  python scripts/dependabot/classify.py < "$input" || exit 1
)
```

Inspect the full diff, including lockfiles and each transitive update. Check the manifest,
release notes and actual versions against the classification. If any member, version,
breaking change or impact is uncertain, use Group C and hold for maintainer review. A grouped update inherits
its most restrictive requirement. For a group containing any minor update,
require at least Group B checks even if all members are tooling or test packages
and the classifier suggests A. Any major member requires Group C. Check the [auth-critical list](../../../scripts/dependabot/classify.py)
and every protected path even when the classifier reports a routine update.

| Group | Verification and decision |
| --- | --- |
| A | Obtain a fresh independent review of the exact change and check all merge gates. |
| B | Run the affected checks below and obtain the same review. Auth-critical packages and changes to the Auth project require maintainer review even for patches. |
| C | Require a maintainer decision. This includes every unresolved ambiguity, major update, breaking change, GitHub Actions update and change under `.github/`. Supply the required major-version evidence before integration. |

## Verify each affected area

Use an isolated checkout of the exact head with the repository's pinned tools. Run the applicable
checks separately and keep their results. These examples exclude integration tests. Any test
that requires a real environment needs separate authorization.

| Change | Focused command |
| --- | --- |
| Authentication | `dotnet test tests/PPDS.Auth.Tests --filter "Category!=Integration" -v q` |
| Dataverse | `dotnet test tests/PPDS.Dataverse.Tests --filter "Category!=Integration" -v q` |
| Other NuGet dependencies | `dotnet test PPDS.sln --filter "Category!=Integration" -v q` |
| Extension dependencies | From `src/PPDS.Extension` with locked dependencies installed, run `npm test` and `npm run typecheck`. |
| Website dependencies | From `website` run `npm ci` and `npm run check`. |

Include impacted consumers of centrally managed packages. For other ecosystems or directories,
use the checks that exercise that dependency in its actual consumer. Record missing coverage
and obtain the required decision before proceeding.

## Verify the result

A failed check or conflict stops that proposal. Do not retry during triage. Handle any
separately authorized recovery under the merge policy outside triage.
A new head, including an automatic rebase, needs fresh review and checks. Wait for code scanning,
resolve every review thread and [check the pull request's alerts](../../../.github/CODE_SCANNING.md#codeql-configuration).
The CodeQL check is neutral on pull requests and does not show them. Use the approved
squash procedure with the reviewed head pinned. Do not enable auto-merge for this procedure.

Record the PR, group, reason, review verdict, reviewed head, checks,
outstanding decisions and any landed commit. Age alone never justifies closing a proposal. Check open work over
30 days old for drift. Treat an older PR as superseded only when a newer PR names it
explicitly or strictly contains its version range. Verify that all intended changes
are preserved in either case. Otherwise keep both proposals open.
Verify authority separately before commenting, closing, merging or deleting a branch.
