#!/usr/bin/env python3
"""Classify dependabot PRs into Group A / B / C per docs/MERGE-POLICY.md.

The /dependabot-triage skill calls this module either as a CLI (one PR's JSON
on stdin, single classification on stdout) or imports `classify_pr()` directly.

Group A — routine: one short fresh review, then an agent merges it on green CI:
  - Patch bumps on non-critical paths
  - Tooling/test bumps regardless of patch/minor (eslint, knip, vitest, esbuild,
    @types/*, @playwright/test, Microsoft.NET.Test.Sdk)
  - Lockfile-only diffs
  (Never a github-actions bump: see Group C.)

Group B — verify-then-merge (run package-specific tests locally first):
  - Minor bumps on user-visible runtime libraries (Terminal.Gui, etc.)
  - Bumps to auth-critical packages (Microsoft.Identity.Client, Azure.Identity,
    Microsoft.PowerPlatform.Dataverse.Client) at any non-major version,
    patch included. These are maintainer
    first: after the tests and one fresh review, they wait for the
    maintainer's yes (docs/MERGE-POLICY.md "Who merges", category 5).
  - Anything bumping security-flagged packages
  - Bumps that touch src/PPDS.Auth/** at any version. These are maintainer
    first too (category 5).

Group C — maintainer first: no agent merges it until the maintainer has answered:
  - ANY major-version bump (universal exclusion per v1-prelaunch retro)
  - Bumps with "Breaking" / "BREAKING CHANGE" / removed APIs in the changelog
  - EVERY github-actions bump (patch, minor, major, grouped or single). These
    change the workflows, so the maintainer goes first on them. A PR is an
    Actions bump if its detected ecosystem is github-actions, it carries the
    github-actions label, its branch starts dependabot/github_actions/, or its
    diff touches .github/workflows/ or a .github/actions/**/action.yml|yaml
    file. This rule is applied last, over whatever group the version rules
    chose, so nothing else true of the PR can put it in Group A or B.
  - ANY dependency PR whose diff touches a path under .github/ (for example
    .github/dependabot.yml or a template), whatever its ecosystem: the
    maintainer goes first on everything under .github/. Applied with the
    github-actions rule, after the version rules.
  - Anything the rules cannot classify (for example an unparseable title)

No agent enables auto-merge. The group does not settle who merges: a PR in any
maintainer-first category of docs/MERGE-POLICY.md "Who merges" is maintainer
first whatever its group, and this module does not check those categories.

The ground truth for the policy is docs/MERGE-POLICY.md ("Who merges"). If this
file and that file disagree, the doc wins and this file needs a patch.
"""
from __future__ import annotations

import json
import re
import sys
from dataclasses import dataclass, replace
from typing import Iterable, Optional


# Packages whose bumps go through the verify-then-merge gate at any non-major version.
# Sourced from docs/MERGE-POLICY.md "Auth-Critical Packages" plus the v1-prelaunch
# triage session's discovered list.
AUTH_CRITICAL_PACKAGES = frozenset({
    "microsoft.identity.client",
    "microsoft.identity.client.extensions.msal",
    "azure.identity",
    "azure.core",
    "microsoft.powerplatform.dataverse.client",
    "system.security.cryptography.xml",
    "system.security.cryptography.pkcs",
})

# Packages whose patch/minor bumps are tooling (Group A regardless of update type).
# These touch dev-time tooling, never runtime.
TOOLING_PACKAGES = frozenset({
    "eslint",
    "knip",
    "vitest",
    "esbuild",
    "@playwright/test",
    "playwright",
    "prettier",
    "stylelint",
    "typescript",
    "typescript-eslint",
    "@typescript-eslint/parser",
    "@typescript-eslint/eslint-plugin",
    "@vscode/test-electron",
    "microsoft.net.test.sdk",
    "microsoft.codeanalysis.analyzers",
    "microsoft.codeanalysis.publicapianalyzers",
    "xunit",
    "xunit.runner.visualstudio",
    "xunit.skippablefact",
    "coverlet.collector",
    "moq",
    "fluentassertions",
    "fakeitem",
    "fakexrmeasy",
    "fakexrmeasy.v9",
})

# Tooling package name *prefixes* (e.g., @types/* are all tooling)
TOOLING_PREFIXES = (
    "@types/",
    "fakexrmeasy",
    "eslint-plugin-",  # ESLint plugins — dev-only lint tooling by naming convention
    "stylelint-config-",  # stylelint shareable configs — lint config by naming convention
)

# Paths that elevate any bump to at least Group B.
AUTH_CRITICAL_PATH_PREFIXES = (
    "src/PPDS.Auth/",
    "src/PPDS.Plugins/",  # strong-name signing surface
)

