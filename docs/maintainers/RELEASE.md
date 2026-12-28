# PPDS Release Operations

How PPDS releases work: tags and versions, the publishing workflows and what they check, the credentials, the
strong-name key and the distributed native runtime. Every tag and every publication needs the maintainer's
explicit approval for that release ([VERSIONING.md](../VERSIONING.md#9-decisions-in-documents), rule 9.2).

The steps of a release are in [docs/maintainers/runbooks/release.md](runbooks/release.md). The docs-site preview is in
[docs/maintainers/runbooks/docs-release.md](runbooks/docs-release.md).

## Tags and versions

| Tag | Publishes | Workflow |
|---|---|---|
| `v2.1.0` | PPDS.Dataverse, PPDS.Migration, PPDS.Cli and PPDS.Mcp on nuget.org, all with this version; the CLI for five platforms on a GitHub release; PPDS for VS Code on the Marketplace for the same five platforms, with this CLI inside | `publish-nuget.yml`, `release-cli.yml` and `extension-publish.yml` |
| `Plugins-v3.1.1` | PPDS.Plugins on nuget.org | `publish-nuget.yml` |

- The version comes from the tag, and no file in the repository carries one. MinVer reads it for the NuGet packages, and
  `scripts/ci/pack_extension.sh` writes it into the packaged extension. `src/PPDS.Extension/package.json` always says
  `0.0.0`, so a package with that version was built outside a release.
- A suffix such as `-rc.1` makes a NuGet package and the GitHub release a pre-release. Such a tag does not publish the
  extension, because the Marketplace takes only `major.minor.patch`. How a candidate of the extension reaches testers is
  to be decided before 3.0 ([#2541](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2541)).
- PPDS.Auth has no package of its own since 2.0. It is a part of the CLI and the MCP server.
- 1.x releases used one tag per package, such as `Cli-v1.4.2`, and the extension had `Extension-v*` tags up to 2.0. No
  such tag publishes from `main` any more.
- To find out what shipped, trust the tag and not a branch.

## When to release

- **A patch** when a merged fix is worth one: wrong behavior, lost data, a crash, a security vulnerability of any severity,
  or a regression. The maintainer decides, and may collect several fixes. Documentation, tests, refactoring and polish need
  no release.
- **A minor or major** when its milestone is finished. `milestone-release-check.yml` then opens an issue that says so.

There is no calendar, and nothing is published by a merge. Releases are made from `main`; there are no release branches.

## Publishing pipeline

Every release workflow first runs `scripts/ci/require_full_verification.py`. It stops unless the tagged commit is on
`main` and Full verification passed on exactly that commit, in a run that was started by hand. Only a dry run of the
extension skips it. A `v*` tag also stops when the root `CHANGELOG.md` has no section for its version, when that section
has no entry, when the section of a stable version has no date, or when a breaking change is in a version that is not a
new major (`scripts/ci/check_changelog_entry.py --tag`). For a stable version the same goes for
`src/PPDS.Extension/CHANGELOG.md`, where a sentence is enough. The jobs that upload use the GitHub environment `release`, which accepts
`v*`, `Plugins-v*` and the tag names of earlier releases. A tag that the environment does not accept fails before
anything is uploaded.

**NuGet.** The `build-package` job has no credentials. It runs `scripts/ci/pack_release.sh`, which builds every package of
the tag and then checks, with `scripts/ci/verify_release_inputs.py`:

- each package's name, version, source commit and dependencies on other PPDS packages;
- the version and source commit of every PPDS assembly in it. PPDS.Plugins has its own version, so inside a tool only its
  commit is checked;
- the strong name of PPDS.Plugins, with its whole public key;
- that no package of the release has this version on nuget.org yet.

The `publish` job gets only the finished packages. It checks that they are the ones this run built and that the versions
are still free, and only then signs in. It uploads PPDS.Dataverse, PPDS.Migration, PPDS.Cli and PPDS.Mcp in that order and
stops at the first failure. **If it stops halfway, re-run the failed jobs.** The packages are kept for 30 days, so the
re-run uploads the same files and passes over those that are already public. Before it signs in, it compares each of those
with the package that was built, and stops if one is different.

The last job takes every package from nuget.org like a user would. It compares its contents with the package that was
built, runs the tools, and compiles a small project against the libraries.

**CLI binaries.** `release-cli.yml` owns the GitHub release: nobody creates it by hand. It drafts the release with the
notes from the section of its version in the root `CHANGELOG.md`, uploads the five binaries and `checksums.sha256`, and
publishes it when they are complete. GitHub allows 125,000 characters. For a longer section, the notes are its
introduction, the number of changes of each package and a link to the whole section. The notes of a stable version end
with a link to the section of the extension's changelog. A re-run continues its own draft and
replaces nothing. Afterwards it downloads and checks the public files.

**Extension.** `extension-publish.yml` runs `scripts/ci/pack_extension.sh` for each platform. The script builds the CLI,
packages the extension with the version of the tag and checks the VSIX: its version, platform and files, and that the CLI
inside it has the same version and comes from the tagged commit. The workflow publishes exactly those files. Afterwards
it downloads and checks all five from the Marketplace.

**Rehearsal.** Full verification contains the job `release-rehearsal`. It builds, checks and installs the packages of an
imaginary `v999.0.0` and `Plugins-v999.0.0` with the same scripts, on every release commit and every night. The job
`extension-release-rehearsal` does the same for the extension on all five platforms. Neither has permission to publish. What
they cannot rehearse is signing in to nuget.org and the Marketplace, and the uploads.

The checks on public files look every two minutes, at most 30 times. If one fails, stop and investigate. Automation never
unpublishes, deletes, deprecates or replaces a public artifact.

## NuGet trusted publishing

`publish-nuget.yml` signs in with pinned official NuGet/login and receives a temporary key. There is no stored key and no
fallback to one. The login user is **joshsmithxrm**, the nuget.org account that owns the five packages. The step that
checks `NUGET_PUBLISH_USER` uses the same name. NuGet's token service searches policies by their creator, so the login user
must be the **individual policy creator**.

The policy is active since 2026-12-22 for PPDS.Cli, PPDS.Dataverse, PPDS.Mcp, PPDS.Migration and PPDS.Plugins. If it ever
has to be made again: a policy
[covers only the packages its owner owns](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing), so create
it while signed in as joshsmithxrm, and choose joshsmithxrm as its owner. Use repository owner `joshsmithxrm`, repository
`power-platform-developer-suite`, workflow `publish-nuget.yml` and environment `release`. If nuget.org offers a package
list, limit it to those five, new versions only.

nuget.org checks the repository, the workflow file name and, when the policy names one, the environment. It does not check
the branch, so the policy must name `release`. Only the `publish` job may request the token (`id-token: write`), and
nothing is restored, built, packed or signed there.

A policy that nuget.org shows as active is not proof that it can publish. The token exchange and the upload stay
unverified until the first real publish, after the maintainer's final publication approval.

References: [NuGet trusted publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing),
[individual creator binding](https://github.com/NuGet/NuGetGallery/blob/main/src/NuGetGallery.Services/Authentication/Federated/FederatedCredentialService.cs#L396),
[official login action](https://github.com/NuGet/login).

## Signing and credentials

| Surface | Signing or publishing credential | Workflow |
|---|---|---|
| NuGet packages and symbols | Temporary API key from NuGet trusted publishing (OIDC via `NuGet/login`, [above](#nuget-trusted-publishing)). There is no stored NuGet key: the `NUGET_API_KEY` secret was deleted on 2026-12-22. A rerun of a tag from before this workflow fails, because its publisher used that secret | `.github/workflows/publish-nuget.yml` |
| PPDS.Plugins assembly strong name | No secret (`PLUGINS_SNK_BASE64` was deleted on 2026-12-22): the committed `src/PPDS.Plugins/PPDS.Plugins.snk`, public on purpose ([Strong-Name Keys](#strong-name-keys)) | Every build |
| Other .NET assemblies | Not strong-name signed | n/a |
| VS Code Extension | Short-lived credential from [Marketplace trusted publishing](https://code.visualstudio.com/api/working-with-extensions/publishing-extension) (`vsce publish --oidc`). The Marketplace policy names this repository, `extension-publish.yml` and the `release` environment. There is no stored token: the `ADO_MARKETPLACE_PAT` secret, which older tags use, was deleted on 2026-12-24. A rerun of such a tag fails; release a new version instead | `.github/workflows/extension-publish.yml` |
| CLI GitHub release and binaries | The workflow's `GITHUB_TOKEN` | `.github/workflows/release-cli.yml` |
| Windows code signing of CLI `.exe` files | **Not implemented.** `release-cli.yml` ships unsigned executables, so users may see SmartScreen warnings. There is no `signtool` step and no signing-certificate secret; adding Authenticode signing is a follow-up. | n/a |
| macOS notarization | Not implemented. If added, it would run as a post-sign step in `release-cli.yml`, which builds the macOS binaries. | n/a |

Secrets live only in the repository's Actions secrets. Never place them, or a
temporary NuGet key, in commits, comments or chat.

## Strong-Name Keys

PPDS.Plugins is the only strong-named product assembly (`SignAssembly` in
`src/PPDS.Plugins/PPDS.Plugins.csproj`); the other packages are not strong-named.
Every build signs it with
`src/PPDS.Plugins/PPDS.Plugins.snk`, the key pair committed beside the project.

**The key is public on purpose.** A strong name tells .NET which library an
assembly is. It does not prove who published it: the nuget.org account and its
[trusted publishing](#nuget-trusted-publishing) policy do that. Microsoft
[suggests checking the key in](https://learn.microsoft.com/dotnet/standard/library-guidance/strong-naming)
for open-source libraries, except when the key has granted special permissions
in a partial-trust setup. Nothing in this repository or its history does that. A
committed key cannot be lost, and a secret scanner that reports this file is not
reporting a leak.

**Never replace it.** The `PublicKeyToken` (`0b0809faff135778`) comes from this
key, and every assembly built against PPDS.Plugins refers to that token. A new
key makes a different library and breaks all of them, so there is no rotation
procedure, and the key being public is not a reason to make one.

- `PPDS.Plugins.PublicKey` is the public half. The release-input check and the
  live-test fixtures use it, and `tests/ci/test_plugins_strong_name_key.py`
  checks that the two files match.
- `.gitignore` still ignores every other `.snk` file.

## PPDS.Plugins lock file

`src/PPDS.Plugins/packages.lock.json` is committed (#1669). When the `CI`
environment variable is `true` (GitHub Actions sets it in every job), restore
fails with NU1004 if the lock file does not match the project. That includes the
publish workflow, which builds the released package.

Outside CI, restore updates the lock file instead of failing. After changing the
version of a package PPDS.Plugins uses (`MinVer`, `Microsoft.SourceLink.GitHub`
or the central `Microsoft.NETFramework.ReferenceAssemblies.net462` pin in
`Directory.Packages.props`, or the literal
`Microsoft.NETFramework.ReferenceAssemblies` version in the project), regenerate
the lock file and commit it with the change:

```bash
dotnet restore src/PPDS.Plugins/PPDS.Plugins.csproj --force-evaluate
```

To check it the way CI does, use `--locked-mode` instead of `--force-evaluate`.

A restore with a runtime identifier is not locked, because the committed file has
no runtime sections. The single-file CLI publish does such a restore, so the
`PPDS.Plugins.dll` inside the released CLI binaries and the extension's bundled CLI
comes from an unlocked restore.

## Related

- Release procedure: [docs/maintainers/runbooks/release.md](runbooks/release.md)
- Docs-site release: [docs/maintainers/runbooks/docs-release.md](runbooks/docs-release.md)
- CI workflow: `.github/workflows/publish-nuget.yml`
- Public artifact verifier: `scripts/ci/verify_public_release.py`

## Distributed native runtime

PPDS for VS Code has packages for Windows x64 and Arm64, macOS x64 and Arm64, and Linux x64. There is no extension
package for Linux on ARM yet ([#2582](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2582)).

Native GitHub CLI executables and the five platform-specific VSIX payloads select
net10.0, self-contained/single-file with compression. Libraries and CLI/MCP tool
packages retain their existing 8/9/10 framework assets; Plugins retains net462.
The runtime switch adds no separate runtime install requirement for native/VSIX
users. .NET 8/9 servicing ends November 10, 2026; compatibility assets do not extend
Microsoft support. [Lifecycle](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/).
PPDS 2.0 keeps the net8.0 and net9.0 assets; they are dropped in a later release
([maintainer decision](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1739#issuecomment-7020932723):
"Keep in 2.0; drop later"). A drop follows rule 3.5 of
[VERSIONING.md](../VERSIONING.md#3-what-may-change-in-a-patch-a-minor-and-a-major):
in a minor release only if the release before it announced the drop, otherwise in a major.

Distribution builders pin SDK 10.0.116 in the existing feature band, and candidate
validation requires runtime 10.0.16 or a later stable 10.0 patch. SDK 10.0.116 carries
runtime 10.0.16, which fixes the denial-of-service advisories
[CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) and
[CVE-2026-136570](https://github.com/advisories/GHSA-mr7c-36pq-2g89). Rebuild and verify the self-contained artifacts;
updating a user's installed runtime does not update their bundled runtime.
Earlier artifact results using 10.0.15 or older do not qualify the rebuilt candidates.

The Linux native ABI floor changes from glibc 2.23 to 2.27. That is a breaking change, so it ships in 2.0.0. VS Code already requires
2.28. An ABI-compatible system is not necessarily a supported distro. The current
Microsoft 8/10 Windows/macOS support rows match; do not present macOS14's absence
as a new migration-only drop. Debian12 differs between those tables, with an
ambiguous future-dated out-of-support entry in .NET 10; confirm support before promising
that distro. Existing linux-x64 artifacts are not musl/Alpine packages. Extension
support intersects its five targets, the CLI runtime and VS Code requirements.
[Runtime matrix](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md),
[VS Code requirements](https://code.visualstudio.com/docs/supporting/requirements).

PR/main Test checks build five candidate VSIX archives on matching native hosts,
inspect the actual archived binary and execute local extraction plus a bounded
private-stdio heartbeat. Five native CLI lanes verify the same runtime baseline;
Linux also executes the actual payload in a network-disabled, read-only UBI8
glibc 2.28 container with fixed synthetic identity/private tmpfs. The independent
net8 cache probe and net462 fixtures remain accurately labeled. Candidate outputs
are retained as CI artifacts; no publisher workflow or Marketplace token is used.

Candidate evidence records actual compiled MinVer/source, RID, runtime pack,
runtimeconfig/deps inputs and binary/VSIX hashes without forging a stable tag.
The existing ppds.version.json schema identifies RID/version, not CLR version.
Final immutable tags, signing, package/source/version guards and patched runtime
pack review still apply before publication. A net10.0 TFM alone is not proof of
the currently serviced patch or of every supported OS. Foreign-RID packaging is
not native execution evidence.

The harness alone invokes hidden `serve --quiet`: that explicit command/flag
combination skips the entire startup diagnostics block before status-file,
update-cache or background NuGet access. Default daemon launchers and other
commands retain their behavior. Heartbeat calls only `_heartbeat`; lazy auth DI
and the empty pool manager do not resolve profile/credential/Dataverse services.
That zero-provider boundary is source-reviewed; passing runtime observations
must be recorded separately. No real OS-profile/status-file fixture is required.
