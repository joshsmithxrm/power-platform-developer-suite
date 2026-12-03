"""Guard: every test cited in the metadata-authoring spec's acceptance tables exists.

``specs/metadata-authoring.md`` records acceptance evidence as test names in the
``Test`` column of its acceptance tables (``## Acceptance Criteria`` up to the next
level-2 heading). A citation that names no real test makes a row look covered when
it is not (issue #1650). This test parses those tables and resolves each concrete
citation against the test sources under ``tests/``. It is offline and reads files
only; it does not run the cited tests and says nothing about whether they pass.

Citation grammar of a ``Test`` cell, as used by the spec:

* ```Class.Method``` names a test method of a test class. The class becomes the
  current class for the bare names that follow it.
* ```Method``` (a bare name that is not a test class) names a test method of the
  current class. The current class carries over to the next rows of the same
  table, which is how the spec cites several methods of one class.
* ```Class``` (a bare name that is a declared test class) cites the whole class.
* ```Class.Prefix_*``` or ```Class.Name_{Type}_Rest``` is a parameterized family:
  ``*`` and ``{...}`` stand for one identifier fragment. A family must match at least
  one test method; a ``{...}`` family whose criterion lists its parameters in
  ``(parameterized: A, B, ...)`` must match one test method per listed parameter.
* ```path/file.py``` or ```name.test.ts``` cites a test file; a bare file name
  must exist somewhere under ``tests/`` or ``src/``.
* Backticked text inside parentheses is an annotation (for example the method under
  test), not a citation.

A C# test method is a method declared in the body of the class (any partial file)
with an xUnit ``[...Fact...]`` or ``[...Theory...]`` attribute.
A row whose status is the positive mark must cite at least one concrete test.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from functools import lru_cache
from pathlib import Path

import pytest

REPO_ROOT = Path(__file__).resolve().parent.parent
SPEC = REPO_ROOT / "specs" / "metadata-authoring.md"
TESTS_ROOT = REPO_ROOT / "tests"
FILE_ROOTS = (REPO_ROOT / "tests", REPO_ROOT / "src")
EXCLUDED_DIRS = {"bin", "obj", "node_modules", ".vscode-test", "out", "dist"}

POSITIVE = "✅"

_ID = r"[A-Za-z_][A-Za-z0-9_]*"
_FRAGMENT = r"[A-Za-z_*{][A-Za-z0-9_*{}]*"
_CITATION = re.compile(rf"^(?P<head>{_FRAGMENT})(?:\.(?P<member>{_FRAGMENT}))?$")
_CLASS_DECL = re.compile(
    rf"^(?P<indent>[ \t]*)(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file)\s+)*"
    rf"(?:class|record)\s+(?P<name>{_ID})\b",
    re.MULTILINE,
)
_METHOD_DECL = re.compile(
    rf"^[ \t]*(?:(?:public|internal|private|protected|static|async|override|virtual|new)\s+)*"
    rf"(?:Task|ValueTask|void)(?:<[^>\n]*>)?\s+(?P<name>{_ID})\s*\(",
    re.MULTILINE,
)
_ATTRIBUTE_LINE = re.compile(r"^[ \t]*\[(?P<body>[^\n]*)\]", re.MULTILINE)
_ATTRIBUTE_CLASS = re.compile(rf"\bclass\s+(?P<name>{_ID})Attribute\s*:\s*(?:[A-Za-z_.]*\.)?(?P<base>{_ID})")
_XUNIT_TEST_ATTRIBUTES = {"Fact", "Theory", "SkippableFact", "SkippableTheory"}


# --------------------------------------------------------------------------- spec parsing


@dataclass(frozen=True)
class Citation:
    row: str
    text: str
    kind: str  # "method", "class", "family", "file", "invalid"
    cls: str | None = None
    member: str | None = None
    parameters: tuple[str, ...] = ()


@dataclass
class Row:
    row_id: str
    criterion: str
    test_cell: str
    status: str
    line: int
    citations: list[Citation] = field(default_factory=list)


def _split_cells(line: str) -> list[str]:
    cells = re.split(r"(?<!\\)\|", line.strip())
    return [c.strip() for c in cells[1:-1]]


def _strip_annotations(cell: str) -> str:
    previous = None
    while previous != cell:
        previous = cell
        cell = re.sub(r"\([^()]*\)", " ", cell)
    return cell


def acceptance_rows(text: str) -> list[Row]:
    """Return the AC rows of every acceptance table that has a ``Test`` column."""
    lines = text.splitlines()
    try:
        start = next(i for i, l in enumerate(lines) if l.strip() == "## Acceptance Criteria")
    except StopIteration as exc:  # pragma: no cover - asserted by the caller
        raise AssertionError("spec has no '## Acceptance Criteria' section") from exc
    end = next((i for i in range(start + 1, len(lines)) if lines[i].startswith("## ")), len(lines))

    rows: list[Row] = []
    test_col = status_col = None
    known = _known_classes()
    current_class: str | None = None
    for index in range(start + 1, end):
        line = lines[index]
        if not line.lstrip().startswith("|"):
            test_col = status_col = None
            current_class = None
            continue
        cells = _split_cells(line)
        if test_col is None:
            if "Test" in cells and "Status" in cells:
                test_col, status_col = cells.index("Test"), cells.index("Status")
            else:
                test_col = status_col = -1  # a table without a Test column
            continue
        if test_col < 0 or not re.match(r"^AC-\d+$", cells[0] if cells else ""):
            continue
        row = Row(cells[0], cells[1], cells[test_col], cells[status_col], index + 1)
        row.citations, current_class = parse_citations(row, current_class, known)
        rows.append(row)
    return rows


def parse_citations(
    row: Row, current_class: str | None, known_classes: frozenset[str]
) -> tuple[list[Citation], str | None]:
    params_match = re.search(r"\(parameterized:\s*([^)]*)\)", row.criterion)
    parameters = tuple(p.strip() for p in params_match.group(1).split(",")) if params_match else ()
    citations: list[Citation] = []
    for span in re.findall(r"`([^`]+)`", _strip_annotations(row.test_cell)):
        span = span.strip()
        if "/" in span or re.search(r"\.(py|ts|cs)$", span):
            citations.append(Citation(row.row_id, span, "file"))
            continue
        match = _CITATION.match(span)
        if not match:
            citations.append(Citation(row.row_id, span, "invalid"))
            continue
        head, member = match.group("head"), match.group("member")
        if member is None and head in known_classes:
            current_class = head
            citations.append(Citation(row.row_id, span, "class", cls=head))
            continue
        if member is None:
            cls, member = current_class, head
        else:
            cls = current_class = head
        family = "*" in member or "{" in member
        citations.append(
            Citation(
                row.row_id,
                span,
                "family" if family else "method",
                cls=cls,
                member=member,
                parameters=parameters if "{" in member else (),
            )
        )
    return citations, current_class


# --------------------------------------------------------------------------- source index


def _source_files(suffix: str, roots=(TESTS_ROOT,)):
    for root in roots:
        for path in root.rglob(f"*{suffix}"):
            if not EXCLUDED_DIRS.intersection(path.relative_to(root).parts):
                yield path


@lru_cache(maxsize=1)
def _class_bodies() -> dict[str, tuple[str, ...]]:
    """Map each test-source class name to the text of its body (one per partial file)."""
    bodies: dict[str, list[str]] = {}
    for path in _source_files(".cs"):
        text = path.read_text(encoding="utf-8", errors="replace")
        lines = text.splitlines()
        for decl in _CLASS_DECL.finditer(text):
            indent = decl.group("indent")
            first = text.count("\n", 0, decl.start())
            closing = f"{indent}}}"
            last = next(
                (i for i in range(first + 1, len(lines)) if lines[i].rstrip() == closing),
                len(lines) - 1,
            )
            bodies.setdefault(decl.group("name"), []).append("\n".join(lines[first : last + 1]))
    return {name: tuple(parts) for name, parts in bodies.items()}


@lru_cache(maxsize=1)
def _known_classes() -> frozenset[str]:
    return frozenset(_class_bodies())


@lru_cache(maxsize=1)
def _test_attribute_names() -> frozenset[str]:
    """xUnit Fact/Theory plus every attribute class in tests/ that derives from one of them."""
    derived: dict[str, str] = {}
    for path in _source_files(".cs"):
        for match in _ATTRIBUTE_CLASS.finditer(path.read_text(encoding="utf-8", errors="replace")):
            derived[match.group("name")] = match.group("base").removesuffix("Attribute")
    names = set(_XUNIT_TEST_ATTRIBUTES)
    changed = True
    while changed:
        changed = False
        for name, base in derived.items():
            if base in names and name not in names:
                names.add(name)
                changed = True
    return frozenset(names)


def _is_test_attribute(body: str, names: frozenset[str]) -> bool:
    without_arguments = re.sub(r"\([^()]*\)", "", body)
    return any(
        part.strip().split(".")[-1].removesuffix("Attribute") in names for part in without_arguments.split(",")
    )


def _test_methods_in(body: str, names: frozenset[str] | None = None) -> set[str]:
    names = _test_attribute_names() if names is None else names
    attributes = [m.start() for m in _ATTRIBUTE_LINE.finditer(body) if _is_test_attribute(m.group("body"), names)]
    methods = list(_METHOD_DECL.finditer(body))
    found: set[str] = set()
    previous_end = 0
    for method in methods:
        if any(previous_end <= a < method.start() for a in attributes):
            found.add(method.group("name"))
        previous_end = method.end()
    return found


@lru_cache(maxsize=None)
def class_test_methods(cls: str) -> frozenset[str]:
    return frozenset().union(*(_test_methods_in(b) for b in _class_bodies().get(cls, ())))


def _family_regex(member: str) -> re.Pattern[str]:
    pattern = "".join(
        r"[A-Za-z0-9]+" if part.startswith("{") else r"[A-Za-z0-9_]*" if part == "*" else re.escape(part)
        for part in re.split(r"(\{[^}]*\}|\*)", member)
        if part
    )
    return re.compile(rf"^{pattern}$")


def resolve(citation: Citation, row_methods: frozenset[tuple[str, str]] = frozenset()) -> str | None:
    """Return None when the citation resolves, otherwise the reason it does not.

    ``row_methods`` are the (class, method) pairs cited explicitly in the same row; a
    parameter of a ``{...}`` family may be covered by one of them named ``<Parameter>_...``.
    """
    if citation.kind == "invalid":
        return "not a recognisable test citation"
    if citation.kind == "file":
        if "/" in citation.text:
            return None if (REPO_ROOT / citation.text).is_file() else "file not found"
        name = citation.text
        hits = any(True for root in FILE_ROOTS for _ in _source_files(name, (root,)) if _.name == name)
        return None if hits else "file not found under tests/ or src/"
    if citation.cls is None:
        return "bare method name with no class cited before it"
    if citation.cls not in _class_bodies():
        return f"class {citation.cls} is not declared in tests/"
    if citation.kind == "class":
        return None if class_test_methods(citation.cls) else f"class {citation.cls} declares no test methods"
    methods = class_test_methods(citation.cls)
    if citation.kind == "method":
        return None if citation.member in methods else f"no test method {citation.cls}.{citation.member}"
    regex = _family_regex(citation.member)
    matches = sorted(m for m in methods if regex.match(m))
    if not matches:
        return f"no test method of {citation.cls} matches the family {citation.member}"
    if citation.parameters:
        missing = [
            p
            for p in citation.parameters
            if re.sub(r"\{[^}]*\}", p, citation.member) not in methods
            and not any(c == citation.cls and m.startswith(f"{p}_") and m in methods for c, m in row_methods)
        ]
        if missing:
            return f"family {citation.cls}.{citation.member} has no test for: {', '.join(missing)}"
    return None


def unresolved(rows: list[Row]) -> list[str]:
    problems: list[str] = []
    for row in rows:
        concrete = [c for c in row.citations if c.kind != "invalid"]
        if POSITIVE in row.status and not concrete:
            problems.append(f"{row.row_id} (line {row.line}): marked passed but cites no test")
        row_methods = frozenset((c.cls, c.member) for c in row.citations if c.kind == "method" and c.cls)
        for citation in row.citations:
            reason = resolve(citation, row_methods)
            if reason:
                problems.append(f"{row.row_id} (line {row.line}): `{citation.text}`: {reason}")
    return problems


# --------------------------------------------------------------------------- tests


def _real_rows() -> list[Row]:
    return acceptance_rows(SPEC.read_text(encoding="utf-8"))


def test_spec_acceptance_tables_are_found():
    rows = _real_rows()
    ids = [r.row_id for r in rows]
    assert "AC-01" in ids and "AC-148" in ids
    assert len(ids) >= 140 and len(set(ids)) == len(ids)
    assert sum(len(r.citations) for r in rows) > 400


def test_every_cited_test_resolves():
    problems = unresolved(_real_rows())
    assert not problems, "Unresolved acceptance-test citations:\n" + "\n".join(problems)


def _table(*rows: str) -> str:
    return "\n".join(
        ["# Spec", "", "## Acceptance Criteria", "", "| ID | Criterion | Test | Status |", "|----|----|----|----|"]
        + list(rows)
        + ["", "## Core Types", ""]
    )


def test_positive_control_resolves_real_citations():
    text = _table(
        "| AC-01 | rename | `RegisterDataverseServicesTests.RegisterDataverseServices_RegistersIMetadataQueryService` | ✅ |",
        "| AC-02 | bare names carry the class | `MetadataAuthoringServiceTests.CreateTableAsync_DryRun_DoesNotCallSdk`, "
        "`CreateTableAsync_ValidRequest_CallsSdkAndReturnsResult` (`CreateTableAsync`) | ✅ |",
        "| AC-03 | a whole class | `OptionValueDeriverTests` | ✅ |",
        "| AC-04 | a file | `tests/test_metadata_canonical_nouns.py` | ✅ |",
    )
    rows = acceptance_rows(text)
    assert [len(r.citations) for r in rows] == [1, 2, 1, 1]
    assert rows[1].citations[1].cls == "MetadataAuthoringServiceTests"
    assert unresolved(rows) == []


def test_parameterized_family_control():
    family = "`CreateColumnTypeTests.{Type}_Creates{Type}AttributeMetadata`"
    good = _table(
        f"| AC-01 | types (parameterized: String, Memo, Boolean) | {family} | ✅ |",
        # Choice has a differently named test; an explicit sibling citation in the row covers it.
        f"| AC-02 | types (parameterized: String, Choice) | {family}, "
        "`Choice_WithLocalOptions_CreatesPicklistAttributeMetadata` | ✅ |",
        "| AC-03 | wildcard | `MetadataAttributeOptionParseTests.ParseOptionSpecs_*` | ✅ |",
    )
    assert unresolved(acceptance_rows(good)) == []

    missing_parameter = _table(f"| AC-01 | types (parameterized: String, Choice, NoSuchType) | {family} | ✅ |")
    problems = unresolved(acceptance_rows(missing_parameter))
    assert len(problems) == 1, problems
    assert problems[0].endswith("has no test for: Choice, NoSuchType")

    empty_family = _table("| AC-01 | wildcard | `MetadataAttributeOptionParseTests.NoSuchPrefix_*` | ✅ |")
    assert len(unresolved(acceptance_rows(empty_family))) == 1


def test_negative_control_detects_nonexistent_citations(tmp_path):
    spec = tmp_path / "metadata-authoring.md"
    spec.write_text(
        _table(
            "| AC-01 | a fake method | `MetadataAuthoringServiceTests.ThisTestDoesNotExist_Anywhere` | ✅ |",
            "| AC-02 | a fake class | `NoSuchCitationGuardTests.Anything` | ✅ |",
            "| AC-03 | a fake bare name | `MetadataAuthoringServiceTests.CreateTableAsync_DryRun_DoesNotCallSdk`, "
            "`AlsoDoesNotExist_Anywhere` | ✅ |",
            "| AC-04 | a fake file | `tests/test_no_such_citation_file.py` | ✅ |",
            "| AC-05 | passed without a test | — | ✅ |",
            "| AC-06 | outstanding row without a test is fine | — | ❌ |",
        ),
        encoding="utf-8",
    )
    problems = unresolved(acceptance_rows(spec.read_text(encoding="utf-8")))
    flagged = sorted({p.split(" ", 1)[0] for p in problems})
    assert flagged == ["AC-01", "AC-02", "AC-03", "AC-04", "AC-05"], problems
    assert any("AlsoDoesNotExist_Anywhere" in p for p in problems)
    assert not any("CreateTableAsync_DryRun_DoesNotCallSdk" in p for p in problems)


def test_only_methods_with_a_test_attribute_are_tests():
    body = (
        "public class Example\n{\n    [Fact]\n    public void Real_Test() { }\n\n"
        "    [Theory]\n    [InlineData(\"Fact\")]\n    [Trait(\"AC\", \"AC-01\")]\n"
        "    public async Task Real_Theory(string s) { }\n\n"
        "    [CliE2EWithSolution]\n    public async Task Custom_Attribute_Test() { }\n\n"
        "    [Trait(\"Fact\", \"Theory\")]\n    public void Not_A_Test() { }\n\n"
        "    private static Task Helper_Method() => Task.CompletedTask;\n}\n"
    )
    assert _test_methods_in(body) == {"Real_Test", "Real_Theory", "Custom_Attribute_Test"}
    assert "CliE2EWithSolution" in _test_attribute_names()


@pytest.mark.parametrize("cell", ["`Some thing with spaces`", "`--option`"])
def test_unrecognisable_spans_in_the_test_column_are_reported(cell):
    rows = acceptance_rows(_table(f"| AC-01 | odd | {cell} | ❌ |"))
    assert unresolved(rows) and "not a recognisable" in unresolved(rows)[0]