# Signals that identify a GitHub Actions bump directly, whatever other labels
# or ecosystem the PR carries (see is_github_actions_update). Compared
# case-insensitively.
_ACTIONS_LABELS = frozenset({"github-actions", "github_actions"})
_ACTIONS_BRANCH_PREFIXES = ("dependabot/github_actions/", "dependabot/github-actions/")

# Authors GitHub may report for Dependabot-authored pull requests. A
# ``dependencies`` label also opts a human-authored PR into the policy.
DEPENDENCY_UPDATE_AUTHORS = frozenset({
    "dependabot",
    "app/dependabot",
    "dependabot[bot]",
})

# Manifest/workflow paths used only as a fallback when labels and the branch
# name do not identify the dependency ecosystem (for example, a human-authored
# dependency PR carrying the ``dependencies`` label). Multiple ecosystems are
# deliberately left ambiguous so the enforcement gate fails closed.
_NPM_DEPENDENCY_FILES = frozenset({
    "package.json",
    "package-lock.json",
    "npm-shrinkwrap.json",
    "pnpm-lock.yaml",
    "yarn.lock",
})
_NUGET_DEPENDENCY_FILES = frozenset({
    "directory.packages.props",
    "packages.lock.json",
    "nuget.config",
})


@dataclass(frozen=True)
class Classification:
    """Result of classifying a single dependabot PR."""

    pr_number: int
    group: str  # "A" | "B" | "C"
    reason: str
    ecosystem: str  # "npm" | "nuget" | "github-actions" | "unknown"
    update_type: str  # "patch" | "minor" | "major" | "unknown"
    package: Optional[str]
    from_version: Optional[str]
    to_version: Optional[str]

    def to_dict(self) -> dict:
        return {
            "pr_number": self.pr_number,
            "group": self.group,
            "reason": self.reason,
            "ecosystem": self.ecosystem,
            "update_type": self.update_type,
            "package": self.package,
            "from_version": self.from_version,
            "to_version": self.to_version,
        }


# Regex for "Bump <pkg> from <a> to <b>" (case-insensitive on Bump).
# Captures package and both versions. Handles npm-scoped (@org/pkg), NuGet
# (Foo.Bar.Baz), and GitHub Actions style "v"-prefixed versions (e.g. v3 -> v4).
_BUMP_TITLE_RE = re.compile(
    r"^[Bb]ump\s+(?P<pkg>[@A-Za-z0-9._/-]+)\s+from\s+(?P<from>v?[0-9][^\s]*)\s+to\s+(?P<to>v?[0-9][^\s]*)",
)

# Regex for grouped bumps: "Bump the <group> group ..."
_GROUP_TITLE_RE = re.compile(r"^[Bb]ump\s+the\s+(?P<group>[A-Za-z0-9_.-]+)\s+group", re.IGNORECASE)

# Optional conventional-commit prefix dependabot prepends per .github/dependabot.yml
# commit-message config, e.g. "deps: ", "deps(extension): ", "chore(deps-dev): ".
# Stripped before matching the Bump/group patterns above, which anchor on "^Bump".
_CC_PREFIX_RE = re.compile(r"^[A-Za-z]+(?:\([^)]*\))?:\s+")

# Regex for individual member updates inside a grouped dependabot PR body.
# Dependabot enumerates each member with either tense ("Updates"/"Updated") and the
# package name as a markdown link "[<pkg>](url)", code-fenced "`<pkg>`", or plain.
_GROUP_MEMBER_RE = re.compile(
    r"Update[sd]\s+"
    r"(?:\[(?P<pkg_link>[@A-Za-z0-9._/-]+)\]\([^)]*\)|`?(?P<pkg>[@A-Za-z0-9._/-]+)`?)"
    r"\s+from\s+(?P<from>v?[0-9][^\s]*)\s+to\s+(?P<to>v?[0-9][^\s]*)",
)


def parse_group_members(body: str) -> list[tuple[str, str, str]]:
    """Extract individual (package, from_version, to_version) tuples from a grouped PR body.

    Dependabot grouped PR bodies enumerate member updates with lines like
    ``Updates `foo` from 1.0.0 to 1.0.1``. Returns one tuple per member
    bump found; deduplicated on (package, from, to). Empty list if none parsed.
    """
    if not body:
        return []
    seen: set[tuple[str, str, str]] = set()
    out: list[tuple[str, str, str]] = []
    for m in _GROUP_MEMBER_RE.finditer(body):
        pkg = m.group("pkg_link") or m.group("pkg")
        key = (pkg, m.group("from"), m.group("to"))
        if key in seen:
            continue
        seen.add(key)
        out.append(key)
    return out


