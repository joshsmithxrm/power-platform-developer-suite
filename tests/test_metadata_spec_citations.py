"""Guard: every test cited in the metadata-authoring spec's acceptance tables exists.

``specs/metadata-authoring.md`` records acceptance evidence as test names in the
``Test`` column of its acceptance tables (``## Acceptance Criteria`` up to the next
level-2 heading). A citation that names no real test makes a row look covered when
it is not (issue #1650). This test parses those tables and resolves each concrete
citation against the test sources under ``tests/``. It is offline and reads files
only. "Resolves" means the cited test is declared; this guard never runs the cited
tests and says nothing about whether they pass. It does separate tests that CI runs
from live tests that it does not (see "Live tests" below).

Tables and rows (nothing in the acceptance section is skipped silently):

* A table whose header has one ``Test`` and one ``Status`` column is an acceptance
  table. Every body row of it must have an ID of the exact form ``AC-<number>`` and
  as many cells as the header; anything else fails.
* A table without those columns is ignored only when none of its rows looks like an
  acceptance row (``AC-<n>`` in its first cell, in any spelling); otherwise it fails.
* The recognised row IDs must equal the IDs found by an independent scan of every
  table line of the section, and must be ``AC-01`` to the last ID except the numbers
  this spec never used (``UNUSED_AC_NUMBERS``).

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
* Annotation: a backticked span inside parentheses is not a citation only when it
  cannot be one: it is not a file, has no ``.``, ``_``, ``*`` or ``{``, is not a
  declared test class and does not end in ``Test``/``Tests`` (for example the method
  under test, ```CreateTableAsync```, or a command, ```entity delete```). Any other
  backticked span in parentheses is resolved like a citation.
* Text outside backticks must not look like a citation: a dotted name with a
  ``_``/``*``/``{`` part, a test-class head or a ``.py``/``.ts``/``.cs`` ending, a
  mixed-case name containing ``_``, or a CamelCase word ending in ``Test``/``Tests``
  fails as an unbackticked citation.

Binding a class name to one test class: a C# test class is identified by its test
project (the first folder under ``tests/``), namespace and name; partial files of one
class merge. A name declared once binds to that class. A name declared more than
once binds to the single declaration in a test project of the spec's own code scope:
the projects named by ``src/<Project>/`` links on the spec's ``**Code:**`` line,
matching ``<Project>`` or ``<Project>.*``. If no single declaration qualifies, every
citation of that name fails as ambiguous.

A C# test method is a method declared in the body of the class (any partial file)
with an xUnit ``[...Fact...]`` or ``[...Theory...]`` attribute.

Live tests: a test whose method or class (or a base class) carries
``[Trait("Category", "Integration")]`` is a live test, which CI excludes. A citation
of one must have the word ``live`` before it in its cell, and a row whose status is
the positive mark must cite at least one test or test file that is not live. Every
row marked passed must cite at least one concrete test.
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
# AC numbers the spec has never used. The recognised rows must be AC-01 to the last ID
# without these, so a row that disappears or is skipped is noticed.
UNUSED_AC_NUMBERS = frozenset({85, 86, 92})
LAST_AC_AT_LEAST = 148

_ID = r"[A-Za-z_][A-Za-z0-9_]*"
_FRAGMENT = r"[A-Za-z_*{][A-Za-z0-9_*{}]*"
_CITATION = re.compile(rf"^(?P<head>{_FRAGMENT})(?:\.(?P<member>{_FRAGMENT}))?$")
_CLASS_DECL = re.compile(
    rf"^(?P<indent>[ \t]*)(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file)\s+)*"
    rf"(?:class|record)\s+(?P<name>{_ID})\b(?P<rest>[^\n]*)",
    re.MULTILINE,
)
_NAMESPACE = re.compile(r"^[ \t]*namespace\s+(?P<name>[A-Za-z0-9_.]+)", re.MULTILINE)
_METHOD_DECL = re.compile(
    rf"^[ \t]*(?:(?:public|internal|private|protected|static|async|override|virtual|new)\s+)*"
    rf"(?:Task|ValueTask|void)(?:<[^>\n]*>)?\s+(?P<name>{_ID})\s*\(",
    re.MULTILINE,
)
_ATTRIBUTE_LINE = re.compile(r"^[ \t]*\[(?P<body>[^\n]*)\]", re.MULTILINE)
_ATTRIBUTE_CLASS = re.compile(rf"\bclass\s+(?P<name>{_ID})Attribute\s*:\s*(?:[A-Za-z_.]*\.)?(?P<base>{_ID})")
_XUNIT_TEST_ATTRIBUTES = {"Fact", "Theory", "SkippableFact", "SkippableTheory"}
_INTEGRATION_TRAIT = re.compile(r'\bTrait\s*\(\s*"Category"\s*,\s*"Integration"\s*\)')

_AC_LIKE = re.compile(r"\bAC\s*-?\s*\d+", re.IGNORECASE)
_AC_ID = re.compile(r"^AC-(?P<number>\d+)$")
_SEPARATOR_CELL = re.compile(r"^:?-+:?$")
_CODE_LINE = re.compile(r"^\*\*Code:\*\*(?P<links>.*)$", re.MULTILINE)
_CODE_PROJECT = re.compile(r"\bsrc/(?P<project>[A-Za-z0-9_.]+)/")
_LIVE_WORD = re.compile(r"\blive\b", re.IGNORECASE)

_LOOSE_DOTTED = re.compile(r"(?<![\w.])[A-Za-z_*{][\w*{}]*(?:\.[A-Za-z_*{][\w*{}]*)+")
_LOOSE_METHOD = re.compile(r"(?<![\w.])(?=\w*[a-z])(?=\w*[A-Z])[A-Za-z][A-Za-z0-9]*_\w+")
_LOOSE_CLASS = re.compile(r"(?<![\w.])[A-Z][A-Za-z0-9]*[a-z0-9]Tests?\b")


# --------------------------------------------------------------------------- spec parsing


@dataclass(frozen=True)
class Citation:
    row: str
    text: str
    kind: str  # "method", "class", "family", "file", "invalid"
    cls: str | None = None
    member: str | None = None
    parameters: tuple[str, ...] = ()
    pos: int = 0  # offset of the citation in its Test cell


@dataclass
class Row:
    row_id: str
    criterion: str
    test_cell: str
    status: str
    line: int
    citations: list[Citation] = field(default_factory=list)
    loose: list[str] = field(default_factory=list)


def _split_cells(line: str) -> list[str]:
    cells = re.split(r"(?<!\\)\|", line.strip())
    return [c.strip() for c in cells[1:-1]]


def _mask_backticks(cell: str) -> tuple[str, list[re.Match[str]]]:
    """Return the cell with every backticked span blanked, and the spans."""
    spans = list(re.finditer(r"`([^`]+)`", cell))
    masked = list(cell)
    for span in spans:
        masked[span.start() : span.end()] = " " * (span.end() - span.start())
    return "".join(masked), spans


def _paren_depth(masked: str) -> list[int]:
    """Depth of unclosed parentheses before each offset (backticked text already blanked)."""
    depth, result = 0, []
    for char in masked:
        result.append(depth)
        if char == "(":
            depth += 1
        elif char == ")":
            depth = max(0, depth - 1)
    return result


def _ends_like_test_class(name: str) -> bool:
    return name.endswith(("Test", "Tests"))


def _looks_like_citation(span: str, known_classes: frozenset[str]) -> bool:
    if "/" in span or re.search(r"\.(py|ts|cs)$", span):
        return True
    match = _CITATION.match(span)
    if not match:
        return False
    head, member = match.group("head"), match.group("member")
    return (
        member is not None
        or head in known_classes
        or bool(re.search(r"[_*{]", head))
        or _ends_like_test_class(head)
    )


def loose_citations(cell: str, known_classes: frozenset[str]) -> list[str]:
    """Identifier-like test names written outside backticks in a Test cell."""
    masked, _ = _mask_backticks(cell)
    found: list[str] = []
    for match in _LOOSE_DOTTED.finditer(masked):
        parts = match.group(0).split(".")
        if (
            any(re.search(r"[_*{]", p) for p in parts)
            or parts[0] in known_classes
            or _ends_like_test_class(parts[0])
            or parts[-1] in ("py", "ts", "cs")
        ):
            found.append(match.group(0))
    dotted = " ".join(found)
    for pattern in (_LOOSE_METHOD, _LOOSE_CLASS):
        for match in pattern.finditer(masked):
            if match.group(0) not in dotted:
                found.append(match.group(0))
    for name in re.findall(rf"(?<![\w.]){_ID}(?![\w.])", masked):
        if name in known_classes and name not in found and name not in dotted:
            found.append(name)
    return found


def _acceptance_bounds(lines: list[str]) -> tuple[int, int]:
    try:
        start = next(i for i, l in enumerate(lines) if l.strip() == "## Acceptance Criteria")
    except StopIteration as exc:
        raise AssertionError("spec has no '## Acceptance Criteria' section") from exc
    end = next((i for i in range(start + 1, len(lines)) if lines[i].startswith("## ")), len(lines))
    return start, end


def _tables(lines: list[str], start: int, end: int) -> list[list[tuple[int, str]]]:
    tables: list[list[tuple[int, str]]] = []
    current: list[tuple[int, str]] = []
    for index in range(start + 1, end):
        if lines[index].lstrip().startswith("|"):
            current.append((index + 1, lines[index]))
        elif current:
            tables.append(current)
            current = []
    if current:
        tables.append(current)
    return tables


def _is_separator(cells: list[str]) -> bool:
    return bool(cells) and all(_SEPARATOR_CELL.match(c) for c in cells)


def parse_acceptance(text: str) -> tuple[list[Row], list[str]]:
    """Return the AC rows of the acceptance tables and every structural problem found."""
    lines = text.splitlines()
    start, end = _acceptance_bounds(lines)
    known = _known_classes()
    rows: list[Row] = []
    problems: list[str] = []
    for table in _tables(lines, start, end):
        (header_line, header), body = table[0], table[1:]
        header_cells = _split_cells(header)
        body = [(n, l, _split_cells(l)) for n, l in body]
        body = [(n, l, cells) for n, l, cells in body if not _is_separator(cells)]
        ac_like = [cells[0] for _, _, cells in body if cells and _AC_LIKE.search(cells[0])]
        if header_cells.count("Test") != 1 or header_cells.count("Status") != 1:
            if ac_like:
                problems.append(
                    f"line {header_line}: table with acceptance rows ({', '.join(ac_like[:3])}"
                    f"{', ...' if len(ac_like) > 3 else ''}) has no single `Test` and `Status` column in its header "
                    f"`{header.strip()}`; its rows would not be checked"
                )
            continue
        test_col, status_col = header_cells.index("Test"), header_cells.index("Status")
        current_class: str | None = None
        for number, _, cells in body:
            if len(cells) != len(header_cells):
                problems.append(
                    f"line {number}: row has {len(cells)} cells but its table header has {len(header_cells)}"
                )
                continue
            if not _AC_ID.match(cells[0]):
                problems.append(f"line {number}: row ID `{cells[0]}` is not of the form AC-<number>")
                continue
            row = Row(cells[0], cells[1], cells[test_col], cells[status_col], number)
            row.citations, current_class = parse_citations(row, current_class, known)
            row.loose = loose_citations(row.test_cell, known)
            rows.append(row)
    return rows, problems


def acceptance_rows(text: str) -> list[Row]:
    """Return the AC rows of every recognised acceptance table."""
    return parse_acceptance(text)[0]


def scanned_ac_numbers(text: str) -> list[int]:
    """AC numbers in the first cell of every table line of the acceptance section."""
    lines = text.splitlines()
    start, end = _acceptance_bounds(lines)
    numbers: list[int] = []
    for table in _tables(lines, start, end):
        for _, line in table:
            cells = _split_cells(line)
            match = _AC_LIKE.search(cells[0]) if cells else None
            if match:
                numbers.append(int(re.sub(r"\D", "", match.group(0))))
    return numbers


def code_scope(text: str) -> frozenset[str]:
    """Source projects named on the spec's ``**Code:**`` line."""
    match = _CODE_LINE.search(text)
    return frozenset(_CODE_PROJECT.findall(match.group("links"))) if match else frozenset()


