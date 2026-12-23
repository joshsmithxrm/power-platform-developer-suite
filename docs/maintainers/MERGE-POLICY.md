# Operating rules

These are the rules no tool can check. What GitHub enforces is not repeated here, and
[test gates](test-gates.md) describes what CI runs. If another document disagrees with this page about
merging, this page wins.

## Every change

- Open pull requests against `main`.
- Whoever writes a change does not review it. It merges when the reviewer has no open findings on the final commit.
  Merge exactly that commit: `gh pr merge <number> --squash --match-head-commit <reviewed-sha>`.
- A change that affects what PPDS reads from or writes to Dataverse is tested against a real development environment
  before it merges. If you don't have one, say so in the pull request and a maintainer will run it. An outside
  contributor's code is run only after it has been reviewed, because it runs with the maintainer's access.
  [How to run it safely](test-gates.md#live-proof).
- Wrong data, lost data, an unguarded write or a write to the wrong target is fixed before the change that causes it
  merges. Report security problems [privately](../../SECURITY.md).
- Keep the credit of [outside contributors](CONTRIBUTOR-LIFECYCLE.md).
- A merge waits for the pull request's own checks, never for a run on `main`. Look at the latest finished Build and
  Test runs there: if either is red, fix that first. A red night is also fixed before other work.

## Issues

- GitHub issues are the only backlog. An issue is work we intend to do: one root cause, about one pull request.
- Search issues and open pull requests before filing or starting work. Fix small things in the pull request in hand.
- An audit files one issue that lists its findings. Split out only what will be done, and any wrong-data or
  wrong-target bug in code we are keeping.
- The milestone is the release. An issue without one is not planned. There are no epics: the release tracker lists
  what must be demonstrated and what blocks it.
- A pull request that replaces another closes it.
- Reports from outside contributors get a reply when read and when fixed.

## Who decides

Agents working for the maintainer act as `ppds-agent`, never under the maintainer's account,
except to push a release tag that the maintainer has approved ([setting up a maintainer machine](SETUP.md)). They work without asking, up to and including the
merge. The maintainer decides:

- releases and publishing, repository settings and secrets
- any live environment other than the development environment set aside for testing
- signing, and the dependency updates the [dependency runbook](runbooks/dependency-review.md) reserves
- product behavior or a breaking change that is not already on an approved issue
- an outside contributor's pull request, and closing or rewriting anyone else's work
- anything that cannot be undone

Bring the maintainer a question with a recommendation, and keep other work moving meanwhile.