def resolve_member_group(pkg: Optional[str], update_type: Optional[str]) -> str:
    """Resolve the per-member group ("A" / "B" / "C") for a single grouped-PR member.

    Mirrors the single-PR ``classify_pr`` decision tree, stripped to just the
    A/B/C group selection:
      - ``update_type`` in {"major", "unknown"} (or None coalesced to "unknown")
        -> C (per MERGE-POLICY.md "When unsure, default to manual merge")
      - auth-critical package at non-major -> B
      - tooling/test package at non-major -> A
      - otherwise: "minor" -> B, "patch" -> A, anything else -> C

    Note: per-member file-path / breaking-change detection is NOT applied here
    because grouped Dependabot PRs share a single diff and body across members;
    those signals are evaluated at the group level by ``classify_pr``.
    """
    t = update_type or "unknown"
    if t in ("major", "unknown"):
        return "C"
    if is_auth_critical_package(pkg):
        # Auth-critical at any non-major version -> verify-then-merge.
        return "B"
    if is_tooling_package(pkg):
        # Tooling at any non-major version -> Group A (routine).
        return "A"
    if t == "minor":
        return "B"
    if t == "patch":
        return "A"
    # Defensive — any unrecognised update_type defaults to manual review.
    return "C"


# Group ordering for "most conservative wins" comparisons.
# Higher number = more conservative; max() picks the worst of the bunch.
_GROUP_RANK = {"A": 0, "B": 1, "C": 2}


def most_conservative_group(
    members: Iterable[tuple[Optional[str], Optional[str]]],
) -> Optional[str]:
    """Return the most-conservative classification group ("A" / "B" / "C") across grouped-PR members.

    ``members`` is an iterable of ``(package_name, update_type)`` tuples. Each
    member's individual group is determined by ``resolve_member_group``, then
    the most conservative (C > B > A) wins per docs/MERGE-POLICY.md "Grouped
    Dependabot PRs".

    Returns None for an empty iterable so the caller can fall back to a
    grouped-PR-wide default (e.g., Group C for unparseable bodies).
    """
    member_list = list(members)
    if not member_list:
        return None
    groups = [resolve_member_group(pkg, t) for (pkg, t) in member_list]
    return max(groups, key=lambda g: _GROUP_RANK.get(g, _GROUP_RANK["C"]))


def parse_title(title: str) -> tuple[Optional[str], Optional[str], Optional[str]]:
    """Parse a dependabot PR title.

    Returns (package, from_version, to_version). Any may be None if parsing failed.
    For grouped bumps ("Bump the X group ..."), package is "group:<name>" and
    versions are None (the caller must inspect the body / files for individual bumps).
    """
    stripped = _CC_PREFIX_RE.sub("", title.strip())
    m = _BUMP_TITLE_RE.match(stripped)
    if m:
        return m.group("pkg"), m.group("from"), m.group("to")
    g = _GROUP_TITLE_RE.match(stripped)
    if g:
        return f"group:{g.group('group')}", None, None
    return None, None, None


def classify_update_type(from_v: Optional[str], to_v: Optional[str]) -> str:
    """Compare two version strings and return 'patch' / 'minor' / 'major' / 'unknown'.

    Strips a leading 'v' if present. Handles SemVer-ish strings (X.Y.Z, X.Y, X)
    and pre-release suffixes (1.0.0-beta.1) by comparing only the numeric prefix.
    """
    if not from_v or not to_v:
        return "unknown"

    def parts(v: str) -> list[int]:
        v = v.lstrip("v").split("-")[0].split("+")[0]  # strip prerelease/build
        out = []
        for p in v.split("."):
            try:
                out.append(int(p))
            except ValueError:
                # Non-numeric segment — treat as a hard stop (not comparable as semver)
                break
        return out

    fp = parts(from_v)
    tp = parts(to_v)
    if not fp or not tp:
        return "unknown"

    # Pad to length 3
    while len(fp) < 3:
        fp.append(0)
    while len(tp) < 3:
        tp.append(0)

    # Any downgrade (lexicographic on the version tuple) is treated as
    # major-equivalent — requires manual review per docs/MERGE-POLICY.md.
    # Catches not only major downgrades (2.x -> 1.x) but also minor (1.2 -> 1.1)
    # and patch (1.0.2 -> 1.0.1) downgrades that would otherwise be classified
    # as 'minor'/'patch' and slip through as routine Group A or B bumps.
    if tp < fp:
        return "major"
    if tp[0] > fp[0]:
        return "major"
    if tp[1] > fp[1]:
        return "minor"
    return "patch"