def parse_citations(
    row: Row, current_class: str | None, known_classes: frozenset[str]
) -> tuple[list[Citation], str | None]:
    params_match = re.search(r"\(parameterized:\s*([^)]*)\)", row.criterion)
    parameters = tuple(p.strip() for p in params_match.group(1).split(",")) if params_match else ()
    masked, spans = _mask_backticks(row.test_cell)
    depth = _paren_depth(masked)
    citations: list[Citation] = []
    for found in spans:
        span = found.group(1).strip()
        pos = found.start()
        if depth[pos] and not _looks_like_citation(span, known_classes):
            continue  # an annotation, such as the method under test
        if "/" in span or re.search(r"\.(py|ts|cs)$", span):
            citations.append(Citation(row.row_id, span, "file", pos=pos))
            continue
        match = _CITATION.match(span)
        if not match:
            citations.append(Citation(row.row_id, span, "invalid", pos=pos))
            continue
        head, member = match.group("head"), match.group("member")
        if member is None and head in known_classes:
            current_class = head
            citations.append(Citation(row.row_id, span, "class", cls=head, pos=pos))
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
                pos=pos,
            )
        )
    return citations, current_class


# --------------------------------------------------------------------------- source index


@dataclass(frozen=True, order=True)
class Decl:
    project: str
    namespace: str
    name: str

    def label(self) -> str:
        return f"{self.project}:{self.namespace + '.' if self.namespace else ''}{self.name}"


