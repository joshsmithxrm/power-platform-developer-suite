# Release Runbook

How to release PPDS. [docs/maintainers/RELEASE.md](../RELEASE.md) explains what each tag publishes, what the workflows check and which
credentials they use.

A release is one tag, such as `v2.1.0`, for the CLI, the MCP server, the two libraries and PPDS for VS Code. They all get
that version. PPDS.Plugins has its own tag and is released only when it changed.

## Who does what

**Every tag and every publication needs the maintainer's explicit approval, given for that release**
([VERSIONING.md](../../VERSIONING.md#9-decisions-in-documents), rule 9.2). Whoever prepares the release, a person or an
agent, asks for it once. The request names:

- the tags and their commit
- what each tag publishes, and what cannot be undone
- the GitHub releases that go with them, and that failed publishing jobs may be run again, if an agent is to do that too

The approval covers only what the request names. No tag is pushed before the approval and before Full verification has
passed on the commit. A `v*` tag also waits for the [data round trip](#data-round-trip).

With the approval, an agent may push those tags on that commit, and do the last point if the request named it. It uses the
maintainer's account only to push the tags, and `ppds-agent` for everything else. It checks the result of each step before
the next one, and stops and reports when something fails.

Not covered by the approval: another tag, version or commit, and hiding or deprecating a package. Each needs its own.

## 1. Prepare

1. Every pull request that belongs in the release is merged, and the checks on `main` are green.
2. Choose the versions with [VERSIONING.md](../../VERSIONING.md). The CLI, the MCP server, PPDS.Dataverse, PPDS.Migration
   and the extension get the same number, also when only one of them changed. If a breaking change since the last release
   touched any of the five, the number is a new major. The Changelog Check refuses an entry marked as breaking in another version. It cannot
   see a breaking change that the changelog does not mark, so look at the pull requests as well:

   ```bash
   gh pr list --state merged --base main --label breaking-change --search "merged:>=<date of the last release>" --limit 1000
   ```

3. A stable release with a new major or minor version cannot proceed without a security review in
   `docs/qa/security-review-<scope>.md` that covers the changes since the last stable release. Patches and pre-releases are
   exempt.
4. A stable release with a new major version cannot proceed until its demonstrations have passed on the published release
   candidate, against a development environment. The release tracker lists them. Record there, for each one, the
   candidate's version, the date, the result and a link to the evidence.
5. No open product decision affects the release: what is in it, what is held back, and which addresses its texts link to.
   The text of a published package or extension can only change with a new version.
6. Somebody looked at the release as a new user would. This comes before the release commit is chosen, and is repeated for
   what changed since:
   - Read the README of each package and of the extension. They become the pages on nuget.org and the Marketplace. Open
     every link, and check that nothing is offered that is not part of the release.
   - Install the packages and the packaged extension, from a candidate or built from `main`, on each platform they are
     published for. Connect, and open the main screens. Name in the changelog the platforms that nobody could try.

### Release candidates

A candidate of the shared version is `v2.0.0-rc.1`, and one of PPDS.Plugins is `Plugins-v3.1.1-rc.1`. Its changes stay in
the section of the stable version. If a candidate fails, the next one raises the number: `-rc.2`.

A candidate does not publish the extension, because the Marketplace takes only `major.minor.patch`. To try the extension
of a candidate, use the `candidate-vsix-<platform>` files that Full verification keeps for 7 days. They have the version
0.0.0.

No version number is in the commit, so the stable tag goes on the commit of the last candidate that passed. A change
after it, also of a date or a text, needs its own Full verification run. Anything other than dates, changelogs and
documents needs a new candidate.

## 2. Open the release pull request

- In the root `CHANGELOG.md`, which the four packages share, in the extension's, and in the one of PPDS.Plugins if it is
  released, replace `Unreleased` in `## [X.Y.Z] - Unreleased` with the date. Check that each entry says what changed for
  the user and that the pull requests it names exist.
- The extension's changelog needs a section for every stable version, because the Marketplace shows that file. If nothing
  in the extension changed, write a sentence that says so.
- **Set the date before any release candidate that may become the release** ([above](#release-candidates)). The stable tag then goes on the commit of the last candidate that passed, and
  `v<X.Y.Z>` is refused on a commit where one of the two sections has no date. The date may differ from the day of the release by a
  few days: the commit that passed is the one that is released, so another day needs no new candidate. A candidate needs
  no section of its own, because its notes are taken from the section of its version.
- While the section has a date, the Changelog Check accepts no new entry in it. If the candidate fails, the pull request
  with the fix sets the section back to `Unreleased`. Set the date again before the next candidate.
- Run `python scripts/ci/check_changelog_entry.py --tag v<X.Y.Z>`, with the number of the stable version also when a
  candidate comes first. It checks that the section exists and has an entry, that a stable version has a date, and that a
  breaking change is only in a new major version. The release workflows run it too, but only after the tag was pushed.
- A notice about a security or data-safety fix is merged after the packages are public. Link it as `blob/main/<path>`: the
  release page keeps such a link, which works as soon as the notice is merged. Only links to a changelog are changed to the
  released commit. Open each link on the release page once the notices are merged.
- Read the introduction of the section in the root `CHANGELOG.md`. If the section is too long for a GitHub release, the
  notes there are only this introduction, the number of changes and a link.
- **Open the next version**: after a stable release, add the next `## [X.Y.Z] - Unreleased` section to the same
  changelogs, in the root one with a `### <package>` heading for each package that gets an entry. Without it the Changelog
  Check fails every pull request that changes the package.
- Credit outside contributors as the [contributor lifecycle](../CONTRIBUTOR-LIFECYCLE.md) says.

Name it `chore(release): PPDS X.Y.Z`. It is reviewed and merged like any other pull request.

## 3. Verify the exact commit

Take the full ID of the merged commit, start Full verification on it and wait until it passes. One run covers every tag on
the commit. A run on a pull request does not count.

```bash
gh workflow run full-verification.yml --ref main
gh run list --workflow full-verification.yml --event workflow_dispatch --commit <release-commit-full-sha>
```

If `main` has moved on, the second command lists nothing. Then test a temporary branch at the release commit, and delete
the branch when the run has finished:

```bash
git push origin <release-commit-full-sha>:refs/heads/verify-<short-sha>
gh workflow run full-verification.yml --ref verify-<short-sha>
```

The run contains a rehearsal of the release: every NuGet package is built, checked and installed, and the extension is
packaged and checked with a made-up version. It cannot rehearse signing in to nuget.org and the Marketplace.

### Data round trip

Full verification has no Dataverse, so it cannot see that `data export`, `data import` or `data load` changes data. Before
every `v*` tag, also of a patch, build the CLI of the release commit and run this against the development environment set
aside for testing:

```bash
dotnet build src/PPDS.Cli/PPDS.Cli.csproj -c Release -f net10.0 -v q
python tests/live/data_round_trip.py --environment <url> --ppds src/PPDS.Cli/bin/Release/net10.0/ppds
```

In about 20 minutes it makes its own tables and more than 5,000 rows, compares every column after an export, three imports
and a load, and deletes everything it made. The start of the file says what it needs, and what it does not cover. It uses the sign-in
variables that `ppds` reads, so an agent whose cloud environment has them needs nothing from the maintainer. Exit code 0
means that nothing differs. With 1, do not release: a value that comes back different is wrong data. Exit code 2 proves
nothing, so do not release then either: the run could not finish. Run the same command with `--clean-up`, which deletes what
is left, and then the test again. Name the result in the request for the approval.

No workflow runs it, because GitHub has no sign-in to Dataverse. Run it also for a pull request that changes how data is
exported, imported or loaded.

## 4. Push the tags

If PPDS.Plugins is released, push `Plugins-v*` first, wait until its workflow has finished, and only then push `v*`.
The `v*` tag starts three workflows at the same time: the NuGet packages, the CLI binaries and the extension. Each one
checks and publishes on its own, so one can fail while the others publish.
[If something goes wrong](#if-something-goes-wrong) says how to complete it.

Run this block once per approved tag, with the three values filled in. It stops before it creates the tag when
the commit is not on `main`, the tag exists, or the changelog of that commit does not fit a `v*` tag. If a step fails, look
at why before running it again, and never force anything.

```bash
(
  approved_url='<verified-PPDS-origin-url>'
  commit='<release-commit-full-sha>'
  tag='<approved-tag-name>'
  [[ $commit =~ ^[0-9a-f]{40}$ && $tag =~ ^(Plugins-)?v[0-9]+[.][0-9]+[.][0-9]+(-[0-9A-Za-z.-]+)?$ ]] || exit 1
  fetch_url=$(git remote get-url --all origin) || exit 1
  push_url=$(git remote get-url --push --all origin) || exit 1
  [[ $fetch_url == "$approved_url" && $push_url == "$approved_url" ]] || exit 1
  git fetch --no-tags origin refs/heads/main || exit 1
  git merge-base --is-ancestor "$commit" FETCH_HEAD || exit 1
  local_tag=$(git tag --list "$tag") || exit 1
  remote_tag=$(git ls-remote --refs origin "refs/tags/$tag") || exit 1
  [[ -z $local_tag && -z $remote_tag ]] || exit 1
  if [[ $tag == v* ]]; then
    files=$(mktemp -d) || exit 1
    git archive --output="$files/commit.tar" "$commit" CHANGELOG.md src/PPDS.Extension/CHANGELOG.md scripts/ci/check_changelog_entry.py || exit 1
    (cd "$files" && tar -xf commit.tar && python scripts/ci/check_changelog_entry.py --tag "$tag") || exit 1
  fi
  git tag "$tag" "$commit" || exit 1
  git push --no-follow-tags origin "refs/tags/$tag" || exit 1
)
```

## 5. Check the result

Each workflow ends with a job that takes the public files like a user would and checks them. All of them must be green:

```bash
gh run list --commit <release-commit-full-sha> --json status,conclusion,workflowName,url
```

Then look at what no workflow can judge: the notes on the GitHub release, and the public pages on nuget.org and the
Marketplace. They should show the texts that were read in [step 1](#1-prepare).
Install the extension once and connect.

`release-cli.yml` creates the GitHub release for the `v*` tag, which also links to what changed in the extension. For
PPDS.Plugins, create one from the changelog section:

```bash
gh release create <tag> --title "<name> X.Y.Z" --notes-file <notes.md> --verify-tag --latest=false
```

For a candidate, such as `Plugins-v3.1.1-rc.1`, add `--prerelease`. Without it, GitHub shows the candidate
as a stable release.

The docs site is released separately: see [docs-release.md](docs-release.md).

## If something goes wrong

**The release stopped at "Require a commit on main with a passing Full verification run".** Nothing was built or
published. If the commit is not on `main`, the tag is wrong: leave it and use a new version. If the run is missing, start it
([step 3](#3-verify-the-exact-commit)), wait until it passes, and re-run the failed jobs.

**The release stopped at "Require a dated changelog section, with breaking changes only in a new major version".** Nothing
was built or published. The changelog of the tagged commit does not fit the tag, so running the jobs again fails again.
Leave the tag where it is: a number that was tagged is never used again ([VERSIONING.md](../../VERSIONING.md), rule 1.3).
Correct the changelog on `main`. After a release candidate, go on with the next candidate number. After a stable tag, the
maintainer chooses the next version, and breaking changes need another new major. The block in
[step 4](#4-push-the-tags) runs the same check before it creates the tag, so this only happens to a tag that was made
without it.

**An upload failed or stopped halfway.** Do not push the tag again. Find the cause first: a failed sign-in points at the
trusted publishing policy on nuget.org or on the Marketplace. Then re-run only the failed jobs, within 30 days. They
upload the same files and complete what is missing:

```bash
gh run rerun <run-id> --failed
```

Never re-run everything: it builds new packages, which are refused once something is public, and the release can then only
be replaced by a new version. If an extension platform is public although its job failed, the
re-run refuses that platform; check the public files by hand.

**The log says "Public … is not the package this release built" or "NuGet version already occupied".** That
version was published by something else than this run, or everything was re-run. Nothing more is uploaded. Find out where
the public package came from, and release a new version.

**One part cannot be completed, although the others are public.** Fix the cause on `main` and release the next patch
version of everything. The missing part stays missing under the old number. Then correct the GitHub release of the old
version: say what is not available in it and link to the new one. Its notes say that the extension is part of the
release, also when its upload failed.

**A published package is bad.** Nothing published is replaced or deleted. Fix it on `main` and release the next patch
version of all four packages and the extension. Until then the maintainer can mark the bad version as deprecated on nuget.org.

**"tag_name was used by an immutable release" from `release-cli.yml`.** The version already has a published GitHub
release. Keep the tag, the assets and the failed run, and find out where that release came from.

**A tag from before December 2026 is re-run.** It runs the workflow of its own commit. For the NuGet packages that needs a
stored key, which is deleted, so it fails. Release a new version instead.

## Never

- Move, delete or push again a tag that was published, or use its version for something else.
- Create the GitHub release for a `v*` tag by hand.
- Replace the strong-name key ([Strong-Name Keys](../RELEASE.md#strong-name-keys)).