def detect_ecosystem(
    labels: Iterable[str],
    head_ref: str,
    files: Iterable[str] = (),
) -> str:
    """Determine ecosystem from labels, branch name, then changed files.

    File inference exists for labeled, human-authored dependency PRs whose
    branch names do not follow Dependabot's convention. If the files indicate
    more than one ecosystem, ``unknown`` is returned so callers can require
    manual evaluation instead of choosing an unrelated test surface.
    """
    label_set = {lbl.lower() for lbl in labels}
    if "nuget" in label_set:
        return "nuget"
    if "npm" in label_set or "javascript" in label_set or "npm_and_yarn" in label_set:
        return "npm"
    if "github_actions" in label_set or "github-actions" in label_set:
        return "github-actions"

    # Fallback — dependabot/<ecosystem>/...
    parts = head_ref.split("/")
    if len(parts) >= 2 and parts[0] == "dependabot":
        eco = parts[1].lower()
        if eco == "nuget":
            return "nuget"
        if eco in ("npm_and_yarn", "npm"):
            return "npm"
        if eco == "github_actions":
            return "github-actions"

    inferred: set[str] = set()
    for raw_path in files:
        path = raw_path.replace("\\", "/")
        lower_path = path.lower()
        basename = lower_path.rsplit("/", 1)[-1]

        if lower_path.startswith(".github/workflows/") or (
            lower_path.startswith(".github/actions/")
            and basename in {"action.yml", "action.yaml"}
        ):
            inferred.add("github-actions")
        if basename in _NPM_DEPENDENCY_FILES:
            inferred.add("npm")
        if (
            basename in _NUGET_DEPENDENCY_FILES
            or lower_path.endswith((".csproj", ".fsproj", ".vbproj"))
        ):
            inferred.add("nuget")

    if len(inferred) == 1:
        return next(iter(inferred))
    return "unknown"


def is_dependency_update(pr: dict) -> bool:
    """Return whether a PR is in scope for dependency-update policy."""
    labels = {(lbl.get("name") or "").lower() for lbl in (pr.get("labels") or [])}
    if "dependencies" in labels:
        return True
    author = (pr.get("author") or {}).get("login", "").lower()
    return author in DEPENDENCY_UPDATE_AUTHORS


def requires_major_evaluation(classification: Classification) -> bool:
    """Return whether an update needs major-version evidence and review.

    ``unknown`` is intentionally included. An unparseable dependency update
    must not escape the gate simply because its version could not be proven to
    be non-major.
    """
    return classification.update_type in {"major", "unknown"}


def is_tooling_package(pkg: Optional[str]) -> bool:
    if not pkg:
        return False
    p = pkg.lower()
    if p in TOOLING_PACKAGES:
        return True
    return any(p.startswith(prefix) for prefix in TOOLING_PREFIXES)


def is_auth_critical_package(pkg: Optional[str]) -> bool:
    if not pkg:
        return False
    return pkg.lower() in AUTH_CRITICAL_PACKAGES


def touches_auth_critical_path(files: Iterable[str]) -> bool:
    for f in files:
        for prefix in AUTH_CRITICAL_PATH_PREFIXES:
            if f.startswith(prefix):
                return True
    return False


def _normalise_path(raw_path: str) -> str:
    """Lower-case a repository path, use forward slashes, drop leading ``./`` and ``/``."""
    path = raw_path.replace("\\", "/").lower()
    while True:
        if path.startswith("./"):
            path = path[2:]
        elif path.startswith("/"):
            path = path[1:]
        else:
            return path


def is_actions_path(raw_path: str) -> bool:
    """True if the path is a workflow or a composite action definition.

    The same paths ``detect_ecosystem`` treats as the github-actions surface:
    anything under ``.github/workflows/``, and an ``action.yml`` or
    ``action.yaml`` at any depth under ``.github/actions/``.
    """
    path = _normalise_path(raw_path)
    if path.startswith(".github/workflows/"):
        return True
    basename = path.rsplit("/", 1)[-1]
    return path.startswith(".github/actions/") and basename in {"action.yml", "action.yaml"}


def touches_github_path(files: Iterable[str]) -> bool:
    """True if any changed file is under ``.github/`` (paths normalised as in ``is_actions_path``)."""
    return any(_normalise_path(f).startswith(".github/") for f in files)


def is_github_actions_update(
    ecosystem: str,
    files: Iterable[str],
    labels: Iterable[str] = (),
    head_ref: str = "",
) -> bool:
    """True if the PR is a GitHub Actions bump.

    Any one signal is enough, so a PR that also carries an npm or nuget label,
    or whose ``files`` list is empty, still counts:
      - the detected ecosystem is ``github-actions``;
      - a ``github-actions`` or ``github_actions`` label (any case);
      - a ``dependabot/github_actions/`` or ``dependabot/github-actions/``
        branch (any case);
      - a changed file for which ``is_actions_path`` is true. This also
        catches a PR whose ecosystem came out ``unknown`` because it mixes a
        workflow change with a manifest change.
    Other paths under ``.github/`` (for example ``dependabot.yml``) do not
    count: they do not change what Actions run.
    """
    if ecosystem == "github-actions":
        return True
    if any((label or "").lower() in _ACTIONS_LABELS for label in labels):
        return True
    if (head_ref or "").lower().startswith(_ACTIONS_BRANCH_PREFIXES):
        return True
    return any(is_actions_path(f) for f in files)


