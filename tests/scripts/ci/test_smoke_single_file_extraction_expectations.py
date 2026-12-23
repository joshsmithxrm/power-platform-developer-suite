"""What the smoke test expects of the CLI, checked on every pull request; the smoke itself runs only in Full verification."""
import importlib.util
import json
from pathlib import Path
import re
from types import SimpleNamespace

import pytest


ROOT = Path(__file__).resolve().parents[3]
SPEC = importlib.util.spec_from_file_location(
    "smoke_expectations_subject", ROOT / "scripts/ci/smoke_single_file_extraction.py")
smoke = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(smoke)

HEADER = "PPDS CLI v2.0.0\nPlatform: test\n"


def source(path):
    return (ROOT / "src/PPDS.Cli" / path).read_text(encoding="utf-8")


def test_the_note_is_the_one_the_command_writes():
    joined = re.sub(r'"\s*\+\s*"', "", source("Commands/Plugins/ExtractCommand.cs"))
    assert f'"{smoke.NEW_FILE_NOTE}"' in joined


def test_the_exit_code_is_the_one_for_a_dependency():
    groups = re.findall(r"\(ExitCodes\.(\w+),\s*\[(.*?)\]\)", source("Infrastructure/Errors/ErrorExitCodes.cs"), re.DOTALL)
    names = [name for name, codes in groups if re.search(r"ErrorCodes\.Operation\.Dependency\b", codes)]
    assert len(names) == 1
    value = re.search(rf"const int {names[0]} = (\d+);", source("Infrastructure/Errors/ExitCodes.cs"))
    assert int(value.group(1)) == smoke.DEPENDENCY_EXIT_CODE


@pytest.mark.parametrize("succeeds, code, stderr, accepted", [
    (True, 0, smoke.NEW_FILE_NOTE, True),
    (True, 0, "", False),
    (True, 0, f"{smoke.NEW_FILE_NOTE}\nWarning: something else", False),
    (True, 0, f"{smoke.NEW_FILE_NOTE} And more.", False),
    (False, 10, "", True),
    (False, 10, smoke.NEW_FILE_NOTE, False),
    (False, 2, "", False),
])
def test_only_the_expected_exit_code_and_text_pass(tmp_path, monkeypatch, succeeds, code, stderr, accepted):
    answer = SimpleNamespace(returncode=code, stdout=json.dumps({"success": succeeds}), stderr=HEADER + stderr)
    monkeypatch.setattr(smoke, "subprocess", SimpleNamespace(run=lambda *_, **__: answer))
    case = smoke.SingleFileExtractionTests("test_package_extraction")
    case.binary, case.case, case.env, case.fixture = "ppds", tmp_path, {}, tmp_path
    if accepted:
        assert case.extract("plugin.dll", succeeds=succeeds) == {"success": succeeds}
    else:
        with pytest.raises(AssertionError):
            case.extract("plugin.dll", succeeds=succeeds)
