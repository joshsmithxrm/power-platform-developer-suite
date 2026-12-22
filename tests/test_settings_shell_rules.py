"""The checked-in Claude Code settings hold only what protects the project.

`.claude/settings.json` applies to everyone who opens this repository in
Claude Code, so it carries no hooks, grants no tool permissions and holds
only the rules that protect PPDS itself: no publishing, no table truncation,
and a question before a release or a tag is deleted or moved. Personal
preferences (network tools, force pushes, rebases and so on) belong in each
person's own settings.

Sessions issue commands through the Bash tool or the PowerShell tool. Every
deny and ask rule must exist for both, with the same command text.

What these tests prove: the text of `.claude/settings.json`. What they do
not prove: that Claude Code enforces a rule for the PowerShell tool. No
automated test here can observe the app's enforcement.
"""
from __future__ import annotations

import json
import re
from pathlib import Path

import pytest

SETTINGS = Path(__file__).resolve().parent.parent / ".claude" / "settings.json"
SHELL_TOOLS = ("Bash", "PowerShell")
_RULE_RE = re.compile(r"^(?P<tool>[A-Za-z]+)\((?P<body>.*)\)$", re.DOTALL)


def _settings() -> dict:
    return json.loads(SETTINGS.read_text(encoding="utf-8"))


def _command_text(body: str) -> str:
    """The command a rule names, without its trailing wildcard (`:*` or ` *`)."""
    for suffix in (":*", " *"):
        if body.endswith(suffix):
            return body[: -len(suffix)]
    return body


def unmirrored(rules: list) -> list:
    """Shell rules that exist for one shell tool only, as (tool, rule) pairs."""
    by_text = {}
    out = []
    for rule in rules:
        m = _RULE_RE.match(rule)
        if not m or m.group("tool") not in SHELL_TOOLS:
            continue
        by_text.setdefault(_command_text(m.group("body")), {})[m.group("tool")] = rule
    for text, tools in by_text.items():
        for tool in SHELL_TOOLS:
            if tool not in tools:
                out.append((tool, text))
    return out


def _forms(rules: list) -> dict:
    """Rule suffix forms per tool, e.g. {"Bash": {":*"}, "PowerShell": {":*"}}."""
    out = {}
    for rule in rules:
        m = _RULE_RE.match(rule)
        if m and m.group("tool") in SHELL_TOOLS:
            body = m.group("body")
            suffix = ":*" if body.endswith(":*") else " *" if body.endswith(" *") else ""
            out.setdefault(m.group("tool"), set()).add(suffix)
    return out


@pytest.mark.parametrize("section", ["deny", "ask"])
def test_every_rule_exists_for_both_shell_tools(section):
    rules = _settings()["permissions"][section]
    missing = unmirrored(rules)
    assert not missing, f"permissions.{section}: rules missing for {missing}"


@pytest.mark.parametrize("section", ["deny", "ask"])
def test_one_suffix_form_per_tool(section):
    """Every rule for a tool uses one suffix form (`:*` or ` *`; the checked-in
    rules use `:*` for both tools). Whether Claude Code enforces that form is
    not tested here."""
    forms = _forms(_settings()["permissions"][section])
    for tool in SHELL_TOOLS:
        assert len(forms.get(tool, set())) == 1, f"{section}: mixed rule forms for {tool}: {forms}"


def test_a_rule_added_for_one_tool_only_is_caught():
    rules = ["Bash(npm publish:*)", "PowerShell(npm publish *)", "Bash(git tag -d:*)"]
    assert unmirrored(rules) == [("PowerShell", "git tag -d")]
    assert unmirrored(["PowerShell(npm publish *)"]) == [("Bash", "npm publish")]


def test_the_settings_hold_only_permissions():
    """No hooks, no `safety` block, nothing else: a contributor's session runs
    no project script before a tool call. PPDS refuses Dataverse writes during
    a shakedown itself (#2303), and the PPDS.Plugins key is public on purpose
    (docs/maintainers/RELEASE.md, "Strong-Name Keys")."""
    assert set(_settings()) == {"permissions"}
    assert set(_settings()["permissions"]) == {"allow", "deny", "ask"}


def test_project_grants_no_tool_permissions():
    assert _settings()["permissions"]["allow"] == []


# Only what protects the project. Keep both forms of each rule under review
# together. Everything else that used to be here (network tools, force pushes,
# `git reset --hard`, `git clean`, rebases, `gh repo`) is a personal
# preference and lives in each person's own settings.
EXPECTED_DENY_COMMANDS = [
    "dotnet nuget push",
    "npm publish",
    "Publish-Module",
    "ppds data truncate",
]
EXPECTED_ASK_COMMANDS = [
    "git tag -d",
    "git tag -fa",
    "gh release create",
]


def _both_forms(commands: list) -> list:
    return [f"{tool}({text}:*)" for text in commands for tool in SHELL_TOOLS]


@pytest.mark.parametrize("kind,commands", [("deny", EXPECTED_DENY_COMMANDS), ("ask", EXPECTED_ASK_COMMANDS)])
def test_deny_and_ask_rules_are_pinned_in_both_forms(kind, commands):
    assert sorted(_settings()["permissions"][kind]) == sorted(_both_forms(commands))


@pytest.mark.parametrize("change", [
    ("allow", "add", "Bash(git status:*)"),
    ("allow", "add", "Bash(git:*)"),
    ("allow", "add", "PowerShell(git status:*)"),
    ("allow", "add", "WebSearch"),
    ("deny", "add", "Bash(curl:*)"),
    ("deny", "remove-both", "npm publish"),
    ("ask", "remove-both", "gh release create"),
])
def test_the_pins_catch_a_change(change):
    """Each kind of change makes a pinned comparison fail."""
    kind, action, item = change
    perms = json.loads(json.dumps(_settings()["permissions"]))
    if action == "add":
        perms[kind].append(item)
    else:
        perms[kind] = [r for r in perms[kind] if f"({item}:" not in r]
    expected = {"allow": [], "deny": sorted(_both_forms(EXPECTED_DENY_COMMANDS)),
                "ask": sorted(_both_forms(EXPECTED_ASK_COMMANDS))}
    assert sorted(perms[kind]) != expected[kind]