_LOCKFILE_BASENAMES = frozenset({
    "package-lock.json",
    "packages.lock.json",
    "yarn.lock",
    "pnpm-lock.yaml",
})


def is_lockfile_only(files: Iterable[str]) -> bool:
    """True if the diff only touches well-known lock files.

    Uses exact basename matching to avoid false positives like
    ``custom-package-lock.json`` or ``docs/package-lock.json.md`` slipping
    through ``str.endswith`` checks.
    """
    files = list(files)
    if not files:
        return False
    return all(f.split("/")[-1] in _LOCKFILE_BASENAMES for f in files)


def changelog_signals_breaking(body: str) -> bool:
    """Detect breaking-change markers in the PR body."""
    if not body:
        return False
    needles = ("BREAKING CHANGE", "Breaking change", "Breaking Changes", "[breaking]")
    return any(n in body for n in needles)


_NEGATIVE_BREAKING_TAIL = "## Breaking changes\n\nBreaking: no"


# The only title shape that may discount the tail: one package, plain X.Y.Z
# versions with the same X.Y, and at most one path. Matched with fullmatch().
_NUM = r"(?:0|[1-9][0-9]{0,9})"
_EXACT_PATCH_TITLE_RE = re.compile(
    r"(?:(?:build|chore|ci|deps|fix)(?:\([A-Za-z0-9_./-]+\))?: )?"
    r"[Bb]ump (?P<pkg>@?[A-Za-z0-9][A-Za-z0-9._/-]*)"
    rf" from (?P<from>(?P<base>{_NUM}\.{_NUM})\.(?P<from_patch>{_NUM}))"
    rf" to (?P<to>(?P=base)\.(?P<to_patch>{_NUM}))"
    r"(?: in /[A-Za-z0-9._/@-]+)?"
)

# Text that may describe a version update: "from X to Y", "X -> Y", a From/To
# table, or a "Bumps ..." / "Updates ..." line naming a package or version.
_MEMBER_SIGNAL_RE = re.compile(
    r"\bfrom\s+(?:version\s+)?\S+\s+to\s+(?:version\s+)?\S*[0-9]"
    r"|[0-9]`?\s*(?:->|→)\s*`?v?[0-9]"
    r"|\|\s*from\s*\|\s*to\s*\|"
    r"|^[ \t]*(?:bumps?|updates|updated)\b[^\n]*[0-9\[`@]",
    re.IGNORECASE | re.MULTILINE,
)

_HTML_TAG_RE = re.compile(r"<(/?)([A-Za-z][A-Za-z0-9-]*)(?:\s[^<>]*|/)?>")
_VOID_TAGS = frozenset({"br", "hr", "img", "input"})

# Fixed Dependabot text that looks like unsafe markup but is harmless.
_HARMLESS_MARKUP = (
    "<!-- raw HTML omitted -->",
    "`@dependabot show <dependency name> ignore conditions`",
)


def _is_unambiguous_patch_bump(title: str, notes: str) -> bool:
    """True if the title is one exact patch bump and ``notes`` names no other update.

    Any other version update in the notes counts as a contradiction, even one
    quoted from the package's own changelog.
    """
    match = _EXACT_PATCH_TITLE_RE.fullmatch(title)
    if not match or int(match.group("to_patch")) <= int(match.group("from_patch")):
        return False
    pkg = re.escape(match.group("pkg"))
    versions = re.escape(f" from {match.group('from')} to {match.group('to')}")
    statement = re.compile(
        rf"^(?:Bumps?|Updates|Updated) (?:\[{pkg}\]\([^()\s]*\)|`{pkg}`|{pkg})"
        rf"{versions}\.?[ \t]*$",
        re.MULTILINE,
    )
    return not _MEMBER_SIGNAL_RE.search(statement.sub("", notes))