@dataclass
class _DeclInfo:
    bodies: list[str] = field(default_factory=list)
    integration: bool = False
    bases: set[str] = field(default_factory=set)


def _source_files(suffix: str, roots=(TESTS_ROOT,)):
    for root in roots:
        for path in root.rglob(f"*{suffix}"):
            if not EXCLUDED_DIRS.intersection(path.relative_to(root).parts):
                yield path


def _base_name(rest: str) -> str | None:
    previous = None
    while previous != rest:
        previous = rest
        rest = re.sub(r"<[^<>]*>", "", rest)
        rest = re.sub(r"\([^()]*\)", "", rest)
    match = re.match(r"\s*:\s*(?:[A-Za-z_][A-Za-z0-9_]*\.)*(?P<base>[A-Za-z_][A-Za-z0-9_]*)", rest)
    return match.group("base") if match else None


@lru_cache(maxsize=1)
def _index() -> dict[Decl, _DeclInfo]:
    """Every class declared under tests/, keyed by project, namespace and name (partials merged)."""
    index: dict[Decl, _DeclInfo] = {}
    for path in _source_files(".cs"):
        text = path.read_text(encoding="utf-8", errors="replace")
        lines = text.splitlines()
        project = path.relative_to(TESTS_ROOT).parts[0]
        namespace_match = _NAMESPACE.search(text)
        namespace = namespace_match.group("name") if namespace_match else ""
        for decl in _CLASS_DECL.finditer(text):
            indent = decl.group("indent")
            first = text.count("\n", 0, decl.start())
            closing = f"{indent}}}"
            last = next(
                (i for i in range(first + 1, len(lines)) if lines[i].rstrip() == closing),
                len(lines) - 1,
            )
            info = index.setdefault(Decl(project, namespace, decl.group("name")), _DeclInfo())
            info.bodies.append("\n".join(lines[first : last + 1]))
            above = first - 1
            while above >= 0 and lines[above].strip().startswith("["):
                if _INTEGRATION_TRAIT.search(lines[above]):
                    info.integration = True
                above -= 1
            base = _base_name(decl.group("rest"))
            if base:
                info.bases.add(base)
    return index


