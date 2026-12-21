"""Fail-closed evaluator for the always-reporting Test aggregate."""
from __future__ import annotations

import json
import os
import sys

SUITES = (("code", "test"), ("code", "test-linux"), ("extraction", "single-file-extraction"),
          ("extraction", "vsix-artifacts"), ("python", "python-tests"))


def failures(needs: dict) -> list[str]:
    changes = needs.get("changes", {})
    if changes.get("result") != "success":
        return [f"Changes detection did not succeed: {changes.get('result', 'missing')}"]
    outputs = changes.get("outputs", {})
    errors = []
    for flag, job in SUITES:
        selected = outputs.get(flag)
        result = needs.get(job, {}).get("result", "missing")
        if selected not in ("true", "false"):
            errors.append(f"{job}: missing or invalid classification ({selected!r})")
        elif selected == "true" and result != "success":
            errors.append(f"{job}: required suite did not succeed ({result})")
        elif selected == "false" and result not in ("skipped", "success"):
            errors.append(f"{job}: unexpected result for an unneeded suite ({result})")
    if outputs.get("instructions_only") == "true":
        for flag, job in SUITES:
            print(f"{job}: {needs.get(job, {}).get('result', 'missing')} "
                  f"(root instruction PR; suite selected={outputs.get(flag)})")
        print(f"instruction-policy: {needs.get('instruction-policy', {}).get('result', 'missing')} "
              "(checks the changed project instructions)")
        if outputs.get("python") != "false" or needs.get("instruction-policy", {}).get("result") != "success":
            errors.append("Instruction-only PR requires successful instruction-policy verification")
        return errors
    return errors + python_errors(outputs, needs.get("python-tests", {}))


def python_errors(outputs: dict, python: dict) -> list[str]:
    """Outside the instruction pilot the Python suite must prove that it ran exactly what was selected, not
    only that it is green. Only its bulk tests can be left out."""
    if outputs.get("python") != "true":
        return [f"python-tests: every run needs this suite, but it is not selected ({outputs.get('python')!r})"]
    skip_bulk = outputs.get("skip_bulk")
    if skip_bulk not in ("true", "false"):
        return [f"python-tests: missing or invalid bulk selection ({skip_bulk!r})"]
    except_bulk = outputs.get("full_except_bulk")
    if except_bulk not in ("true", "false"):
        return [f"python-tests: missing or invalid full_except_bulk ({except_bulk!r})"]
    # Leaving out only the bulk tests needs every other suite of a full run.
    if except_bulk == "true" and (skip_bulk, outputs.get("code"), outputs.get("extraction")) != ("true",) * 3:
        return ["python-tests: full_except_bulk without the bulk selection and every other suite"]
    expected = "reduced" if skip_bulk == "true" else "full"
    evidence = (python.get("outputs") or {}).get("evidence")
    return [] if evidence == expected else [
        f"python-tests: completion evidence is {evidence!r}, expected {expected!r}"]


def main() -> int:
    try:
        needs = json.loads(os.environ["TEST_NEEDS_JSON"])
        if not isinstance(needs, dict):
            raise ValueError("expected needs object")
        errors = failures(needs)
    except (KeyError, ValueError, TypeError, AttributeError) as error:
        print(f"Invalid test status input: {error}", file=sys.stderr)
        return 1
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    print("All required test suites passed; unneeded suites were intentionally skipped.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