def _has_ambiguous_markup(notes: str) -> bool:
    """True if markup in ``notes`` might hide or swallow the text after it.

    Not a Markdown parser: it rejects every fence and HTML comment, code spans
    that are not simple, and HTML tags that are not strictly nested and closed.
    """
    for literal in _HARMLESS_MARKUP:
        notes = notes.replace(literal, " ")
    if re.search(r"``|~~~|\\[`<]", notes):
        return True
    for line in notes.split("\n"):
        if line.count("`") % 2:
            return True  # a code span may continue on the next line
        if "<" in line and any(s in line for s in ("`", "\t", "    ")):
            return True  # the tag may be literal code
    open_tags: list[str] = []
    for tag in _HTML_TAG_RE.finditer(notes):
        name = tag.group(2).lower()
        if tag.group(1):
            if not open_tags or open_tags.pop() != name:
                return True
        elif name not in _VOID_TAGS:
            open_tags.append(name)
    if open_tags:
        return True
    # Anything left that still opens like a tag, comment or declaration.
    return re.search(r"<[A-Za-z/!?]", _HTML_TAG_RE.sub(" ", notes)) is not None


def _drop_negative_breaking_tail(title: str, body: str, labels: Iterable[str]) -> str:
    """Return ``body`` without a final, exact ``Breaking: no`` section.

    That section's heading alone would trip ``changelog_signals_breaking``.
    The body is returned unchanged if the tail differs in any way (other than
    CRLF line endings or trailing whitespace), if "breaking" appears in the
    title or anywhere else in the body, or if the PR has a ``breaking-change``
    label (both ignoring case). It is also unchanged unless the title and body
    describe one exact patch bump and no markup could hide the section.
    """
    text = body.replace("\r\n", "\n").rstrip()
    if not text.endswith(_NEGATIVE_BREAKING_TAIL):
        return body
    rest = text[:-len(_NEGATIVE_BREAKING_TAIL)]
    if rest.strip("\n") and not rest.endswith("\n\n"):
        return body  # no blank line before the heading, so it may not be one
    if "breaking" in rest.lower() or "breaking" in title.lower():
        return body
    if any((label or "").lower() == "breaking-change" for label in labels):
        return body
    if not _is_unambiguous_patch_bump(title, rest) or _has_ambiguous_markup(rest):
        return body
    return rest


def _classify_member_set(
    number: int,
    package: Optional[str],
    descriptor: str,
    members: list[tuple[str, str, str]],
    ecosystem: str,
    body: str,
    files: list[str],
) -> Classification:
    """Classify a multi-member dependabot PR (grouped or multi-package title).

    ``members`` is a non-empty list of (package, from_version, to_version)
    tuples parsed from the PR body. Each member is resolved to an individual
    group via ``resolve_member_group``; the most-conservative (C > B > A) wins
    per docs/MERGE-POLICY.md "Grouped Dependabot PRs". A trigger member is cited
    in the reason, preferring an auth-critical member in the chosen group so its
    override is surfaced. ``descriptor`` is the leading phrase of the reason
    (e.g. "grouped bump 'group:npm_and_yarn'" or "multi-package bump").

    ``body`` and ``files`` are consulted so the member-set path applies the same
    two safety guards as the single-package path: a ``BREAKING CHANGE`` marker in
    the body forces Group C, and an auth-critical-path diff (e.g. src/PPDS.Auth)
    escalates to at least Group B. Without this, a member-set PR could skip both
    guards and be treated as routine despite them (regression flagged in review
    of #1311).
    """
    # Resolve each member's update type and individual group. Null/None update
    # types are coalesced to "unknown" by resolve_member_group, which itself
    # maps "unknown" -> Group C.
    member_records = []
    for p, fv, tv in members:
        t = classify_update_type(fv, tv) or "unknown"
        g = resolve_member_group(p, t)
        member_records.append((p, fv, tv, t, g))

    chosen = max(
        (r[4] for r in member_records),
        key=lambda g: _GROUP_RANK.get(g, _GROUP_RANK["C"]),
    )

    # Pick a trigger member to cite in the reason string. Prefer a member whose
    # individual group matches the chosen group; among those, prefer an
    # auth-critical package (so its override is named explicitly per
    # MERGE-POLICY.md "Auth-Critical Packages").
    chosen_members = [r for r in member_records if r[4] == chosen]
    auth_critical_in_chosen = next(
        (r for r in chosen_members if is_auth_critical_package(r[0])),
        None,
    )
    trigger = auth_critical_in_chosen or chosen_members[0]
    trigger_type = trigger[3]

    reason = (
        f"{descriptor} — {len(members)} members; most-conservative={trigger_type} "
        f"({trigger[0]} {trigger[1]} -> {trigger[2]})"
    )
    # When the trigger is an auth-critical package, surface that explicitly so
    # the operator knows why the override applied.
    if is_auth_critical_package(trigger[0]):
        reason += (
            f"; auth-critical override "
            f"({trigger[0]} {trigger[1]} -> {trigger[2]}, {trigger[3]})"
            f" — maintainer first"
        )

    # Safety guards the single-package path also applies — a member-set PR must
    # not skip them. Take the most conservative of the member-set group and
    # these two signals: an auth-critical-path diff escalates to at least Group
    # B, and a BREAKING CHANGE marker in the body forces Group C.
    group = chosen
    if touches_auth_critical_path(files) and _GROUP_RANK[group] < _GROUP_RANK["B"]:
        group = "B"
        reason += "; escalated to Group B — diff touches auth-critical path (e.g. src/PPDS.Auth) — maintainer first"
    if changelog_signals_breaking(body):
        reason += (
            "; PR body signals BREAKING CHANGE"
            if group == "C"
            else "; escalated to Group C — PR body signals BREAKING CHANGE"
        )
        group = "C"
    return Classification(
        pr_number=number,
        group=group,
        reason=reason,
        ecosystem=ecosystem,
        update_type=trigger_type,
        package=package,
        from_version=None,
        to_version=None,
    )