@lru_cache(maxsize=1)
def _decls_named() -> dict[str, tuple[Decl, ...]]:
    named: dict[str, list[Decl]] = {}
    for decl in _index():
        named.setdefault(decl.name, []).append(decl)
    return {name: tuple(sorted(decls)) for name, decls in named.items()}


@lru_cache(maxsize=1)
def _known_classes() -> frozenset[str]:
    return frozenset(_decls_named())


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


def _scan_methods(body: str, names: frozenset[str] | None = None) -> dict[str, bool]:
    """Test methods of a class body, each mapped to whether it carries the Integration trait."""
    names = _test_attribute_names() if names is None else names
    attributes = list(_ATTRIBUTE_LINE.finditer(body))
    found: dict[str, bool] = {}
    previous_end = 0
    for method in _METHOD_DECL.finditer(body):
        own = [a for a in attributes if previous_end <= a.start() < method.start()]
        if any(_is_test_attribute(a.group("body"), names) for a in own):
            live = any(_INTEGRATION_TRAIT.search(a.group(0)) for a in own)
            found[method.group("name")] = found.get(method.group("name"), False) or live
        previous_end = method.end()
    return found


def _test_methods_in(body: str, names: frozenset[str] | None = None) -> set[str]:
    return set(_scan_methods(body, names))


