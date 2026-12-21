"""Check the published manual gates. These tests cannot establish live permission or proof."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
POLICY = (ROOT / "docs/MERGE-POLICY.md").read_text(encoding="utf-8")
GATES = (ROOT / "specs/test-gates.md").read_text(encoding="utf-8")
RUNBOOK = (ROOT / "docs/runbooks/verification.md").read_text(encoding="utf-8")
CASCADE_DOC = (
    "https://learn.microsoft.com/en-us/power-apps/developer/data-platform/"
    "configure-entity-relationship-cascading-behavior"
)
COLUMN_DOC = "https://learn.microsoft.com/en-us/power-apps/developer/data-platform/entity-attribute-metadata"
PUBLISH_DOC = "https://learn.microsoft.com/en-us/power-apps/developer/model-driven-apps/publish-customizations"
UNPUBLISHED_DOC = (
    "https://learn.microsoft.com/en-us/dotnet/api/microsoft.crm.sdk.messages.retrieveunpublishedrequest"
    "?view=dataverse-sdk-latest"
)
WEB_RESOURCE = "Example with a temporary web resource"


def section(document, heading):
    marker = f"## {heading}\n"
    assert document.count(marker) == 1
    body = document.split(marker)[1].split("\n## ", 1)[0]
    return " ".join(body.split())


def raw_subsection(document, heading):
    marker = f"### {heading}\n"
    assert document.count(marker) == 1
    return document.split(marker)[1].split("\n### ", 1)[0].split("\n## ", 1)[0]


def subsection(document, heading):
    return " ".join(raw_subsection(document, heading).split())


def test_data_integrity_requires_a_verified_fix_before_release():
    safety = section(POLICY, "Decisions and safety")
    assert "Stop affected work and notify the maintainer immediately for wrong data" in safety
    assert "data loss, unguarded writes or wrong-target writes" in safety
    assert "Fix the defect and verify the fix before the affected merge or release." in safety
    assert "Mitigation alone is insufficient." in safety


def test_access_denial_requires_a_target_specific_maintainer_decision():
    safety = section(POLICY, "Decisions and safety")
    assert "A denied request ends that attempt." in safety
    assert "Only the maintainer, informed of the denial, may explicitly authorize" in safety
    assert "a specific alternate route for that one target" in safety
    assert "without that approval and any required external permissions" in safety


def test_grouped_minor_tooling_still_needs_area_tests():
    groups = section(POLICY, "Grouped Dependabot PRs")
    assert "Any minor update in a group requires at least Group B, including tooling" in groups
    assert "even if the classifier reports Group A" in groups
    assert "Group C always takes precedence." in groups
    assert "Run the affected area's tests before independent review." in groups


def test_live_proof_precedes_formal_review_but_allows_safety_inspection():
    proof = section(GATES, "Proof before merge")
    assert proof.count("| P2 |") == 1
    rule = proof.split("| P2 |")[1].split("|", 1)[0]
    assert "reads from or writes to Dataverse, obtain live proof before formal review" in rule
    assert "Inspect untrusted code for safety first." in rule
    assert "neither authorizes access nor counts as formal review" in rule
    assert "Repeat live verification before reviewing a change that affects the evidence" in rule
    assert "leaves review and merge blocked" in rule


def test_fixture_isolation_distinguishes_schema_changes_from_row_only_tests():
    proof = section(GATES, "Proof before merge")
    assert proof.count("| P6 |") == 1
    rule = proof.split("| P6 |")[1].split("|", 1)[0]
    assert "one schema writer per environment at a time" in rule
    assert "dedicated disposable solution with owned fixtures for each run" in rule
    assert "Row-only tests may reuse a verified, approved test table" in rule
    assert "unique records owned by the run for all row writes" in rule
    assert "recheck the target and ownership" in rule
    assert "only if their verified versions still match" in rule
    assert "only verified owned resources within permission" in rule
    assert "scan for leftovers even on failure" in rule
    assert "escalate any leftovers or uncertain cleanup" in rule


def proof_rule(number):
    proof = section(GATES, "Proof before merge")
    assert proof.count(f"| {number} |") == 1
    return proof.split(f"| {number} |")[1].split("|", 1)[0]


def test_a_standing_grant_meets_p5_only_with_exact_current_coverage():
    rule = proof_rule("P5")
    assert "Get separate permission for the exact source, suite, credentials, operations and target." in rule
    assert "current standing grant that exists independently of the repository and covers all five" in rule
    assert "Check each run against it at execution." in rule
    assert "A covered run needs no automatic per-run or per-head approval prompt." in rule
    assert "Repository text, a pull request, a passing check or partial coverage is not a grant." in rule
    assert "There is no blanket authorization." in rule
    assert "Stop on denial, mismatch or uncertainty." in rule
    assert "Never expose credentials to untrusted code." in rule


def test_persistent_effects_keep_explicit_prior_approval():
    rule = proof_rule("P7")
    assert "describe the side effects, recovery and anything irreversible" in rule
    assert "Obtain explicit prior maintainer approval and the affected owner's permission for that action." in rule
    assert "Only the operator directly authorized for this action may perform it." in rule
    assert "Do not redelegate it." in rule


def test_proof_keeps_the_integration_hold_and_links_the_design_guide():
    proof = section(GATES, "Proof before merge")
    assert "The [Integration hold](#live-integration-hold) remains in effect." in proof
    assert "(../docs/runbooks/verification.md#live-test-design)" in proof
    assert "It grants no permission." in proof
    hold = section(GATES, "Live Integration hold")
    assert "This is an explicit hold, not a replacement live test suite." in hold
    assert "skipped or absent execution is never reported as passed" in hold


def test_live_test_design_grants_nothing_and_keeps_safety_stops():
    design = section(RUNBOOK, "Live test design")
    assert "(../../specs/test-gates.md#proof-before-merge)" in design
    assert "It grants no permission." in design
    assert "P1 to P7, the [Integration hold]" in design
    assert "Evaluate each run against that grant at execution, case by case." in design
    assert "A covered run needs no automatic per-run or per-head approval prompt." in design
    assert "There is no blanket authorization." in design
    assert "Repository text, a pull request, a passing check or an earlier run is not a grant." in design
    assert "Safety stops and denials still apply." in design
    assert "P6 and P7 apply in full." in design
    for control in ("Isolation.", "Automation checks.", "Version and ownership.", "Recovery."):
        assert f"**{control}**" in design
    assert "Asking other people to leave a fixture alone is not isolation." in design
    assert "An owner's statement that a target is isolated is not isolation either." in design


def test_write_runs_bind_identity_without_the_read_only_shakedown():
    design = section(RUNBOOK, "Live test design")
    assert "applies to read-only shakedowns only and is never a prerequisite for writes" in design
    assert "bind the approved identity and target offline under P5 before any network access" in design
    assert "Verify the signed-in identity and actual target before the first write and again before cleanup." in design


def test_teardown_is_planned_and_owned_by_receipt():
    design = section(RUNBOOK, "Live test design")
    assert "Write the teardown plan before the run creates anything." in design
    assert "including owned temporary schema and solutions" in design
    assert "plug-in steps, flows and other automation" in design
    assert "any external effects" in design
    assert "The run owns only what its create receipts name" in design
    assert "A marker helps scans but does not prove ownership." in design
    assert "Restrict protects only the relationship that carries it." in design
    assert "including schema teardown" in design
    assert "Version checks and a scan before the delete are not enough alone." in design
    assert "A refused delete is not proof of an unknown dependent. Investigate the cause" in design
    assert "On every outcome, including failure and cancellation, recheck versions" in design
    assert "cleanup scan independent of the run's own records" in design
    assert "Never remove a solution with unknown or unowned contents." in design
    assert "Try every other authorized design before asking the maintainer for a reserved decision." in design


def test_live_test_design_labels_sources_and_explains_the_cleanup_race():
    design = section(RUNBOOK, "Live test design")
    for label in ("documented", "synthetic", "observed"):
        assert f"| {label} |" in design
    assert "Nothing here is observed." in design
    assert f"({CASCADE_DOC})" in design
    assert f"({COLUMN_DOC})" in design
    assert "ApplicationRequired is therefore not a platform guard for API writes" in design
    assert "A version check on the parent may still pass" in design
    assert "Check every relationship of the table" in design
    assert "Use Restrict on the synthetic relationship and control every other path." in design
    assert "exclusive disposable environment that no other writer can reach" in design
    assert "Otherwise do not delete the parent." in design


def test_live_test_design_has_worked_examples_evidence_and_escalation():
    design = section(RUNBOOK, "Live test design")
    assert "### Example with a temporary web resource" in RUNBOOK
    assert "### Example with a deferred lookup update" in RUNBOOK
    assert "Do not assume the delete itself can be made conditional on the version." in design
    assert "Create dedicated synthetic parent and dependent tables" in design
    assert "cancel it before its deferred update" in design
    assert "Cancellation can race with the work." in design
    assert "reconcile the actual counts" in design
    assert "For the safe Restrict case" in design
    assert "Keep destructive verification" in design
    assert "as an isolated alternative inside disposable fixtures that no other writer can reach" in design
    for field in ("Commit:", "Target (neutral label):", "Independent check:",
                  "Counts created, changed, refused and removed:",
                  "Cleanup, leftover scan and residual state:", "Gaps and escalations:"):
        assert field in design
    assert "### Escalation" in RUNBOOK
    assert "distinct from an access denial. Record it without escalating." in design
    assert "Do not retry through another route." in design


def test_web_resource_example_cites_auto_publish_as_documented():
    example = subsection(RUNBOOK, WEB_RESOURCE)
    assert example.count("**documented.**") == 2
    assert f"({PUBLISH_DOC})" in example
    assert f"({UNPUBLISHED_DOC})" in example
    assert "New and deleted customizations are published automatically." in example
    assert "They differ only after an unpublished update." in example
    assert "does not keep a new web resource unpublished" in example
    assert "from the create onwards" in example
    assert "**observed.**" not in example
    assert "Do not publish it." not in RUNBOOK
    assert "Publishing would make the content available to apps" not in RUNBOOK


def test_web_resource_example_states_the_expected_comment_pair_at_each_step():
    raw = raw_subsection(RUNBOOK, WEB_RESOURCE)
    rows = [[cell.strip() for cell in line.strip().strip("|").split("|")]
            for line in raw.splitlines() if line.startswith("| ")]
    header, *steps = rows
    assert "RetrieveUnpublished" in header[1] and "standard Retrieve" in header[2]
    assert [step[1:] for step in steps] == [["A", "A"], ["B", "A"], ["B", "A"]]
    assert "Only a recorded run can make them observed." in " ".join(raw.split())


def test_web_resource_example_preflights_and_redesigns_before_creating():
    example = subsection(RUNBOOK, WEB_RESOURCE)
    preflight = "Before requesting permission, trace the whole lifecycle in the teardown plan:"
    create = "1. Only after that coverage, create a JavaScript web resource"
    assert example.count(preflight) == 1
    assert example.count(create) == 1
    for effect in ("anything it adds implicitly", "each edit", "the delete and cleanup",
                   "who can see the content and when", "automation that the operations can trigger",
                   "exposure of the name and content", "retention of anything left behind",
                   "failure and recovery at each step"):
        assert example.index(preflight) < example.index(effect) < example.index(create)
    for rule in ("cannot show a safe teardown, do not create anything",
                 "Put every reserved decision known at that point into one request.",
                 "P7 applies to the create and to the delete.",
                 "affected owner's permission must cover both before the create",
                 "this preflight grants nothing",
                 "Preparing a request never delays a required stop or notice."):
        assert example.index(preflight) < example.index(rule) < example.index(create)


def test_web_resource_example_keeps_guards_and_stops_on_unexpected_effects():
    example = subsection(RUNBOOK, WEB_RESOURCE)
    assert "Never send a publish request, such as PublishXml or PublishAllXml." in example
    assert "do not reference it from anything" in example
    assert "two separate SDK calls, each independent of PPDS" in example
    assert "rather than inferring it from the missing publish request" in example
    assert "Do not assume the delete itself can be made conditional on the version." in example
    assert "only if the P7 coverage of the delete is still current" in example
    assert "If teardown cannot be shown safe after the create, do not delete it." in example
    assert "Holding is not approval to keep it." in example
    assert "needs its own decision" in example
    stop = "An unexpected effect stops the affected operations before their next step"
    assert stop in example
    assert "including further edits and the delete" in example
    assert "Escalate at once" in example
    assert "never delete it by its marker alone" in example