def classify_pr(pr: dict) -> Classification:
    """Classify a single dependabot PR.

    `pr` is a dict shaped like the output of `gh pr view --json
    number,title,labels,headRefName,files,body`. The classifier is defensive:
    missing fields default to safe (Group C with reason "ambiguous").

    The version rules (``_classify_by_version``) choose a group first. A GitHub
    Actions bump (``is_github_actions_update``), or any PR whose diff touches
    ``.github/`` (``touches_github_path``), is then moved to Group C: the
    maintainer goes first on those, so no other property of the PR can leave it
    in Group A or B. Every other PR keeps the version rules' result. For a
    PR moved to Group C only ``group`` and ``reason`` change; ``update_type`` and
    ``ecosystem`` stay as the version rules found them, because scripts/ci/
    uses them to decide whether major-version evidence is required.
    """
    classification = _classify_by_version(pr)
    files = [f.get("path", "") for f in pr.get("files", [])]
    labels = [lbl.get("name", "") for lbl in pr.get("labels", [])]
    head_ref = pr.get("headRefName", "") or ""
    if is_github_actions_update(classification.ecosystem, files, labels, head_ref):
        why = "GitHub Actions bump"
    elif touches_github_path(files):
        why = "diff touches .github/"
    else:
        return classification
    if classification.group == "C":
        reason = f"{classification.reason}; {why} — maintainer goes first"
    else:
        reason = (
            f"{why} — maintainer goes first "
            f"(version rules alone gave Group "
            f"{classification.group}: {classification.reason})"
        )
    return replace(classification, group="C", reason=reason)