@lru_cache(maxsize=None)
def decl_methods(decl: Decl) -> dict[str, bool]:
    methods: dict[str, bool] = {}
    for body in _index()[decl].bodies:
        for name, live in _scan_methods(body).items():
            methods[name] = methods.get(name, False) or live
    return methods


def decl_is_live(decl: Decl, seen: frozenset[str] = frozenset()) -> bool:
    info = _index()[decl]
    if info.integration:
        return True
    for base in info.bases - seen:
        if any(decl_is_live(d, seen | {decl.name}) for d in _decls_named().get(base, ())):
            return True
    return False


def _in_scope(project: str, scope: frozenset[str]) -> bool:
    return any(project == p or project.startswith(f"{p}.") for p in scope)


def bind(name: str, scope: frozenset[str]) -> tuple[Decl | None, str | None]:
    """Bind a cited class name to one declaration, or say why it cannot be bound."""
    decls = _decls_named().get(name, ())
    if not decls:
        return None, f"class {name} is not declared in tests/"
    if len(decls) == 1:
        return decls[0], None
    inside = [d for d in decls if _in_scope(d.project, scope)]
    if len(inside) == 1:
        return inside[0], None
    where = ", ".join(d.label() for d in decls)
    return None, (
        f"class {name} is declared more than once ({where}) and {len(inside)} of those are in a test project "
        f"of the spec's code scope ({', '.join(sorted(scope)) or 'none'}), so it cannot be bound to one class"
    )


def _family_regex(member: str) -> re.Pattern[str]:
    pattern = "".join(
        r"[A-Za-z0-9]+" if part.startswith("{") else r"[A-Za-z0-9_]*" if part == "*" else re.escape(part)
        for part in re.split(r"(\{[^}]*\}|\*)", member)
        if part
    )
    return re.compile(rf"^{pattern}$")


def resolve(
    citation: Citation,
    row_methods: frozenset[tuple[str, str]] = frozenset(),
    scope: frozenset[str] = frozenset(),
) -> str | None:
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
    decl, reason = bind(citation.cls, scope)
    if decl is None:
        return reason
    methods = decl_methods(decl)
    if citation.kind == "class":
        return None if methods else f"class {decl.label()} declares no test methods"
    if citation.kind == "method":
        if citation.member in methods:
            return None
        elsewhere = [d.label() for d in _decls_named()[citation.cls] if d != decl and citation.member in decl_methods(d)]
        note = f" (a class of the same name in {', '.join(elsewhere)} has it; that class is not the one bound)" if elsewhere else ""
        return f"no test method {citation.cls}.{citation.member} in {decl.label()}{note}"
    regex = _family_regex(citation.member)
    matches = sorted(m for m in methods if regex.match(m))
    if not matches:
        return f"no test method of {decl.label()} matches the family {citation.member}"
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


def is_live(citation: Citation, scope: frozenset[str]) -> bool:
    """Whether a resolved C# citation names only live (Category=Integration) tests."""
    if citation.kind not in ("method", "family", "class") or citation.cls is None:
        return False
    decl, _ = bind(citation.cls, scope)
    if decl is None:
        return False
    if decl_is_live(decl):
        return True
    methods = decl_methods(decl)
    if citation.kind == "method":
        return methods.get(citation.member, False)
    if citation.kind == "family":
        regex = _family_regex(citation.member)
        matched = [live for name, live in methods.items() if regex.match(name)]
        return bool(matched) and all(matched)
    return False


