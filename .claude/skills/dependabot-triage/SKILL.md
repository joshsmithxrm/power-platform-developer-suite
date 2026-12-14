---
name: dependabot-triage
description: Assess dependency changes and identify the checks and approvals required by the PPDS merge policy.
---

# Dependency review

Use the [merge policy](../../../docs/MERGE-POLICY.md#who-merges) for authority
and the [group rules](../../../docs/MERGE-POLICY.md#grouped-dependabot-prs)
for test requirements. This guide grants no permission to merge, enable
auto-merge, delete a branch, close a PR or post a message.

- Stop routine triage during a release (a `release/*` branch exists or tags are
  being pushed) or when `main` is red. Record the hold.
- Review one PR at a time. Use `scripts/dependabot/classify.py` with the complete
  PR data. Check every member, the diff and release notes. Apply the stricter
  rule if the classifier disagrees with the policy. Flag discrepancies for the
  maintainer without changing policy during triage.
- Record the head SHA, group, reason, required approvals, test results and gaps.
  A grouped minor needs at least Group B even for tooling. Auth-critical bumps
  need area tests and maintainer-first review. Major, breaking, ambiguous and
  GitHub Actions updates are Group C and require the maintainer's decision.
- Hold a PR on failed checks or conflicts. Do not retry during triage. A changed
  head requires fresh checks and independent review. All merge gates still apply.
- Consider supersession only when a newer PR explicitly names the older PR
  or strictly contains its version range. Otherwise keep both open. Check proposals older than 30 days for drift. Age alone
  never establishes supersession.

## Area tests

Run each applicable command in an isolated checkout before independent review
for Group B and auth-critical changes. Preserve all other required evidence.

- Touches `src/PPDS.Auth/**`: `dotnet test tests/PPDS.Auth.Tests --filter "Category!=Integration" -v q`
- Touches `src/PPDS.Dataverse/**`: `dotnet test tests/PPDS.Dataverse.Tests --filter "Category!=Integration" -v q`
- Other NuGet: `dotnet test PPDS.sln --filter "Category!=Integration" -v q`
- npm (extension): `( cd src/PPDS.Extension && npm test && npm run typecheck )`