def _classify_by_version(pr: dict) -> Classification:
    """Choose a group from the package, version, body and diff alone.

    Called only by ``classify_pr``, which applies the GitHub Actions rule on
    top; do not call it directly.
    """
    number = int(pr.get("number", 0))
    title = pr.get("title", "")
    body = pr.get("body", "") or ""
    labels = [lbl.get("name", "") for lbl in pr.get("labels", [])]
    head_ref = pr.get("headRefName", "")
    files = [f.get("path", "") for f in pr.get("files", [])]

    pkg, from_v, to_v = parse_title(title)
    ecosystem = detect_ecosystem(labels, head_ref, files)
    update_type = classify_update_type(from_v, to_v)

    # Grouped bumps — apply per-member group resolution then most-conservative-wins
    # per docs/MERGE-POLICY.md "Grouped Dependabot PRs". Each member is classified
    # individually (considering package name, update type, and downgrades), then
    # the worst of (A < B < C) wins. Members are parsed from the PR body.
    if pkg and pkg.startswith("group:"):
        members = parse_group_members(body)
        if not members:
            # No member info parseable — default to Group C ("when unsure,
            # default to manual merge") for consistency with the single-PR
            # unparseable fallback further down.
            return Classification(
                pr_number=number,
                group="C",
                reason=f"grouped bump '{pkg}' — could not parse members from body, defaulting to manual review",
                ecosystem=ecosystem,
                update_type="unknown",
                package=pkg,
                from_version=None,
                to_version=None,
            )
        return _classify_member_set(
            number, pkg, f"grouped bump '{pkg}'", members, ecosystem, body, files
        )

    # Multi-package title (e.g. "Bump X and Y", no version in the title) —
    # parse_title yields no package, so a single-package classification is
    # impossible, but dependabot still enumerates each member in the body.
    # Route those members through the same per-member most-conservative-wins
    # logic as grouped PRs so auth-critical members aren't lost to the Group-C
    # "could not classify" default (real case: PR #1299 bumping two auth-critical
    # packages). A genuinely unparseable PR (no members) falls through to that
    # default below.
    if pkg is None:
        members = parse_group_members(body)
        if members:
            return _classify_member_set(
                number, None, "multi-package bump", members, ecosystem, body, files
            )

    # Hard exclusion — major bumps are always Group C, no exceptions (v1-prelaunch retro).
    if update_type == "major":
        return Classification(
            pr_number=number,
            group="C",
            reason=f"major-version bump ({from_v} -> {to_v}) — universal manual-review exclusion",
            ecosystem=ecosystem,
            update_type=update_type,
            package=pkg,
            from_version=from_v,
            to_version=to_v,
        )

    # Breaking-change markers in body — Group C even if version looks minor.
    # Only a single-package patch bump may discount an exact "Breaking: no" tail.
    checked_body = (
        _drop_negative_breaking_tail(title, body, labels)
        if update_type == "patch"
        else body
    )
    if changelog_signals_breaking(checked_body):
        return Classification(
            pr_number=number,
            group="C",
            reason="PR body signals BREAKING CHANGE — manual review",
            ecosystem=ecosystem,
            update_type=update_type,
            package=pkg,
            from_version=from_v,
            to_version=to_v,
        )

    # Touches auth-critical path — at least Group B regardless of version.
    if touches_auth_critical_path(files):
        return Classification(
            pr_number=number,
            group="B",
            reason=f"diff touches auth-critical path (e.g., src/PPDS.Auth) — maintainer first",
            ecosystem=ecosystem,
            update_type=update_type,
            package=pkg,
            from_version=from_v,
            to_version=to_v,
        )

    # Auth-critical package at any non-major version (patch OR minor) — Group B.
    # Per docs/MERGE-POLICY.md "Auth-Critical Packages": bumps to these packages
    # at any non-major version go through verify-then-merge. Major bumps already
    # returned Group C above; an "unknown" update_type falls through to the final
    # Group-C default (manual review).
    if is_auth_critical_package(pkg) and update_type in ("patch", "minor"):
        return Classification(
            pr_number=number,
            group="B",
            reason=f"auth-critical package {pkg} {update_type} bump ({from_v} -> {to_v}) — maintainer first: the area's tests and one fresh review, then the maintainer's yes",
            ecosystem=ecosystem,
            update_type=update_type,
            package=pkg,
            from_version=from_v,
            to_version=to_v,
        )

    # Tooling package at any non-major — Group A.
    if is_tooling_package(pkg):
        return Classification(
            pr_number=number,
            group="A",
            reason=f"tooling/test package {pkg} {update_type} — routine: one fresh review, then an agent merges on green",
            ecosystem=ecosystem,
            update_type=update_type,
            package=pkg,
            from_version=from_v,
            to_version=to_v,
        )

    # Lockfile-only — Group A.
    if is_lockfile_only(files):
        return Classification(
            pr_number=number,
            group="A",
            reason="lockfile-only diff — routine: one fresh review, then an agent merges on green",
            ecosystem=ecosystem,
            update_type=update_type,
            package=pkg,
            from_version=from_v,
            to_version=to_v,
        )

    # Patch on non-critical NuGet/npm — Group A.
    if update_type == "patch":
        return Classification(
            pr_number=number,
            group="A",
            reason=f"patch bump on non-critical path ({pkg} {from_v} -> {to_v}) — routine: one fresh review, then an agent merges on green",
            ecosystem=ecosystem,
            update_type=update_type,
            package=pkg,
            from_version=from_v,
            to_version=to_v,
        )

    # Minor bump on a non-tooling, non-auth-critical package — Group B.
    # User-visible runtime change deserves a local test pass.
    if update_type == "minor":
        return Classification(
            pr_number=number,
            group="B",
            reason=f"minor bump ({pkg} {from_v} -> {to_v}) — verify-then-merge for runtime change",
            ecosystem=ecosystem,
            update_type=update_type,
            package=pkg,
            from_version=from_v,
            to_version=to_v,
        )

    # Couldn't parse version — safe default is Group C with reason.
    return Classification(
        pr_number=number,
        group="C",
        reason=f"could not classify (title='{title}', ecosystem={ecosystem}, update_type={update_type}) — manual review",
        ecosystem=ecosystem,
        update_type=update_type,
        package=pkg,
        from_version=from_v,
        to_version=to_v,
    )


def _cli() -> int:
    """CLI entry point. Reads a JSON array of PRs on stdin, writes classifications on stdout."""
    try:
        data = json.load(sys.stdin)
    except json.JSONDecodeError as e:
        print(f"error: invalid JSON on stdin: {e}", file=sys.stderr)
        return 1

    if isinstance(data, dict):
        data = [data]

    results = [classify_pr(pr).to_dict() for pr in data]
    json.dump(results, sys.stdout, indent=2)
    sys.stdout.write("\n")
    return 0


if __name__ == "__main__":
    sys.exit(_cli())