def unresolved(rows: list[Row], scope: frozenset[str] = frozenset()) -> list[str]:
    problems: list[str] = []
    for row in rows:
        where = f"{row.row_id} (line {row.line})"
        for token in row.loose:
            problems.append(f"{where}: `{token}` looks like a test citation but is not in backticks")
        concrete = [c for c in row.citations if c.kind != "invalid"]
        if POSITIVE in row.status and not concrete:
            problems.append(f"{where}: marked passed but cites no test")
        row_methods = frozenset((c.cls, c.member) for c in row.citations if c.kind == "method" and c.cls)
        masked, _ = _mask_backticks(row.test_cell)
        ci_run = failed = False
        for citation in row.citations:
            reason = resolve(citation, row_methods, scope)
            if reason:
                failed = True
                problems.append(f"{where}: `{citation.text}`: {reason}")
            elif citation.kind == "file":
                ci_run = True
            elif is_live(citation, scope):
                if not _LIVE_WORD.search(masked[: citation.pos]):
                    problems.append(
                        f"{where}: `{citation.text}` is a live (Category=Integration) test that CI does not run; "
                        "say `live` before it in the cell"
                    )
            else:
                ci_run = True
        if POSITIVE in row.status and concrete and not ci_run and not failed:
            problems.append(f"{where}: marked passed but every test it cites is a live test that CI does not run")
    return problems


def check(text: str) -> list[str]:
    """Every problem with the acceptance tables of a spec text: structure, then citations."""
    rows, problems = parse_acceptance(text)
    return problems + unresolved(rows, code_scope(text))


# --------------------------------------------------------------------------- tests


def _spec_text() -> str:
    return SPEC.read_text(encoding="utf-8")


def test_spec_acceptance_tables_are_found():
    text = _spec_text()
    rows = acceptance_rows(text)
    numbers = [int(_AC_ID.match(r.row_id).group("number")) for r in rows]
    assert len(set(numbers)) == len(numbers), "duplicate AC IDs"
    # Every table line of the section that names an AC in its first cell is a recognised row.
    assert sorted(numbers) == sorted(scanned_ac_numbers(text))
    last = max(numbers)
    assert last >= LAST_AC_AT_LEAST
    assert set(numbers) == set(range(1, last + 1)) - UNUSED_AC_NUMBERS
    assert sum(len(r.citations) for r in rows) > 400
    assert {"PPDS.Dataverse", "PPDS.Cli", "PPDS.Mcp"} <= code_scope(text)


def test_every_cited_test_resolves():
    problems = check(_spec_text())
    assert not problems, "Unresolved acceptance-test citations:\n" + "\n".join(problems)


_CODE_HEADER = (
    "**Code:** [src/PPDS.Dataverse/Metadata/](x) | [src/PPDS.Cli/Commands/Metadata/](x) | [src/PPDS.Mcp/Tools/](x)"
)


def _table(*rows: str, header: str = "| ID | Criterion | Test | Status |", code: str = _CODE_HEADER) -> str:
    return "\n".join(
        ["# Spec", "", code, "", "## Acceptance Criteria", "", header, "|----|----|----|----|"]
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
        "| AC-05 | a bare file name | `metadataBrowserPanel.test.ts` | ✅ |",
        "| AC-06 | a same-named class bound by the code scope | "
        "`SchemaValidatorTests.ValidateSchemaName_InvalidNames_ThrowsWithInvalidSchemaName` | ✅ |",
    )
    rows = acceptance_rows(text)
    assert [len(r.citations) for r in rows] == [1, 2, 1, 1, 1, 1]
    assert rows[1].citations[1].cls == "MetadataAuthoringServiceTests"
    assert check(text) == []


