# Set up a maintainer machine

What a maintainer's computer needs beyond a contributor's, so that coding agents can do
maintainer work on it. None of it is in the repository's shared settings, and none of it
syncs between machines: do it once on each. Nothing here is a secret. Keep the secrets
themselves (tokens, client secrets, certificates) out of the repository and out of chat.

Contributors need none of this.

## 1. The agent's GitHub identity

Agents working for the maintainer act as `ppds-agent`, never under the maintainer's own
account, except to push a release tag that the maintainer has approved ([operating rules](MERGE-POLICY.md#who-decides)).

1. Sign the agent account in to the GitHub CLI under its own configuration folder, so it
   never replaces your own sign-in:

   ```powershell
   $env:GH_CONFIG_DIR = "<a folder of its own, outside the repository>"; gh auth login
   ```

2. In your main checkout, create `.claude/settings.local.json`. Git ignores this file. Use
   the full path of the folder from step 1 and the agent account's own no-reply address:

   ```json
   {
     "env": {
       "GH_CONFIG_DIR": "<full path of that folder>",
       "GIT_AUTHOR_NAME": "ppds-agent",
       "GIT_AUTHOR_EMAIL": "<id>+ppds-agent@users.noreply.github.com",
       "GIT_COMMITTER_NAME": "ppds-agent",
       "GIT_COMMITTER_EMAIL": "<id>+ppds-agent@users.noreply.github.com"
     }
   }
   ```

3. Check it in a new agent session, including one that works in a worktree:
   `gh api user --jq .login` and `git var GIT_AUTHOR_IDENT` must both name `ppds-agent`.

## 2. Your own permission rules

The shared `.claude/settings.json` blocks only publishing and `ppds data truncate`, and
asks before a tag is deleted or moved. It does not ask before a release: an agent needs the
maintainer's explicit approval, given for that release. Rules that are a matter of
taste, such as blocking force pushes, `git reset --hard`, `git clean`, `curl`, `sudo` or
global npm installs, go in your own `~/.claude/settings.json` (every project on the
machine) or in the checkout's `.claude/settings.local.json` (this project only).

## 3. The test environment

- Create a PPDS profile for the development environment set aside for testing. Agents use
  that environment and no other ([live proof](test-gates.md#live-proof)).
- For the integration tests, copy `.env.example` to `.env.local` and fill it in. Git
  ignores `.env.local`.

## 4. Shakedowns

Run a read-only shakedown with a sign-in that can only read. `PPDS_SHAKEDOWN=1` makes PPDS
refuse writes, but only a read-only sign-in also covers older builds and a wrong target.
Follow [Phase 0](SAFE-SHAKEDOWN.md#phase-0) every time.

## 5. Check a machine

| Check | Command | Expect |
|-------|---------|--------|
| Agent identity is set | `gh api user --jq .login`, in an agent session | `ppds-agent` |
| Commits are the agent's | `git var GIT_AUTHOR_IDENT`, in an agent session | `ppds-agent` |
| No leftover Git hook path | `git config --get-all core.hooksPath` | nothing |
| Your own rules are present | open `~/.claude/settings.json` | your deny and ask rules |
| Test profile exists | `ppds auth list` | the test environment's profile |