def test_parameterized_family_control():
    family = "`CreateColumnTypeTests.{Type}_Creates{Type}AttributeMetadata`"
    good = _table(
        f"| AC-01 | types (parameterized: String, Memo, Boolean) | {family} | ✅ |",
        # Choice has a differently named test; an explicit sibling citation in the row covers it.
        f"| AC-02 | types (parameterized: String, Choice) | {family}, "
        "`Choice_WithLocalOptions_CreatesPicklistAttributeMetadata` | ✅ |",
        "| AC-03 | wildcard | `MetadataAttributeOptionParseTests.ParseOptionSpecs_*` | ✅ |",
    )
    assert check(good) == []

    missing_parameter = _table(f"| AC-01 | types (parameterized: String, Choice, NoSuchType) | {family} | ✅ |")
    problems = check(missing_parameter)
    assert len(problems) == 1, problems
    assert problems[0].endswith("has no test for: Choice, NoSuchType")

    empty_family = _table("| AC-01 | wildcard | `MetadataAttributeOptionParseTests.NoSuchPrefix_*` | ✅ |")
    assert len(check(empty_family)) == 1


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
    problems = check(spec.read_text(encoding="utf-8"))
    flagged = sorted({p.split(" ", 1)[0] for p in problems})
    assert flagged == ["AC-01", "AC-02", "AC-03", "AC-04", "AC-05"], problems
    assert any("AlsoDoesNotExist_Anywhere" in p for p in problems)
    assert not any("CreateTableAsync_DryRun_DoesNotCallSdk" in p for p in problems)


def test_same_named_class_in_another_project_is_not_borrowed():
    """Review probe D: a Migration-only method of the same-named SchemaValidatorTests must not resolve."""
    named = _decls_named()["SchemaValidatorTests"]
    assert {d.project for d in named} >= {"PPDS.Dataverse.Tests", "PPDS.Migration.Tests"}, named
    migration_only = "SchemaValidatorTests.DetectMissingColumns_ReturnsEmpty_WhenAllColumnsExist"
    assert any("DetectMissingColumns_ReturnsEmpty_WhenAllColumnsExist" in decl_methods(d) for d in named)

    borrowed = _table(
        "| AC-12 | Validation rejects invalid schema names | "
        f"`SchemaValidatorTests.ValidateSchemaName_InvalidNames_ThrowsWithInvalidSchemaName`, `{migration_only}` | ✅ |"
    )
    problems = check(borrowed)
    assert len(problems) == 1, problems
    assert problems[0].startswith("AC-12 ")
    assert "no test method SchemaValidatorTests.DetectMissingColumns_ReturnsEmpty_WhenAllColumnsExist" in problems[0]
    assert "PPDS.Dataverse.Tests" in problems[0] and "PPDS.Migration.Tests" in problems[0]

    # Without a code scope that picks one declaration, the name is ambiguous and nothing resolves.
    unscoped = _table(
        "| AC-12 | x | `SchemaValidatorTests.ValidateSchemaName_InvalidNames_ThrowsWithInvalidSchemaName` | ✅ |",
        code="**Code:** [src/PPDS.Auth/](x)",
    )
    problems = check(unscoped)
    assert any("declared more than once" in p for p in problems), problems


def test_tables_and_rows_are_never_skipped_silently():
    """Review probe G: an AC table whose header says `Tests` must fail, not be skipped."""
    renamed = _table(
        "| AC-141 | reads as-if-published | `GlobalChoiceNameResolutionTests.NoSuchTest_ProbeG` | ✅ |",
        header="| ID | Criterion | Tests | Status |",
    )
    rows, problems = parse_acceptance(renamed)
    assert rows == []
    assert len(problems) == 1 and "no single `Test` and `Status` column" in problems[0], problems
    assert "AC-141" in problems[0]
    assert scanned_ac_numbers(renamed) == [141]  # the independent scan still sees the row

    odd_rows = _table(
        "| **AC-15** | bold ID | `TableCreateCommandTests.Create_HasRequiredNameOption` | ✅ |",
        "| AC 16 | spaced ID | `TableCreateCommandTests.Create_HasRequiredNameOption` | ✅ |",
        "| AC-17 | missing a cell | `TableCreateCommandTests.Create_HasRequiredNameOption` |",
        "| AC-18 | fine | `TableCreateCommandTests.Create_HasRequiredNameOption` | ✅ |",
    )
    rows, problems = parse_acceptance(odd_rows)
    assert [r.row_id for r in rows] == ["AC-18"]
    assert len(problems) == 3, problems
    assert sorted(scanned_ac_numbers(odd_rows)) == [15, 16, 17, 18]

    # A table with no acceptance rows (like the error-boundary table) is ignored.
    other = _table("| `ResolveGlobalOptionAsync` | Option-set retrieval | x | y |", header="| Method | Boundary | A | B |")
    assert parse_acceptance(other) == ([], [])


@pytest.mark.parametrize(
    "added",
    [
        "TableCreateCommandTests.Unbackticked_DoesNotExist",
        "(TableCreateCommandTests.Parenthesised_DoesNotExist)",
        "(`TableCreateCommandTests.ParenBackticked_DoesNotExist`)",
        "Unbackticked_BareMethod_DoesNotExist",
        "NoSuchUnbacktickedCitationTests",
        "metadataNoSuchPanel.test.ts",
    ],
)
def test_citations_outside_the_recognised_format_fail(added):
    text = _table(f"| AC-15 | flags | `TableCreateCommandTests.Create_HasRequiredNameOption`, {added} | ✅ |")
    problems = check(text)
    assert len(problems) == 1, problems
    assert "DoesNotExist" in problems[0] or "NoSuch" in problems[0] or "metadataNoSuchPanel" in problems[0]


def test_legitimate_annotations_are_not_citations():
    text = _table(
        "| AC-01 | annotations | `TableCreateCommandTests.Create_HasRequiredNameOption` (`CreateTableAsync`), "
        "`Parse_WithAllRequiredOptions_Succeeds` (canonical `entity delete` path with redirected input; e.g. "
        "20 cases; exit 12; 18 paths × 2) | ✅ |"
    )
    assert check(text) == []


def test_live_tests_are_marked_and_never_the_only_evidence():
    live = "`MetadataGlobalChoiceLiveTests.UnknownGlobalChoiceName_IsReportedAsNotFound`"
    offline = "`GlobalChoiceNameResolutionTests.MissingName_IsReportedAsNotFound_AndDoesNotRetry`"
    marked = _table(f"| AC-01 | x | {offline}, live: {live} | ✅ |")
    assert check(marked) == []
    unmarked = _table(f"| AC-01 | x | {offline}, {live} | ✅ |")
    assert ["say `live` before it" in p for p in check(unmarked)] == [True]
    only_live = _table(f"| AC-01 | x | live {live} | ✅ |")
    assert ["is a live test that CI does not run" in p for p in check(only_live)] == [True]
    # The class trait is inherited from a base class (the CLI end-to-end tests).
    e2e = _table("| AC-01 | x | `MetadataRelationshipCreateE2ETests.CreateManyToMany_OmittedIntersect_DefaultsFromName_Succeeds` | ❌ |")
    assert ["say `live` before it" in p for p in check(e2e)] == [True]


def test_only_methods_with_a_test_attribute_are_tests():
    body = (
        "public class Example\n{\n    [Fact]\n    public void Real_Test() { }\n\n"
        "    [Theory]\n    [InlineData(\"Fact\")]\n    [Trait(\"AC\", \"AC-01\")]\n"
        "    public async Task Real_Theory(string s) { }\n\n"
        "    [CliE2EWithSolution]\n    public async Task Custom_Attribute_Test() { }\n\n"
        "    [Trait(\"Fact\", \"Theory\")]\n    public void Not_A_Test() { }\n\n"
        "    [Fact]\n    [Trait(\"Category\", \"Integration\")]\n    public void Live_Test() { }\n\n"
        "    private static Task Helper_Method() => Task.CompletedTask;\n}\n"
    )
    assert _test_methods_in(body) == {"Real_Test", "Real_Theory", "Custom_Attribute_Test", "Live_Test"}
    assert _scan_methods(body)["Live_Test"] is True and _scan_methods(body)["Real_Test"] is False
    assert "CliE2EWithSolution" in _test_attribute_names()


@pytest.mark.parametrize("cell", ["`Some thing with spaces`", "`--option`"])
def test_unrecognisable_spans_in_the_test_column_are_reported(cell):
    problems = check(_table(f"| AC-01 | odd | {cell} | ❌ |"))
    assert problems and "not a recognisable" in problems[0]
